using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.hook.singlerowfunc;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// Guards the lifetime of compiled artifacts: repeated compile / deploy / undeploy cycles must not grow the
    /// default artifact repository or the default assembly load context, and each deployment's load context must
    /// be collectible after undeploy.
    /// </summary>
    [TestFixture]
    [Category("ArtifactLifetime")]
    public class TestArtifactLifetime : AbstractRuntimeTest
    {
        private const string MODULE =
            "@name('s1') select * from SupportBean#length(3);\n" +
            "@name('s2') select count(*) as c from SupportBean;\n";

        private const string MODULE_JSON =
            "@public @buseventtype create json schema JsonEvent(p0 string);\n" +
            "@name('s2') select count(*) as c from JsonEvent;\n";

        private static readonly string MODULE_INLINED_CLASS =
            "create inlined_class \"\"\"\n" +
            " namespace %NAMESPACE% {\n" +
            "   [" + typeof(ExtensionSingleRowFunctionAttribute).FullName + "(Name=\"twice\", MethodName=\"Twice\")]\n" +
            "   public class TwiceHelper {\n" +
            "     public static int Twice(int value) { return value * 2; }\n" +
            "   }\n" +
            " }\n" +
            "\"\"\";\n" +
            "@name('s2') select twice(IntPrimitive) as c from SupportBean#lastevent;\n";

        private const string MODULE_WINDOW =
            "@public create window MyWindow#keepall as SupportBean;\n" +
            "insert into MyWindow select * from SupportBean;\n";

        private const int CYCLES = 20;

        private Configuration MakeConfiguration(bool singleAssembly, int threads)
        {
            var configuration = new Configuration(Container);
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Compiler.ByteCode.IsSingleAssemblyPerModule = singleAssembly;
            configuration.Compiler.ByteCode.ThreadPoolCompilerNumThreads = threads;
            return configuration;
        }

        private IArtifactRepository DefaultRepository =>
            Container.Resolve<IArtifactRepositoryManager>().DefaultRepository;

        private int DefaultLoadContextAssemblyCount =>
            ((ArtifactRepositoryAssemblyLoadContext) DefaultRepository).AssemblyLoadContext.Assemblies.Count();

        /// <summary>
        /// Weak references to the load contexts that the compiles of the current cycles loaded assemblies into.  A
        /// compile loads its inlined classes and JSON types into a context of its own, which must be collectible once
        /// the compile returns.  The context is captured when it loads an assembly: once unloaded it is no longer
        /// listed by <see cref="AssemblyLoadContext.All"/>.
        /// </summary>
        private static readonly List<WeakReference> CompileLoadContexts = new List<WeakReference>();

        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            var context = AssemblyLoadContext.GetLoadContext(args.LoadedAssembly);
            if (context?.Name?.StartsWith(ModuleLoadContext.NAME_PREFIX + "compile-") ?? false) {
                lock (CompileLoadContexts) {
                    if (!CompileLoadContexts.Any(_ => _.Target == context)) {
                        CompileLoadContexts.Add(new WeakReference(context));
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static T TrackCompileLoadContexts<T>(Func<T> compile)
        {
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            try {
                return compile.Invoke();
            }
            finally {
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
            }
        }

        private static EPCompiled Compile(string epl, Configuration configuration)
        {
            var compiler = EPCompilerProvider.Compiler;
            return TrackCompileLoadContexts(
                () => compiler.Compile(compiler.ParseModule(epl), new CompilerArguments(configuration)));
        }

        /// <summary>
        /// Returns a weak reference to the load context of a deployment, or none when the deployment has no load
        /// context of its own (in which case its assemblies show up as growth of the default load context).
        /// </summary>
        private static IEnumerable<WeakReference> LoadContextOf(string deploymentId)
        {
            return AssemblyLoadContext.All
                .Where(_ => _.Name == ModuleLoadContext.NAME_PREFIX + deploymentId)
                .Select(_ => new WeakReference(_))
                .ToList();
        }

        private static void AssertCount(EPDeployment deployment, object expected)
        {
            var s2 = deployment.Statements.Single(_ => _.Name == "s2");
            Assert.That(s2.First().Get("c"), Is.EqualTo(expected));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IList<WeakReference> CompileDeployUndeploy(EPRuntime runtime, Configuration configuration)
        {
            var deployment = runtime.DeploymentService.Deploy(Compile(MODULE, configuration));
            runtime.EventService.SendEventBean(new SupportBean("E1", 10), "SupportBean");
            AssertCount(deployment, 1L);

            var loadContexts = LoadContextOf(deployment.DeploymentId).ToList();
            runtime.DeploymentService.Undeploy(deployment.DeploymentId);
            return loadContexts;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IList<WeakReference> CompileDeployUndeployJson(EPRuntime runtime, Configuration configuration)
        {
            var deployment = runtime.DeploymentService.Deploy(Compile(MODULE_JSON, configuration));
            runtime.EventService.SendEventJson("{\"p0\": \"E1\"}", "JsonEvent");
            AssertCount(deployment, 1L);

            var loadContexts = LoadContextOf(deployment.DeploymentId).ToList();
            runtime.DeploymentService.Undeploy(deployment.DeploymentId);
            return loadContexts;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IList<WeakReference> CompileDeployUndeployInlinedClass(
            EPRuntime runtime,
            Configuration configuration)
        {
            // a namespace per cycle, so that a copy retained from an earlier cycle cannot satisfy this one
            var epl = MODULE_INLINED_CLASS.Replace("%NAMESPACE%", "ns" + Guid.NewGuid().ToString("N"));
            var deployment = runtime.DeploymentService.Deploy(Compile(epl, configuration));
            runtime.EventService.SendEventBean(new SupportBean("E1", 10), "SupportBean");
            AssertCount(deployment, 20);

            var loadContexts = LoadContextOf(deployment.DeploymentId).ToList();
            runtime.DeploymentService.Undeploy(deployment.DeploymentId);
            return loadContexts;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IList<WeakReference> CompileRolloutUndeploy(EPRuntime runtime, Configuration configuration)
        {
            var rollout = runtime.DeploymentService.Rollout(
                new[] {
                    new EPDeploymentRolloutCompiled(Compile(MODULE, configuration)),
                    new EPDeploymentRolloutCompiled(Compile(MODULE, configuration))
                });
            runtime.EventService.SendEventBean(new SupportBean("E1", 10), "SupportBean");

            var loadContexts = new List<WeakReference>();
            foreach (var item in rollout.Items) {
                AssertCount(item.Deployment, 1L);
                loadContexts.AddRange(LoadContextOf(item.Deployment.DeploymentId));
            }

            foreach (var item in rollout.Items) {
                runtime.DeploymentService.Undeploy(item.Deployment.DeploymentId);
            }

            return loadContexts;
        }

        /// <summary>
        /// Returns weak references to the load contexts of fire-and-forget queries that are still loaded.
        /// </summary>
        private static IEnumerable<WeakReference> FireAndForgetLoadContexts()
        {
            return AssemblyLoadContext.All
                .Where(_ => _.Name?.StartsWith(ModuleLoadContext.NAME_PREFIX + "faf-") ?? false)
                .Select(_ => new WeakReference(_))
                .ToList();
        }

        private static EPCompiled CompileQuery(string epl, EPRuntime runtime, Configuration configuration)
        {
            var arguments = new CompilerArguments(configuration);
            arguments.Path.Add(runtime.RuntimePath);
            return TrackCompileLoadContexts(() => EPCompilerProvider.Compiler.CompileQuery(epl, arguments));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IList<WeakReference> CompileExecuteFireAndForget(EPRuntime runtime, Configuration configuration)
        {
            var compiled = CompileQuery("select count(*) as c from MyWindow", runtime, configuration);

            var result = runtime.FireAndForgetService.ExecuteQuery(compiled);
            Assert.That(result.Array.Single().Get("c"), Is.EqualTo(1L));

            var references = new List<WeakReference> { new WeakReference(compiled) };
            references.AddRange(FireAndForgetLoadContexts());
            return references;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IList<WeakReference> CompilePrepareFireAndForget(
            EPRuntime runtime,
            Configuration configuration,
            bool close)
        {
            var compiled = CompileQuery("select count(*) as c from MyWindow", runtime, configuration);

            var prepared = runtime.FireAndForgetService.PrepareQuery(compiled);
            for (var i = 0; i < 2; i++) {
                Assert.That(prepared.Execute().Array.Single().Get("c"), Is.EqualTo(1L));
            }

            var references = new List<WeakReference> { new WeakReference(compiled), new WeakReference(prepared) };
            references.AddRange(FireAndForgetLoadContexts());
            if (close) {
                prepared.Close();
            }

            return references;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IList<WeakReference> CompilePrepareParameterizedFireAndForget(
            EPRuntime runtime,
            Configuration configuration,
            bool close)
        {
            var compiled = CompileQuery(
                "select count(*) as c from MyWindow where IntPrimitive = ?:value:int",
                runtime,
                configuration);

            var prepared = runtime.FireAndForgetService.PrepareQueryWithParameters(compiled);
            prepared.SetObject("value", 10);
            Assert.That(runtime.FireAndForgetService.ExecuteQuery(prepared).Array.Single().Get("c"), Is.EqualTo(1L));

            var references = new List<WeakReference> { new WeakReference(compiled), new WeakReference(prepared) };
            references.AddRange(FireAndForgetLoadContexts());
            if (close) {
                prepared.Close();
            }

            return references;
        }

        private static bool AwaitCollected(IList<WeakReference> references)
        {
            // several rounds: a finalizer may only start an unload, which completes on a later collection
            for (var i = 0; i < 20 && references.Any(_ => _.IsAlive); i++) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            return references.All(_ => !_.IsAlive);
        }

        /// <summary>
        /// Runs a cycle once to warm up, so that one-off artifacts are not counted as growth, then runs it
        /// <see cref="CYCLES"/> times and asserts that nothing it produced is retained, including the load contexts of
        /// its compiles.  Managed heap size is not asserted: fixtures running in parallel in the same process make it
        /// too noisy.
        /// </summary>
        /// <param name="label">label for the output</param>
        /// <param name="cycle">the cycle, returning weak references to what it produced</param>
        /// <param name="expectCompileLoads">true when each compile loads assemblies (inlined classes, JSON types), so
        /// each cycle's compile load context must be seen</param>
        private void AssertCyclesDoNotRetainArtifacts(
            string label,
            Func<IList<WeakReference>> cycle,
            bool expectCompileLoads = false)
        {
            AwaitCollected(cycle.Invoke());
            CompileLoadContexts.Clear();
            var artifactsBefore = DefaultRepository.Artifacts.Count();
            var assembliesBefore = DefaultLoadContextAssemblyCount;

            var references = new List<WeakReference>();
            for (var i = 0; i < CYCLES; i++) {
                references.AddRange(cycle.Invoke());
            }

            // the compiles' own load contexts are tracked too, for the compiles that loaded anything
            var compileLoadContexts = CompileLoadContexts.ToList();
            CompileLoadContexts.Clear();
            if (expectCompileLoads) {
                Assert.That(compileLoadContexts, Has.Count.EqualTo(CYCLES), "compile load contexts seen");
            }

            references.AddRange(compileLoadContexts);

            var collected = AwaitCollected(references);
            var artifactsAfter = DefaultRepository.Artifacts.Count();
            var assembliesAfter = DefaultLoadContextAssemblyCount;

            TestContext.Out.WriteLine(
                $"{label}: " +
                $"default-repository artifacts {artifactsBefore} -> {artifactsAfter}, " +
                $"default-load-context assemblies {assembliesBefore} -> {assembliesAfter}, " +
                $"tracked objects alive {references.Count(_ => _.IsAlive)}/{references.Count} " +
                $"[{string.Join(",", references.Select((_, i) => _.IsAlive ? i : -1).Where(_ => _ >= 0))}]");

            Assert.That(collected, Is.True, "objects produced by a cycle were not collected");
            Assert.That(assembliesAfter, Is.EqualTo(assembliesBefore), "default load context grew");
            Assert.That(artifactsAfter, Is.EqualTo(artifactsBefore), "default repository grew");
        }

        private void WithRuntime(Configuration configuration, Action<EPRuntime> action)
        {
            var runtime = EPRuntimeProvider.GetRuntime($"TestArtifactLifetime-{Guid.NewGuid():N}", configuration);
            try {
                action.Invoke(runtime);
            }
            finally {
                runtime.Destroy();
            }
        }

        [Test]
        [TestCase(false, 0)]
        [TestCase(false, 8)]
        [TestCase(true, 0)]
        [TestCase(true, 8)]
        public void TestRepeatedCyclesDoNotRetainArtifacts(bool singleAssembly, int threads)
        {
            var configuration = MakeConfiguration(singleAssembly, threads);
            WithRuntime(
                configuration,
                runtime => AssertCyclesDoNotRetainArtifacts(
                    $"deploy single={singleAssembly} threads={threads}",
                    () => CompileDeployUndeploy(runtime, configuration)));
        }

        [Test]
        public void TestJsonSchemaCyclesDoNotRetainArtifacts()
        {
            var configuration = MakeConfiguration(false, 0);
            WithRuntime(
                configuration,
                runtime => AssertCyclesDoNotRetainArtifacts(
                    "json schema",
                    () => CompileDeployUndeployJson(runtime, configuration),
                    expectCompileLoads: true));
        }

        [Test]
        public void TestInlinedClassCyclesDoNotRetainArtifacts()
        {
            var configuration = MakeConfiguration(false, 0);
            WithRuntime(
                configuration,
                runtime => AssertCyclesDoNotRetainArtifacts(
                    "inlined class",
                    () => CompileDeployUndeployInlinedClass(runtime, configuration),
                    expectCompileLoads: true));
        }

        [Test]
        public void TestRolloutCyclesDoNotRetainArtifacts()
        {
            var configuration = MakeConfiguration(false, 0);
            WithRuntime(
                configuration,
                runtime => AssertCyclesDoNotRetainArtifacts(
                    "rollout",
                    () => CompileRolloutUndeploy(runtime, configuration)));
        }

        [Test]
        public void TestFireAndForgetCyclesDoNotRetainArtifacts()
        {
            var configuration = MakeConfiguration(false, 0);
            WithRuntime(
                configuration,
                runtime => {
                    runtime.DeploymentService.Deploy(Compile(MODULE_WINDOW, configuration));
                    runtime.EventService.SendEventBean(new SupportBean("E1", 10), "SupportBean");
                    AssertCyclesDoNotRetainArtifacts(
                        "fire-and-forget",
                        () => CompileExecuteFireAndForget(runtime, configuration));
                });
        }

        /// <summary>
        /// A prepared query that is closed releases its load context on close; one that is not is released when
        /// the prepared query is collected.
        /// </summary>
        [Test]
        [TestCase(true)]
        [TestCase(false)]
        public void TestPreparedFireAndForgetCyclesDoNotRetainArtifacts(bool close)
        {
            var configuration = MakeConfiguration(false, 0);
            WithRuntime(
                configuration,
                runtime => {
                    runtime.DeploymentService.Deploy(Compile(MODULE_WINDOW, configuration));
                    runtime.EventService.SendEventBean(new SupportBean("E1", 10), "SupportBean");
                    AssertCyclesDoNotRetainArtifacts(
                        $"prepared fire-and-forget close={close}",
                        () => CompilePrepareFireAndForget(runtime, configuration, close));
                    AssertCyclesDoNotRetainArtifacts(
                        $"prepared parameterized fire-and-forget close={close}",
                        () => CompilePrepareParameterizedFireAndForget(runtime, configuration, close));
                });
        }
    }
}
