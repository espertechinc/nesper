using System;
using System.IO;
using System.Linq;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.client.util;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// Round-trips compiled modules and fire-and-forget queries through <see cref="EPCompiledIOUtil"/>: what is read
    /// back holds the same assemblies and manifest, and deploys or executes in a runtime that never saw the original.
    /// </summary>
    [TestFixture]
    public class TestEPCompiledIOUtil : AbstractRuntimeTest
    {
        // an inlined class, a JSON event type and a statement using both, so the module has several assemblies
        private const string MODULE =
            "create inlined_class \"\"\"\n" +
            "  public class IOUtilTwice {\n" +
            "    public static int Twice(int value) { return value * 2; }\n" +
            "  }\n" +
            "\"\"\";\n" +
            "@public @buseventtype create json schema IOUtilEvent(p0 string, p1 int);\n" +
            "@name('s0') select p0, IOUtilTwice.Twice(p1) as c from IOUtilEvent#lastevent;\n";

        private const string WINDOW_MODULE =
            "@public create window IOUtilWindow#keepall as SupportBean;\n" +
            "insert into IOUtilWindow select * from SupportBean;\n";

        private string _directory;

        [SetUp]
        public void SetUpDirectory()
        {
            _directory = Path.Combine(Path.GetTempPath(), "TestEPCompiledIOUtil-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        [TearDown]
        public void TearDownDirectory()
        {
            Directory.Delete(_directory, true);
        }

        private Configuration MakeConfiguration(bool singleAssembly = false)
        {
            var configuration = new Configuration(Container);
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Compiler.ByteCode.IsSingleAssemblyPerModule = singleAssembly;
            return configuration;
        }

        private FileInfo NewFile()
        {
            return new FileInfo(Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".epcompiled"));
        }

        private EPCompiled WriteAndRead(EPCompiled compiled)
        {
            var file = NewFile();
            EPCompiledIOUtil.Write(compiled, file);
            return EPCompiledIOUtil.Read(file);
        }

        private static void AssertSameContent(EPCompiled expected, EPCompiled actual)
        {
            Assert.That(actual.Manifest.CompilerVersion, Is.EqualTo(expected.Manifest.CompilerVersion));
            Assert.That(actual.Manifest.ModuleProviderClassName, Is.EqualTo(expected.Manifest.ModuleProviderClassName));
            Assert.That(actual.Manifest.QueryProviderClassName, Is.EqualTo(expected.Manifest.QueryProviderClassName));
            Assert.That(actual.Manifest.IsTargetHA, Is.EqualTo(expected.Manifest.IsTargetHA));

            Assert.That(actual.CompiledAssemblies, Has.Count.EqualTo(expected.CompiledAssemblies.Count));
            for (var i = 0; i < expected.CompiledAssemblies.Count; i++) {
                var expectedAssembly = expected.CompiledAssemblies[i];
                var actualAssembly = actual.CompiledAssemblies[i];
                Assert.That(actualAssembly.Name, Is.EqualTo(expectedAssembly.Name));
                Assert.That(actualAssembly.TypeNames, Is.EquivalentTo(expectedAssembly.TypeNames));
                Assert.That(actualAssembly.Image, Is.EqualTo(expectedAssembly.Image));
            }
        }

        private static void WithRuntime(Configuration configuration, Action<EPRuntime> action)
        {
            var runtime = EPRuntimeProvider.GetRuntime($"TestEPCompiledIOUtil-{Guid.NewGuid():N}", configuration);
            try {
                action.Invoke(runtime);
            }
            finally {
                runtime.Destroy();
            }
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void TestModuleRoundTripDeploysAndRuns(bool singleAssembly)
        {
            var configuration = MakeConfiguration(singleAssembly);
            var compiler = EPCompilerProvider.Compiler;
            var compiled = compiler.Compile(compiler.ParseModule(MODULE), new CompilerArguments(configuration));
            Assert.That(compiled.CompiledAssemblies, Has.Count.GreaterThan(singleAssembly ? 0 : 1));

            var read = WriteAndRead(compiled);
            AssertSameContent(compiled, read);

            // a runtime that never saw the original compile
            WithRuntime(
                MakeConfiguration(singleAssembly),
                runtime => {
                    var deployment = runtime.DeploymentService.Deploy(read);
                    runtime.EventService.SendEventJson("{\"p0\": \"E1\", \"p1\": 21}", "IOUtilEvent");

                    var s0 = deployment.Statements.Single(_ => _.Name == "s0");
                    var row = s0.First();
                    Assert.That(row.Get("p0"), Is.EqualTo("E1"));
                    Assert.That(row.Get("c"), Is.EqualTo(42));

                    runtime.DeploymentService.Undeploy(deployment.DeploymentId);
                });
        }

        [Test]
        public void TestFireAndForgetQueryRoundTripExecutes()
        {
            var configuration = MakeConfiguration();
            WithRuntime(
                configuration,
                runtime => {
                    var compiler = EPCompilerProvider.Compiler;
                    runtime.DeploymentService.Deploy(
                        compiler.Compile(compiler.ParseModule(WINDOW_MODULE), new CompilerArguments(configuration)));
                    runtime.EventService.SendEventBean(new SupportBean("E1", 1), "SupportBean");
                    runtime.EventService.SendEventBean(new SupportBean("E2", 2), "SupportBean");

                    var arguments = new CompilerArguments(configuration);
                    arguments.Path.Add(runtime.RuntimePath);
                    var compiled = compiler.CompileQuery("select count(*) as c from IOUtilWindow", arguments);

                    var read = WriteAndRead(compiled);
                    AssertSameContent(compiled, read);

                    var result = runtime.FireAndForgetService.ExecuteQuery(read);
                    Assert.That(result.Array.Single().Get("c"), Is.EqualTo(2L));
                });
        }

        // written by EPCompiledIOUtil.Write in file format version 1, from the module:
        //   @public @buseventtype create json schema VersionOneEvent(p0 string, p1 int);
        //   @name('s0') select p0, p1 * 2 as c from VersionOneEvent#lastevent;
        [Test]
        [Ignore("Not implemented yet")]
        public void VersionOneFileStillDeploys()
        {
            var file = new FileInfo(
                Path.Combine(AppContext.BaseDirectory, "compiler", "resources", "module-format-v1.epc"));

            var read = EPCompiledIOUtil.Read(file);
            Assert.That((object) ((dynamic) read.Manifest).Dependencies, Is.Null);

            WithRuntime(
                MakeConfiguration(),
                runtime => {
                    var deployment = runtime.DeploymentService.Deploy(read);
                    runtime.EventService.SendEventJson("{\"p0\": \"E1\", \"p1\": 21}", "VersionOneEvent");

                    var row = deployment.Statements.Single(_ => _.Name == "s0").First();
                    Assert.That(row.Get("p0"), Is.EqualTo("E1"));
                    Assert.That(row.Get("c"), Is.EqualTo(42));
                });
        }

        [Test]
        public void TestReadRefusesOtherContent()
        {
            var file = NewFile();
            File.WriteAllBytes(file.FullName, new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00 });
            Assert.Throws<IOException>(() => EPCompiledIOUtil.Read(file));

            File.WriteAllBytes(file.FullName, Array.Empty<byte>());
            Assert.Throws<IOException>(() => EPCompiledIOUtil.Read(file));
        }

        [Test]
        public void TestReadRefusesTruncatedFile()
        {
            var configuration = MakeConfiguration();
            var compiler = EPCompilerProvider.Compiler;
            var compiled = compiler.Compile(compiler.ParseModule(WINDOW_MODULE), new CompilerArguments(configuration));

            var file = NewFile();
            EPCompiledIOUtil.Write(compiled, file);
            var bytes = File.ReadAllBytes(file.FullName);
            File.WriteAllBytes(file.FullName, bytes.Take(bytes.Length - 10).ToArray());

            Assert.Throws<IOException>(() => EPCompiledIOUtil.Read(file));
        }
    }
}
