using System;
using System.Linq;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// Characterizes how many assemblies a module compiles into, and verifies that the module still
    /// deploys and runs in each packaging mode.
    /// </summary>
    [TestFixture]
    public class TestAssemblyPackaging : AbstractRuntimeTest
    {
        private const string MODULE =
            "@name('s1') select * from SupportBean#length(3);\n" +
            "@name('s2') select count(*) as c from SupportBean;\n" +
            "@name('s3') select TheString from SupportBean where IntPrimitive > 5;\n" +
            "@name('s4') insert into OutStream select TheString as s from SupportBean;\n";

        private const int STATEMENT_COUNT = 4;

        private Configuration MakeConfiguration(bool singleAssembly, int threads)
        {
            var configuration = new Configuration(Container);
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Compiler.ByteCode.IsSingleAssemblyPerModule = singleAssembly;
            configuration.Compiler.ByteCode.ThreadPoolCompilerNumThreads = threads;
            return configuration;
        }

        private static int CountTypes(EPCompiled compiled, string suffix)
        {
            return compiled.Artifacts
                .SelectMany(_ => _.TypeNames)
                .Count(_ => _.Contains(suffix));
        }

        private static void Report(string label, EPCompiled compiled)
        {
            TestContext.Out.WriteLine(
                $"{label}: artifacts={compiled.Artifacts.Count} " +
                $"types=[{string.Join(",", compiled.Artifacts.Select(_ => _.TypeNames.Count()))}] " +
                $"stmtProviders={CountTypes(compiled, "StatementProvider")}");
        }

        [Test]
        [TestCase(false, 0)]
        [TestCase(false, 8)]
        [TestCase(true, 0)]
        [TestCase(true, 8)]
        public void TestModuleCompilesDeploysAndRuns(bool singleAssembly, int threads)
        {
            var configuration = MakeConfiguration(singleAssembly, threads);
            var compiler = EPCompilerProvider.Compiler;
            var compiled = compiler.Compile(
                compiler.ParseModule(MODULE),
                new CompilerArguments(configuration));
            Report($"single={singleAssembly} threads={threads}", compiled);

            // Baseline quirk: with the thread pool active (default) and more than one statement, the per-statement
            // assemblies are registered with the compile-time repository but are not added to EPCompiled.Artifacts.
            // Layout is therefore only asserted where it is complete.
            if (singleAssembly || threads == 0) {
                Assert.That(CountTypes(compiled, "StatementProvider"), Is.EqualTo(STATEMENT_COUNT));
                Assert.That(CountTypes(compiled, "ModuleProvider"), Is.EqualTo(1));
            }

            if (singleAssembly) {
                Assert.That(compiled.Artifacts.Count, Is.EqualTo(1));
            }
            else if (threads == 0) {
                Assert.That(compiled.Artifacts.Count, Is.EqualTo(STATEMENT_COUNT + 1));
            }

            var runtime = EPRuntimeProvider.GetRuntime(
                $"TestAssemblyPackaging-{singleAssembly}-{threads}-{Guid.NewGuid():N}",
                configuration);
            try {
                var deployment = runtime.DeploymentService.Deploy(compiled);
                Assert.That(deployment.Statements.Length, Is.EqualTo(STATEMENT_COUNT));

                runtime.EventService.SendEventBean(new SupportBean("E1", 10), "SupportBean");
                runtime.EventService.SendEventBean(new SupportBean("E2", 1), "SupportBean");

                var s2 = deployment.Statements.Single(_ => _.Name == "s2");
                Assert.That(s2.First().Get("c"), Is.EqualTo(2L));

                var s1 = deployment.Statements.Single(_ => _.Name == "s1");
                Assert.That(s1.Count(), Is.EqualTo(2));

                runtime.DeploymentService.Undeploy(deployment.DeploymentId);
            }
            finally {
                runtime.Destroy();
            }
        }
    }
}
