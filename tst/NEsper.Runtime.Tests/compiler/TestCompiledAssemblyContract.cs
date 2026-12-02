using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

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
    /// The public contract of <see cref="CompiledAssembly"/>, <see cref="EPCompiled"/> and <see cref="EPCompiledIOUtil"/>:
    /// compiled output is a value holding assembly images, and reading it back refuses anything that is not a
    /// complete compiled module or query.
    /// </summary>
    [TestFixture]
    public class TestCompiledAssemblyContract : AbstractRuntimeTest
    {
        private const string MODULE =
            "create inlined_class \"\"\"\n" +
            " namespace ContractNs {\n" +
            "   public class ContractHelper {\n" +
            "     public static int Twice(int value) { return value * 2; }\n" +
            "   }\n" +
            " }\n" +
            "\"\"\";\n" +
            "@public @buseventtype create json schema ContractEvent(p0 string, p1 int);\n" +
            "@name('s0') select p0, ContractNs.ContractHelper.Twice(p1) as c from ContractEvent#lastevent;\n";

        private const string MAP_ONLY_MODULE = "@public create map schema ContractMapOnly(p0 string, p1 int);\n";

        private Configuration MakeConfiguration()
        {
            var configuration = new Configuration(Container);
            configuration.Common.AddEventType(typeof(SupportBean));
            return configuration;
        }

        private EPCompiled Compile(string epl)
        {
            var compiler = EPCompilerProvider.Compiler;
            return compiler.Compile(compiler.ParseModule(epl), new CompilerArguments(MakeConfiguration()));
        }

        private static byte[] Write(EPCompiled compiled)
        {
            using var stream = new MemoryStream();
            EPCompiledIOUtil.Write(compiled, stream);
            return stream.ToArray();
        }

        private static EPCompiled Read(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            return EPCompiledIOUtil.Read(stream);
        }

        // --- CompiledAssembly (plan 2.1 - 2.4)

        [Test]
        public void TestCompiledAssembliesAreValuesThatLoadNothing()
        {
            var compiled = Compile(MODULE);

            var loaded = new List<string>();
            void OnLoad(object sender, AssemblyLoadEventArgs args)
            {
                var name = args.LoadedAssembly.GetName().Name;
                if (CompiledAssembly.IsCompiledAssemblyName(name)) {
                    lock (loaded) {
                        loaded.Add(name);
                    }
                }
            }

            var ownNames = new HashSet<string>();
            AppDomain.CurrentDomain.AssemblyLoad += OnLoad;
            try {
                Assert.That(compiled.CompiledAssemblies, Is.Not.Empty);
                foreach (var assembly in compiled.CompiledAssemblies) {
                    ownNames.Add(assembly.Name);
                    Assert.That(CompiledAssembly.IsCompiledAssemblyName(assembly.Name), Is.True, assembly.Name);
                    Assert.That(assembly.Image, Is.Not.Empty);
                    Assert.That(assembly.TypeNames, Is.Not.Null);
                }

                var allTypeNames = compiled.CompiledAssemblies.SelectMany(_ => _.TypeNames).ToList();
                Assert.That(allTypeNames, Does.Contain("ContractNs.ContractHelper"));
                Assert.That(compiled.CompiledAssemblies.Any(_ => _.Contains("ContractNs.ContractHelper")), Is.True);
            }
            finally {
                AppDomain.CurrentDomain.AssemblyLoad -= OnLoad;
            }

            lock (loaded) {
                Assert.That(loaded.Where(ownNames.Contains), Is.Empty, "reading compiled output loaded its assemblies");
            }
        }

        [Test]
        public void TestNewNameIsUniqueAndRecognized()
        {
            var first = CompiledAssembly.NewName();
            var second = CompiledAssembly.NewName();
            Assert.That(first, Is.Not.EqualTo(second));
            Assert.That(CompiledAssembly.IsCompiledAssemblyName(first), Is.True);
            Assert.That(CompiledAssembly.IsCompiledAssemblyName(second), Is.True);
        }

        [Test]
        [TestCase("NEsper_")]
        [TestCase("NEsper_0123456789abcdef0123456789abcde")] // 31 hex digits
        [TestCase("NEsper_0123456789abcdef0123456789abcdef0")] // 33 hex digits
        [TestCase("NEsper_ghijklmnopqrstuvwxyzghijklmnopqrstuv")] // 32 non-hex characters
        [TestCase("nesper_0123456789abcdef0123456789abcdef")] // wrong case prefix
        [TestCase("NEsper.Common")]
        [TestCase("")]
        [TestCase(null)]
        public void TestIsCompiledAssemblyNameRejects(string name)
        {
            Assert.That(CompiledAssembly.IsCompiledAssemblyName(name), Is.False);
        }

        [Test]
        public void TestCompiledAssemblyPublicSurface()
        {
            var type = typeof(CompiledAssembly);
            var members = type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
            foreach (var member in members) {
                var memberType = member switch {
                    PropertyInfo p => p.PropertyType,
                    FieldInfo f => f.FieldType,
                    MethodInfo m => m.ReturnType,
                    _ => null
                };
                if (memberType != null) {
                    Assert.That(
                        memberType.Namespace ?? "",
                        Does.Not.StartWith("Microsoft.CodeAnalysis"),
                        $"{member.Name} exposes a Roslyn type");
                }
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
                Assert.That(property.GetSetMethod(false), Is.Null, $"{property.Name} is publicly settable");
            }

            Assert.That(
                type.GetFields(BindingFlags.Public | BindingFlags.Instance).Where(_ => !_.IsInitOnly),
                Is.Empty,
                "mutable public fields");
            Assert.That(type.GetProperty("MetadataReference"), Is.Null);
        }

        [Test]
        public void TestCompiledAssemblyRejectsNulls()
        {
            Assert.Throws<ArgumentNullException>(() => new CompiledAssembly(null, new byte[1], new string[0]));
            Assert.Throws<ArgumentNullException>(() => new CompiledAssembly("NEsper_x", null, new string[0]));
            Assert.Throws<ArgumentNullException>(() => new CompiledAssembly("NEsper_x", new byte[1], null));
        }

        // --- EPCompiled surface (plan 7.1, 7.2)

        [Test]
        public void TestEPCompiledSurfaceHasNoRepositoryMembers()
        {
            var type = typeof(EPCompiled);
            foreach (var name in new[] { "ArtifactRepository", "Artifacts", "Assemblies" }) {
                Assert.That(
                    type.GetMember(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
                    Is.Empty,
                    $"EPCompiled.{name} still exists");
            }

            var constructors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Assert.That(constructors, Has.Length.EqualTo(1));
            var parameters = constructors[0].GetParameters().Select(_ => _.ParameterType).ToArray();
            Assert.That(
                parameters,
                Is.EqualTo(new[] { typeof(IEnumerable<CompiledAssembly>), typeof(EPCompiledManifest) }));
        }

        [Test]
        public void TestRemovedRepositoryTypesAreGone()
        {
            var removed = new[] {
                "IArtifact", "ICompileArtifact", "IRuntimeArtifact", "IArtifactRepository",
                "IArtifactRepositoryManager", "DefaultArtifact", "BaseArtifactRepository",
                "ArtifactRepositoryAssemblyLoadContext", "DefaultArtifactRepositoryManager",
                "ArtifactTypeResolverProvider", "DefaultRepository", "EPCompilationUnit",
                "ArtifactRepositoryAppDomain", "ArtifactClassForNameProvider"
            };
            var assemblies = new[] {
                typeof(EPCompiled).Assembly, // NEsper.Common
                typeof(EPCompilerProvider).Assembly, // NEsper.Compiler
                typeof(EPRuntimeProvider).Assembly // NEsper.Runtime
            };
            var found = assemblies
                .SelectMany(_ => _.GetTypes())
                .Where(_ => removed.Contains(_.Name))
                .Select(_ => _.FullName)
                .ToList();
            Assert.That(found, Is.Empty);
        }

        // --- EPCompiledIOUtil (plan 7.6 - 7.8)

        [Test]
        public void TestReadRefusesWrongMagic()
        {
            var bytes = Write(Compile(MAP_ONLY_MODULE));
            using (var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8)) {
                var magic = reader.ReadString();
                var corrupted = (byte[]) bytes.Clone();
                // the magic string follows a 1-byte length prefix; flip its first character
                corrupted[1] = (byte) (corrupted[1] ^ 0x20);
                Assert.That(magic, Is.Not.Empty);
                Assert.Throws<IOException>(() => Read(corrupted));
            }
        }

        [Test]
        public void TestReadRefusesUnsupportedVersion()
        {
            var bytes = Write(Compile(MAP_ONLY_MODULE));
            int versionOffset;
            int version;
            using (var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8)) {
                reader.ReadString();
                versionOffset = (int) reader.BaseStream.Position;
                version = reader.ReadInt32();
            }

            var corrupted = (byte[]) bytes.Clone();
            BitConverter.GetBytes(version + 1000).CopyTo(corrupted, versionOffset);
            var ex = Assert.Throws<IOException>(() => Read(corrupted));
            Assert.That(ex.Message, Does.Contain((version + 1000).ToString()));
        }

        [Test]
        public void TestReadRefusesEmptyStream()
        {
            Assert.Throws<IOException>(() => Read(Array.Empty<byte>()));
        }

        [Test]
        public void TestReadRefusesEveryTruncation()
        {
            var bytes = Write(Compile(MODULE));

            // every length through the header and manifest, then sampled lengths through the images
            var lengths = Enumerable.Range(0, Math.Min(bytes.Length, 512))
                .Concat(Enumerable.Range(0, bytes.Length / 97).Select(_ => _ * 97))
                .Concat(new[] { bytes.Length - 1 })
                .Where(_ => _ >= 0 && _ < bytes.Length)
                .Distinct()
                .ToList();

            var wrong = new List<string>();
            foreach (var length in lengths) {
                try {
                    Read(bytes.Take(length).ToArray());
                    wrong.Add($"{length}: no exception");
                }
                catch (IOException) {
                    // expected
                }
                catch (Exception ex) {
                    wrong.Add($"{length}: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Assert.That(wrong, Is.Empty, $"truncated reads (of {bytes.Length} bytes) not refused with IOException");
        }

        [Test]
        public void TestReadFileRoundTripAndMissingFile()
        {
            var directory = Path.Combine(Path.GetTempPath(), "TestCompiledAssemblyContract-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try {
                var compiled = Compile(MODULE);
                var file = new FileInfo(Path.Combine(directory, "module.epcompiled"));
                EPCompiledIOUtil.Write(compiled, file);
                var read = EPCompiledIOUtil.Read(file);
                Assert.That(read.CompiledAssemblies.Select(_ => _.Name), Is.EqualTo(compiled.CompiledAssemblies.Select(_ => _.Name)));

                var missing = new FileInfo(Path.Combine(directory, "missing.epcompiled"));
                Assert.Throws(Is.InstanceOf<IOException>(), () => EPCompiledIOUtil.Read(missing));
            }
            finally {
                Directory.Delete(directory, true);
            }
        }

        [Test]
        public void TestMapOnlyModuleRoundTrip()
        {
            var compiled = Compile(MAP_ONLY_MODULE);
            var read = Read(Write(compiled));

            Assert.That(read.Manifest.ModuleProviderClassName, Is.EqualTo(compiled.Manifest.ModuleProviderClassName));
            Assert.That(read.Manifest.QueryProviderClassName, Is.EqualTo(compiled.Manifest.QueryProviderClassName));
            Assert.That(read.Manifest.CompilerVersion, Is.EqualTo(compiled.Manifest.CompilerVersion));
            Assert.That(read.CompiledAssemblies, Has.Count.EqualTo(compiled.CompiledAssemblies.Count));

            var runtime = EPRuntimeProvider.GetRuntime($"TestCompiledAssemblyContract-{Guid.NewGuid():N}", MakeConfiguration());
            try {
                var deployment = runtime.DeploymentService.Deploy(read);
                Assert.That(
                    runtime.EventTypeService.GetEventType(deployment.DeploymentId, "ContractMapOnly"),
                    Is.Not.Null);
            }
            finally {
                runtime.Destroy();
            }
        }

        // --- the default container (plan 7.3)

        [Test]
        public void TestDefaultRuntimeRunsInlinedClassModule()
        {
            var runtime = EPRuntimeProvider.GetRuntime($"TestCompiledAssemblyContract-{Guid.NewGuid():N}", MakeConfiguration());
            try {
                var deployment = runtime.DeploymentService.Deploy(Compile(MODULE));
                runtime.EventService.SendEventJson("{\"p0\": \"E1\", \"p1\": 5}", "ContractEvent");
                var row = deployment.Statements.Single(_ => _.Name == "s0").First();
                Assert.That(row.Get("c"), Is.EqualTo(10));
            }
            finally {
                runtime.Destroy();
            }
        }
    }
}
