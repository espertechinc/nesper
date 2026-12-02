using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// Load contexts created on failure paths and by compiler entry points other than <c>Compile</c> must be
    /// collectible too: a failed compile, a failed deploy, <c>SyntaxValidate</c> and <c>EplToModel</c>.
    /// </summary>
    [TestFixture]
    [Category("ArtifactLifetime")]
    public class TestArtifactLifetimeFailures : AbstractRuntimeTest
    {
        private const int CYCLES = 20;

        private const string INLINED_CLASS =
            "create inlined_class \"\"\"\n" +
            "  public class FailHelper {\n" +
            "    public static int Twice(int value) { return value * 2; }\n" +
            "  }\n" +
            "\"\"\";\n";

        // the inlined class compiles; the statement after it fails validation
        private const string MODULE_FAILS_AFTER_CLASS =
            INLINED_CLASS +
            "@name('s0') select FailHelper.Twice(IntPrimitive) as c, NoSuchProperty from SupportBean;\n";

        // a second deployment of this module fails: the named window already exists
        private const string MODULE_WINDOW_WITH_CLASS =
            INLINED_CLASS +
            "@public create window FailWindow#keepall as SupportBean;\n" +
            "@name('s0') select FailHelper.Twice(IntPrimitive) as c from FailWindow;\n";

        private Configuration MakeConfiguration()
        {
            var configuration = new Configuration(Container);
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Compiler.ByteCode.ThreadPoolCompilerNumThreads = 0;
            return configuration;
        }

        private static int DefaultLoadContextCompiledAssemblyCount =>
            AssemblyLoadContext.Default.Assemblies.Count(_ => CompiledAssembly.IsCompiledAssemblyName(_.GetName().Name));

        /// <summary>
        /// Captures weak references to the module load contexts that assemblies are loaded into on the calling
        /// thread while the action runs.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<WeakReference> TrackLoadContexts(Action action)
        {
            var threadId = Thread.CurrentThread.ManagedThreadId;
            var contexts = new List<WeakReference>();

            void OnLoad(object sender, AssemblyLoadEventArgs args)
            {
                if (Thread.CurrentThread.ManagedThreadId != threadId) {
                    return;
                }

                var context = AssemblyLoadContext.GetLoadContext(args.LoadedAssembly);
                if (context?.Name?.StartsWith(ModuleLoadContext.NAME_PREFIX) ?? false) {
                    if (!contexts.Any(_ => _.Target == context)) {
                        contexts.Add(new WeakReference(context));
                    }
                }
            }

            AppDomain.CurrentDomain.AssemblyLoad += OnLoad;
            try {
                action.Invoke();
            }
            finally {
                AppDomain.CurrentDomain.AssemblyLoad -= OnLoad;
            }

            return contexts;
        }

        private static bool AwaitCollected(IList<WeakReference> references)
        {
            for (var i = 0; i < 20 && references.Any(_ => _.IsAlive); i++) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return references.All(_ => !_.IsAlive);
        }

        private void AssertCyclesRetainNothing(string label, Func<List<WeakReference>> cycle, bool expectLoads)
        {
            AwaitCollected(cycle.Invoke());
            var before = DefaultLoadContextCompiledAssemblyCount;

            var references = new List<WeakReference>();
            for (var i = 0; i < CYCLES; i++) {
                references.AddRange(cycle.Invoke());
            }

            if (expectLoads) {
                Assert.That(references, Has.Count.GreaterThanOrEqualTo(CYCLES), $"{label}: load contexts seen");
            }

            var collected = AwaitCollected(references);
            var after = DefaultLoadContextCompiledAssemblyCount;
            TestContext.Out.WriteLine(
                $"{label}: default-context compiled assemblies {before} -> {after}, " +
                $"load contexts alive {references.Count(_ => _.IsAlive)}/{references.Count}");

            Assert.That(collected, Is.True, $"{label}: load contexts were not collected");
            Assert.That(after, Is.EqualTo(before), $"{label}: compiled assemblies loaded into the default load context");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private List<WeakReference> FailingCompile(Configuration configuration)
        {
            return TrackLoadContexts(
                () => {
                    var compiler = EPCompilerProvider.Compiler;
                    Assert.Throws<EPCompileException>(
                        () => compiler.Compile(MODULE_FAILS_AFTER_CLASS, new CompilerArguments(configuration)));
                });
        }

        [Test]
        public void TestFailedCompileCyclesDoNotRetainArtifacts()
        {
            var configuration = MakeConfiguration();
            AssertCyclesRetainNothing("failed compile", () => FailingCompile(configuration), true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private List<WeakReference> SyntaxValidateAndEplToModel(Configuration configuration)
        {
            return TrackLoadContexts(
                () => {
                    var compiler = EPCompilerProvider.Compiler;
                    compiler.SyntaxValidate(
                        compiler.ParseModule(MODULE_WINDOW_WITH_CLASS),
                        new CompilerArguments(configuration));
                    compiler.EplToModel(
                        "select FailHelper.Twice(IntPrimitive) as c from SupportBean",
                        configuration);
                });
        }

        [Test]
        public void TestSyntaxValidateAndEplToModelCyclesDoNotRetainArtifacts()
        {
            var configuration = MakeConfiguration();
            AssertCyclesRetainNothing("syntax validate / epl to model", () => SyntaxValidateAndEplToModel(configuration), false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<WeakReference> FailingDeploy(EPRuntime runtime, EPCompiled compiled)
        {
            return TrackLoadContexts(
                () => {
                    var ex = Assert.Catch<EPDeployException>(() => runtime.DeploymentService.Deploy(compiled));
                    Assert.That(ex.Message, Does.Contain("FailWindow"));
                })
                .Where(_ => !(((AssemblyLoadContext) _.Target)?.Name?.StartsWith(ModuleLoadContext.NAME_PREFIX + "compile-") ?? false))
                .ToList();
        }

        [Test]
        public void TestFailedDeployCyclesDoNotRetainArtifacts()
        {
            var configuration = MakeConfiguration();
            var runtime = EPRuntimeProvider.GetRuntime($"TestArtifactLifetimeFailures-{Guid.NewGuid():N}", configuration);
            try {
                var compiler = EPCompilerProvider.Compiler;
                var compiled = compiler.Compile(MODULE_WINDOW_WITH_CLASS, new CompilerArguments(configuration));
                var first = runtime.DeploymentService.Deploy(compiled);
                runtime.EventService.SendEventBean(new SupportBean("E1", 21), "SupportBean");

                AssertCyclesRetainNothing("failed deploy", () => FailingDeploy(runtime, compiled), false);

                // the surviving deployment is unaffected by the failed ones
                runtime.EventService.SendEventBean(new SupportBean("E2", 4), "SupportBean");
                Assert.That(runtime.DeploymentService.GetDeployment(first.DeploymentId), Is.Not.Null);
                var s0 = first.Statements.Single(_ => _.Name == "s0");
                Assert.That(s0.Select(_ => _.Get("c")).ToList(), Is.Empty); // window is empty: nothing inserts into it
            }
            finally {
                runtime.Destroy();
            }
        }
    }
}
