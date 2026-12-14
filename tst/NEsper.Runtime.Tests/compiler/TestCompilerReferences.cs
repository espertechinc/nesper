using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;
using com.espertech.esper.runtime.client;

using Microsoft.CodeAnalysis;

using NUnit.Framework;

using MetadataReferenceResolver = com.espertech.esper.common.client.artifact.MetadataReferenceResolver;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// An event class of this test assembly.
    /// </summary>
    public class CompilerReferencesEvent
    {
        public int TestValue { get; set; }
    }

    /// <summary>
    /// Guards how compiles obtain the metadata references of the assemblies they compile against: later compiles must
    /// not pay for reading them again, while the result of each compile, the say of a registered resolver or provider,
    /// and the lifetime of what was compiled stay as they are.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TestCompilerReferences
    {
        public enum CompileKind
        {
            Statement,
            InlinedClass,
            FireAndForgetQuery
        }

        private const int MEASURED_COMPILES = 10;
        private const double ALLOCATION_LIMIT = 0.3;
        private const int THREADS = 16;
        private const int MODULES_PER_THREAD = 5;
        private const int STATEMENTS_PER_MODULE = 3;
        private const int CYCLES = 20;
        private const int COLLECTION_ROUNDS = 20;

        private static int _sequence = 1000;

        /// <summary>
        /// A number not used before in the process, so that no EPL text is compiled twice.
        /// </summary>
        private static int Next()
        {
            return Interlocked.Increment(ref _sequence);
        }

        private static Configuration Prepare(Configuration configuration, params Type[] eventTypes)
        {
            configuration.Compiler.ByteCode.ThreadPoolCompilerNumThreads = 0;
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            foreach (var eventType in eventTypes) {
                configuration.Common.AddEventType(eventType);
            }

            return configuration;
        }

        private static Configuration DefaultConfiguration(params Type[] eventTypes)
        {
            return Prepare(new Configuration(), eventTypes);
        }

        /// <summary>
        /// A configuration whose container has the given resolver (and provider) registered before the default services.
        /// </summary>
        private static Configuration RegisteredConfiguration(
            MetadataReferenceResolver resolver,
            MetadataReferenceProvider provider,
            params Type[] eventTypes)
        {
            var container = ContainerExtensions.CreateDefaultContainer(false);
            Assert.That(container.RegisterMetadataReferenceResolver(resolver), Is.True, "resolver not registered");
            if (provider != null) {
                container.Register<MetadataReferenceProvider>(provider, Lifespan.Singleton);
            }

            container
                .InitializeDefaultServices()
                .InitializeDatabaseDrivers();

            return Prepare(new Configuration(container), eventTypes);
        }

        /// <summary>
        /// Reads the assembly's file every time it is asked.
        /// </summary>
        private class ReReadingResolver
        {
            public MetadataReference Resolve(Assembly assembly)
            {
                return string.IsNullOrEmpty(assembly.Location)
                    ? null
                    : MetadataReference.CreateFromFile(assembly.Location);
            }
        }

        private static Configuration ReReadingConfiguration(params Type[] eventTypes)
        {
            return RegisteredConfiguration(new ReReadingResolver().Resolve, null, eventTypes);
        }

        private static EPCompiled Compile(
            string epl,
            Configuration configuration,
            params EPCompiled[] path)
        {
            var compiler = EPCompilerProvider.Compiler;
            var arguments = new CompilerArguments(configuration);
            foreach (var compiled in path) {
                arguments.Path.Add(compiled);
            }

            return compiler.Compile(compiler.ParseModule(epl), arguments);
        }

        private static EPCompiled CompileQuery(
            string epl,
            Configuration configuration,
            params EPCompiled[] path)
        {
            var arguments = new CompilerArguments(configuration);
            foreach (var compiled in path) {
                arguments.Path.Add(compiled);
            }

            return EPCompilerProvider.Compiler.CompileQuery(epl, arguments);
        }

        private static EPRuntime NewRuntime(Configuration configuration)
        {
            return EPRuntimeProvider.GetRuntime($"TestCompilerReferences-{Guid.NewGuid():N}", configuration);
        }

        /// <summary>
        /// Deploys the module and returns, per statement name, the values its listener receives for the property.
        /// </summary>
        private static IDictionary<string, List<object>> DeployAndListen(
            EPRuntime runtime,
            EPCompiled compiled,
            string propertyName)
        {
            var received = new Dictionary<string, List<object>>();
            foreach (var statement in runtime.DeploymentService.Deploy(compiled).Statements) {
                var values = new List<object>();
                received.Add(statement.Name, values);
                statement.Events += (sender, args) => {
                    foreach (var newEvent in args.NewEvents) {
                        values.Add(newEvent.Get(propertyName));
                    }
                };
            }

            return received;
        }

        private static void AssertNotLoaded(string assemblyName)
        {
            Assert.That(
                AssemblyLoadContext.Default.Assemblies.Any(_ => _.GetName().Name == assemblyName),
                Is.False,
                $"{assemblyName} is already loaded, the test needs it to be loaded late");
        }

        /// <summary>
        /// Loads a late assembly from the test output by path and returns its event class.
        /// </summary>
        private static Type LoadLateEventType(string suffix)
        {
            var assemblyName = "NEsper.Support.LateAssembly" + suffix;
            AssertNotLoaded(assemblyName);

            var directory = Path.GetDirectoryName(typeof(TestCompilerReferences).Assembly.Location);
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(
                Path.Combine(directory, assemblyName + ".dll"));
            return assembly.GetType("com.espertech.esper.lateassembly.LateEvent" + suffix, true);
        }

        private static object NewLateEvent(Type eventType, int value)
        {
            var instance = Activator.CreateInstance(eventType);
            eventType.GetProperty("LateValue").SetValue(instance, value);
            return instance;
        }

        // --- cost of later compiles

        private static string StatementModule()
        {
            return $"@name('s0') select * from SupportBean(IntPrimitive = {Next()});\n";
        }

        private static string InlinedClassModule()
        {
            var id = Next();
            return
                "create inlined_class \"\"\"\n" +
                $" namespace RefNs{id} {{\n" +
                "   public class Helper {\n" +
                $"     public static int Add(int value) {{ return value + {id}; }}\n" +
                "   }\n" +
                " }\n" +
                "\"\"\";\n" +
                $"@name('s0') select RefNs{id}.Helper.Add(IntPrimitive) as c from SupportBean;\n";
        }

        private static long AllocatedBy(Action action)
        {
            var before = GC.GetTotalAllocatedBytes(true);
            action.Invoke();
            return GC.GetTotalAllocatedBytes(true) - before;
        }

        [Test]
        [TestCase(CompileKind.Statement)]
        [TestCase(CompileKind.InlinedClass)]
        [TestCase(CompileKind.FireAndForgetQuery)]
        public void LaterCompilesDoNotPayForReferencesAgain(CompileKind kind)
        {
            var windowName = $"RefWindow{Next()}";
            var window = kind == CompileKind.FireAndForgetQuery
                ? Compile(
                    $"@public create window {windowName}#keepall as SupportBean;\n",
                    DefaultConfiguration(typeof(SupportBean)))
                : null;

            // returns the bytes allocated by one compile of the case; configuration and text are made beforehand
            long Measure(Func<Type[], Configuration> makeConfiguration)
            {
                var configuration = makeConfiguration(new[] { typeof(SupportBean) });
                switch (kind) {
                    case CompileKind.Statement: {
                        var epl = StatementModule();
                        return AllocatedBy(() => Compile(epl, configuration));
                    }

                    case CompileKind.InlinedClass: {
                        var epl = InlinedClassModule();
                        return AllocatedBy(() => Compile(epl, configuration));
                    }

                    default: {
                        var epl = $"select * from {windowName} where IntPrimitive = {Next()}";
                        return AllocatedBy(() => CompileQuery(epl, configuration, window));
                    }
                }
            }

            Measure(DefaultConfiguration);
            Measure(ReReadingConfiguration);

            var byDefault = Enumerable.Range(0, MEASURED_COMPILES).Select(_ => Measure(DefaultConfiguration)).ToList();
            var byReReading = Enumerable.Range(0, MEASURED_COMPILES).Select(_ => Measure(ReReadingConfiguration)).ToList();

            var ratio = (double) byDefault.Min() / byReReading.Min();
            var summary =
                $"{kind}: least bytes allocated by a compile: default {byDefault.Min()}, " +
                $"re-reading {byReReading.Min()}, ratio {ratio:F2}";
            TestContext.Out.WriteLine(summary);

            Assert.That(ratio, Is.LessThanOrEqualTo(ALLOCATION_LIMIT), summary);
        }

        // --- compiles at the same time

        [Test]
        [TestCase(0, "One")]
        [TestCase(8, "Two")]
        public void ConcurrentCompilesWithSeparateConfigurationsAreCorrect(int poolThreads, string lateAssembly)
        {
            var lateType = LoadLateEventType(lateAssembly);

            var configurations = new Configuration[THREADS];
            var constants = new int[THREADS, MODULES_PER_THREAD, STATEMENTS_PER_MODULE];
            var modules = new string[THREADS, MODULES_PER_THREAD];
            for (var t = 0; t < THREADS; t++) {
                configurations[t] = DefaultConfiguration(lateType, typeof(CompilerReferencesEvent));
                configurations[t].Compiler.ByteCode.ThreadPoolCompilerNumThreads = poolThreads;
                for (var m = 0; m < MODULES_PER_THREAD; m++) {
                    var epl = "";
                    for (var s = 0; s < STATEMENTS_PER_MODULE; s++) {
                        constants[t, m, s] = Next();
                        epl +=
                            $"@name('s{s}') select {constants[t, m, s]} as marker, " +
                            "a.LateValue as lateValue, b.TestValue as testValue " +
                            $"from {lateType.Name}#lastevent as a, CompilerReferencesEvent#lastevent as b;\n";
                    }

                    modules[t, m] = epl;
                }
            }

            var compiled = new EPCompiled[THREADS, MODULES_PER_THREAD];
            var failures = new Exception[THREADS];
            using (var start = new Barrier(THREADS)) {
                var threads = Enumerable.Range(0, THREADS)
                    .Select(
                        t => new Thread(
                            () => {
                                try {
                                    start.SignalAndWait();
                                    for (var m = 0; m < MODULES_PER_THREAD; m++) {
                                        compiled[t, m] = Compile(modules[t, m], configurations[t]);
                                    }
                                }
                                catch (Exception e) {
                                    failures[t] = e;
                                }
                            }))
                    .ToList();
                threads.ForEach(_ => _.Start());
                threads.ForEach(_ => _.Join());
            }

            Assert.That(failures.Where(_ => _ != null).Select(_ => _.ToString()), Is.Empty, "compiles that threw");

            for (var t = 0; t < THREADS; t++) {
                var runtime = NewRuntime(configurations[t]);
                try {
                    var received = new List<IDictionary<string, List<object>>>();
                    for (var m = 0; m < MODULES_PER_THREAD; m++) {
                        received.Add(DeployAndListen(runtime, compiled[t, m], "marker"));
                    }

                    runtime.EventService.SendEventBean(NewLateEvent(lateType, t), lateType.Name);
                    runtime.EventService.SendEventBean(
                        new CompilerReferencesEvent { TestValue = t },
                        "CompilerReferencesEvent");

                    for (var m = 0; m < MODULES_PER_THREAD; m++) {
                        for (var s = 0; s < STATEMENTS_PER_MODULE; s++) {
                            Assert.That(
                                received[m][$"s{s}"],
                                Is.EqualTo(new object[] { constants[t, m, s] }),
                                $"thread {t}, module {m}, statement {s}");
                        }
                    }
                }
                finally {
                    runtime.Destroy();
                }
            }
        }

        // --- an assembly loaded later

        [Test]
        public void AssemblyLoadedAfterAnEarlierCompileCanBeUsed()
        {
            AssertNotLoaded("NEsper.Support.LateAssemblyThree");
            var earlier = DefaultConfiguration(typeof(CompilerReferencesEvent));
            Compile($"@name('s0') select TestValue + {Next()} as c from CompilerReferencesEvent;\n", earlier);

            var lateType = LoadLateEventType("Three");

            foreach (var configuration in new[] { earlier, DefaultConfiguration() }) {
                configuration.Common.AddEventType(lateType);
                var value = Next();
                var compiled = Compile(
                    $"@name('s0') select LateValue from {lateType.Name}(LateValue != -{value});\n",
                    configuration);

                var runtime = NewRuntime(configuration);
                try {
                    var received = DeployAndListen(runtime, compiled, "LateValue");
                    runtime.EventService.SendEventBean(NewLateEvent(lateType, value), lateType.Name);
                    Assert.That(received["s0"], Is.EqualTo(new object[] { value }));
                }
                finally {
                    runtime.Destroy();
                }
            }
        }

        // --- registered resolver and provider

        private class SwitchableResolver
        {
            public int Calls;
            public bool Withhold;

            public MetadataReference Resolve(Assembly assembly)
            {
                Interlocked.Increment(ref Calls);
                if (string.IsNullOrEmpty(assembly.Location) ||
                    (Withhold && assembly == typeof(CompilerReferencesEvent).Assembly)) {
                    return null;
                }

                return MetadataReference.CreateFromFile(assembly.Location);
            }
        }

        private class SwitchableProvider
        {
            public int Calls;
            public bool Supply;

            public IEnumerable<MetadataReference> Provide()
            {
                Interlocked.Increment(ref Calls);
                return Supply
                    ? new[] { MetadataReference.CreateFromFile(typeof(CompilerReferencesEvent).Assembly.Location) }
                    : Array.Empty<MetadataReference>();
            }
        }

        private static string EventClassStatement()
        {
            return $"@name('s0') select TestValue + {Next()} as c from CompilerReferencesEvent;\n";
        }

        private static string EventClassInlinedModule()
        {
            var id = Next();
            return
                "create inlined_class \"\"\"\n" +
                $" namespace RefNs{id} {{\n" +
                "   public class Reader {\n" +
                "     public static int Read() {\n" +
                $"       return new {typeof(CompilerReferencesEvent).FullName}().TestValue + {id};\n" +
                "     }\n" +
                "   }\n" +
                " }\n" +
                "\"\"\";\n" +
                $"@name('s0') select RefNs{id}.Reader.Read() as c from SupportBean;\n";
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void RegisteredResolverAndProviderDecideTheirOwnCompilesOnly(bool inlinedClass)
        {
            var byDefault = DefaultConfiguration(typeof(CompilerReferencesEvent));
            for (var i = 0; i < 3; i++) {
                Compile(EventClassStatement(), byDefault);
            }

            var resolver = new SwitchableResolver();
            var provider = new SwitchableProvider();
            var registered = RegisteredConfiguration(
                resolver.Resolve,
                provider.Provide,
                typeof(CompilerReferencesEvent),
                typeof(SupportBean));

            var steps = new[] {
                (withhold: false, supply: false, fails: false),
                (withhold: true, supply: false, fails: true),
                (withhold: true, supply: true, fails: false),
                (withhold: false, supply: false, fails: false)
            };

            for (var i = 0; i < steps.Length; i++) {
                var step = steps[i];
                var label = $"compile {i + 1}";
                resolver.Withhold = step.withhold;
                provider.Supply = step.supply;
                var resolverCalls = resolver.Calls;
                var providerCalls = provider.Calls;

                var epl = inlinedClass ? EventClassInlinedModule() : EventClassStatement();
                if (step.fails) {
                    Assert.That(() => Compile(epl, registered), Throws.InstanceOf<EPCompileException>(), label);
                }
                else {
                    Assert.That(() => Compile(epl, registered), Throws.Nothing, label);
                }

                Assert.That(resolver.Calls, Is.GreaterThan(resolverCalls), $"{label}: resolver not asked");
                Assert.That(provider.Calls, Is.GreaterThan(providerCalls), $"{label}: provider not asked");

                resolverCalls = resolver.Calls;
                providerCalls = provider.Calls;
                Assert.That(
                    () => Compile(EventClassStatement(), DefaultConfiguration(typeof(CompilerReferencesEvent))),
                    Throws.Nothing,
                    $"default compile after {label}");
                Assert.That(resolver.Calls, Is.EqualTo(resolverCalls), $"resolver asked by the default compile after {label}");
                Assert.That(provider.Calls, Is.EqualTo(providerCalls), $"provider asked by the default compile after {label}");
            }
        }

        // --- lifetime

        /// <summary>
        /// Compiles a named window module and a module that selects from it, and returns only weak references to what
        /// took part.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<KeyValuePair<string, WeakReference>> CompileCycle(bool registeredResolver)
        {
            var resolver = registeredResolver ? new ReReadingResolver() : null;
            var configuration = registeredResolver
                ? RegisteredConfiguration(resolver.Resolve, null, typeof(SupportBean))
                : DefaultConfiguration(typeof(SupportBean));

            var windowName = $"RefWindow{Next()}";
            var first = Compile($"@public create window {windowName}#keepall as SupportBean;\n", configuration);
            var second = Compile($"@name('s0') select * from {windowName};\n", configuration, first);

            var references = new List<KeyValuePair<string, WeakReference>>();

            void Track(string label, object target)
            {
                references.Add(new KeyValuePair<string, WeakReference>(label, new WeakReference(target)));
            }

            Track("configuration", configuration);
            Track("container", configuration.Container);
            if (resolver != null) {
                Track("resolver", resolver);
            }

            foreach (var compiled in new[] { first, second }) {
                Assert.That(compiled.CompiledAssemblies, Is.Not.Empty);
                Track("compiled module", compiled);
                foreach (var assembly in compiled.CompiledAssemblies) {
                    Track("compiled assembly", assembly);
                }
            }

            return references;
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void CompilesDoNotKeepConfigurationsOrCompiledModulesAlive(bool registeredResolver)
        {
            CompileCycle(registeredResolver);

            var references = new List<KeyValuePair<string, WeakReference>>();
            for (var i = 0; i < CYCLES; i++) {
                references.AddRange(CompileCycle(registeredResolver));
            }

            for (var i = 0; i < COLLECTION_ROUNDS && references.Any(_ => _.Value.IsAlive); i++) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            var alive = references
                .Where(_ => _.Value.IsAlive)
                .GroupBy(_ => _.Key)
                .Select(_ => $"{_.Key}: {_.Count()}")
                .ToList();
            Assert.That(alive, Is.Empty, "objects still alive after collection");
        }
    }
}
