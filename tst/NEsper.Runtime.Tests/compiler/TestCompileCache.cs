using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.client.option;
using com.espertech.esper.runtime.compiler.support;

using NUnit.Framework;

using static com.espertech.esper.runtime.compiler.support.SupportCompileCache;

using Probe = NEsper.Support.CompileCacheProbe.Program;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// The opt-in compile cache.  Whether a compile was served shows in the generated assembly names: they are unique
    /// to each real compile.
    /// </summary>
    [TestFixture]
    public class TestCompileCache : AbstractRuntimeTest
    {
        public enum InputChange
        {
            EplText,
            ConfigurationValue,
            PathParent
        }

        public enum DependencyChange
        {
            PropertyRemoved,
            PropertyTypeChanged,
            MethodBodyChanged,
            OtherBuild,
            ConstantChanged,
            LowerVersion,
            AssemblyMissing,
            PathParentRecompiled
        }

        private const string MODULE =
            "@public @buseventtype create schema Ev(Val int);\n" +
            "@name('s0') select Val * 2 as c from Ev#lastevent;\n";

        private SupportScratchDirectory _cache;

        [SetUp]
        public void SetUpCacheDirectory()
        {
            _cache = new SupportScratchDirectory();
        }

        [TearDown]
        public void TearDownCacheDirectory()
        {
            _cache.Dispose();
        }

        private Configuration Uncached()
        {
            return new Configuration(Container);
        }

        private Configuration Cached(string directory = null)
        {
            var configuration = new Configuration(Container);
            EnableCache(configuration, directory ?? _cache.Path);
            return configuration;
        }

        /// <summary>Deploys, sends the values and returns what statement s0 delivered.</summary>
        private List<string> Run(
            EPCompiled compiled,
            params EPCompiled[] parents)
        {
            List<string> output = null;
            WithRuntime(
                Uncached(),
                runtime => {
                    foreach (var parent in parents) {
                        runtime.DeploymentService.Deploy(parent);
                    }

                    output = Listen(runtime.DeploymentService.Deploy(compiled));
                    foreach (var value in new[] { 5, 10 }) {
                        runtime.EventService.SendEventMap(
                            new Dictionary<string, object> { { "Val", value } }, "Ev");
                    }
                });
            return output;
        }

        [Test]
        public void CacheOffByDefaultWritesNothing()
        {
            var settings = CacheSettings(new Configuration(Container));
            Assert.That((bool) settings.Enabled, Is.False);
            Assert.That((string) settings.Directory, Is.Null);

            var configuration = Uncached();
            CacheSettings(configuration).Directory = _cache.Path;

            var first = Compile(MODULE, configuration);
            var second = Compile(MODULE, configuration);

            Assert.That(Directory.EnumerateFileSystemEntries(_cache.Path), Is.Empty);
            Assert.That(AssemblyNames(second), Is.Not.EquivalentTo(AssemblyNames(first)));
            Assert.That(Run(second), Is.EqualTo(new[] { "10", "20" }));
        }

        [Test]
        public void EnablingCacheWithoutDirectoryIsRefused()
        {
            var configuration = Uncached();
            CacheSettings(configuration).Enabled = true;

            var exception = Assert.Throws<EPCompileException>(() => Compile(MODULE, configuration));

            Assert.That(exception.Message, Does.Contain("directory").IgnoreCase);
            // an implicit default directory would most likely be the working directory
            Assert.That(
                Directory.GetFileSystemEntries(Environment.CurrentDirectory, "identities"),
                Is.Empty);
        }

        [Test]
        public void SameInputIsServedFromCache()
        {
            var first = Compile(MODULE, Cached());
            Assert.That(_cache.Files, Is.Not.Empty);

            var second = Compile(MODULE, Cached());
            Assert.That(AssemblyNames(second), Is.EqualTo(AssemblyNames(first)));
            Assert.That(Run(second), Is.EqualTo(new[] { "10", "20" }));
            Assert.That(Run(first), Is.EqualTo(new[] { "10", "20" }));

            using (var copy = new SupportScratchDirectory()) {
                _cache.CopyTo(copy);
                Assert.That(
                    AssemblyNames(Compile(MODULE, Cached(copy.Path))),
                    Is.EqualTo(AssemblyNames(first)));
            }

            _cache.Clear();
            Assert.That(AssemblyNames(Compile(MODULE, Cached())), Is.Not.EquivalentTo(AssemblyNames(first)));
        }

        [Test]
        public void SameInputAfterUndeployIsServedFromCache()
        {
            var first = Compile(MODULE, Cached());
            WithRuntime(
                Uncached(),
                runtime => {
                    var deployment = runtime.DeploymentService.Deploy(first);
                    runtime.DeploymentService.Undeploy(deployment.DeploymentId);
                });

            var second = Compile(MODULE, Cached());

            Assert.That(AssemblyNames(second), Is.EqualTo(AssemblyNames(first)));
            Assert.That(Run(second), Is.EqualTo(new[] { "10", "20" }));
        }

        [Test]
        [TestCase(InputChange.EplText)]
        [TestCase(InputChange.ConfigurationValue)]
        [TestCase(InputChange.PathParent)]
        public void ChangedInputCompilesAfresh(InputChange change)
        {
            const string parentModule =
                "@public @buseventtype create schema Ev(Val int);\n" +
                "@public create window InputWindow#keepall as Ev;\n" +
                "insert into InputWindow select * from Ev;\n";
            const string childModule = "@name('s0') select Val * 2 as c from InputWindow;\n";

            var epl = "@public @buseventtype create schema Ev(Val int);\n" +
                      "@name('s0') select Val / 4 as c from Ev#lastevent;\n";
            var parents = new EPCompiled[0];
            var changedParents = new EPCompiled[0];
            var changedConfiguration = Cached();
            var changedEpl = epl;
            string[] expected;
            switch (change) {
                case InputChange.EplText:
                    changedEpl = epl.Replace("Val / 4", "Val * 4");
                    expected = new[] { "20", "40" };
                    break;
                case InputChange.ConfigurationValue:
                    changedConfiguration.Compiler.Expression.IsIntegerDivision = true;
                    expected = new[] { "1", "2" };
                    break;
                default:
                    parents = new[] { Compile(parentModule, Uncached()) };
                    changedParents = new[] { Compile(parentModule, Uncached()) };
                    epl = changedEpl = childModule;
                    expected = new[] { "10", "20" };
                    break;
            }

            var first = Compile(epl, Cached(), parents);
            Assert.That(
                AssemblyNames(Compile(epl, Cached(), parents)),
                Is.EqualTo(AssemblyNames(first)),
                "the unchanged input is not served, so the change proves nothing");

            var changed = Compile(changedEpl, changedConfiguration, changedParents);

            Assert.That(AssemblyNames(changed), Is.Not.EquivalentTo(AssemblyNames(first)));
            Assert.That(Run(changed, changedParents), Is.EqualTo(expected));
        }

        [Test]
        public void DelegateOptionIsNeverServedFromCache()
        {
            EPCompiled CompileNamed()
            {
                var arguments = new CompilerArguments(Cached());
                arguments.Options.StatementName = context => "s0";
                return EPCompilerProvider.Compiler.Compile(
                    "@public @buseventtype create schema Ev(Val int);\nselect Val as c from Ev;\n",
                    arguments);
            }

            var first = CompileNamed();
            var second = CompileNamed();

            Assert.That(AssemblyNames(second), Is.Not.EquivalentTo(AssemblyNames(first)));
        }

        [Test]
        public void PathCacheOptionIsStillServedFromCache()
        {
            var parent = Compile(
                "@public @buseventtype create schema Ev(Val int);\n" +
                "@public create window CachedPathWindow#keepall as Ev;\n" +
                "insert into CachedPathWindow select * from Ev;\n",
                Uncached());
            var pathCache = CompilerPathCache.GetInstance();

            EPCompiled CompileChild()
            {
                var arguments = new CompilerArguments(Cached());
                arguments.Options.PathCache = pathCache;
                arguments.Path.Add(parent);
                return EPCompilerProvider.Compiler.Compile(
                    "@name('s0') select Val * 2 as c from CachedPathWindow;\n", arguments);
            }

            var first = CompileChild();
            var second = CompileChild();

            Assert.That(AssemblyNames(second), Is.EqualTo(AssemblyNames(first)));
            Assert.That(Run(second, parent), Is.EqualTo(new[] { "10", "20" }));
        }

        private static Probe.Request Request(
            string cacheDirectory,
            string epl,
            params SupportLibrary[] libraries)
        {
            return new Probe.Request {
                CacheDirectory = cacheDirectory,
                Epl = epl,
                Libraries = libraries.Select(_ => _.Path).ToList(),
                EventTypeName = "Ev",
                Values = new List<int> { 5, 10 },
                Deploy = true
            };
        }

        private static Probe.Request LibraryRequest(
            string cacheDirectory,
            string name,
            string select,
            SupportLibrary library)
        {
            var request = Request(
                cacheDirectory,
                $"@public @buseventtype create schema Ev as {name}.Ev;\n" +
                $"@name('s0') select {select} as c from Ev#lastevent;\n",
                library);
            request.EventClass = name + ".Ev";
            return request;
        }

        [Test]
        [TestCase(DependencyChange.PropertyRemoved)]
        [TestCase(DependencyChange.PropertyTypeChanged)]
        [TestCase(DependencyChange.MethodBodyChanged)]
        [TestCase(DependencyChange.OtherBuild)]
        [TestCase(DependencyChange.ConstantChanged)]
        [TestCase(DependencyChange.LowerVersion)]
        [TestCase(DependencyChange.AssemblyMissing)]
        [TestCase(DependencyChange.PathParentRecompiled)]
        public void ChangedDependencyCompilesAfresh(DependencyChange change)
        {
            var name = SupportLibrary.NewName("Events");

            SupportLibrary Emit(
                string source,
                string version = "1.0.0.0")
            {
                return SupportLibrary.Emit(name, source, version);
            }

            Probe.Request before;
            Probe.Request after;
            if (change == DependencyChange.PathParentRecompiled) {
                // every probe run compiles its parent anew, so the path module differs in each run
                before = Request(_cache.Path, "@name('s0') select Val * 2 as c from ProbeWindow;\n");
                before.ParentEpl =
                    "@public @buseventtype create schema Ev(Val int);\n" +
                    "@public create window ProbeWindow#keepall as Ev;\n" +
                    "insert into ProbeWindow select * from Ev;\n";
                after = before;
            }
            else if (change == DependencyChange.ConstantChanged) {
                Probe.Request ForConstant(int value)
                {
                    return Request(
                        _cache.Path,
                        "@public @buseventtype create schema Ev(Val int);\n" +
                        $"@name('s0') select Val + {name}.Limits.Max as c from Ev#lastevent;\n",
                        Emit(SupportDependencyLibraries.Constant(name, value)));
                }

                before = ForConstant(10);
                after = ForConstant(100);
            }
            else {
                var original = Emit(SupportDependencyLibraries.Event(name));
                var changed = change switch {
                    DependencyChange.PropertyRemoved => Emit(SupportDependencyLibraries.Event(name, other: false)),
                    DependencyChange.PropertyTypeChanged => Emit(SupportDependencyLibraries.Event(name, "long")),
                    DependencyChange.MethodBodyChanged => Emit(
                        SupportDependencyLibraries.Event(name, twice: "Val * 3")),
                    DependencyChange.OtherBuild => Emit(
                        SupportDependencyLibraries.Event(name) +
                        $" namespace {name} {{ public class Added {{ }} }}"),
                    DependencyChange.LowerVersion => Emit(SupportDependencyLibraries.Event(name), "0.9.0.0"),
                    _ => null
                };
                before = LibraryRequest(_cache.Path, name, "Twice", original);
                after = LibraryRequest(_cache.Path, name, "Twice", changed ?? original);
                if (changed == null) {
                    after.Libraries.Clear();
                }
            }

            var first = RunProbe(before);
            Assert.That(first.CompileError, Is.Null);
            if (change != DependencyChange.PathParentRecompiled) {
                Assert.That(
                    RunProbe(before).Compilations[0].AssemblyNames,
                    Is.EqualTo(first.Compilations[0].AssemblyNames),
                    "the unchanged dependency is not served, so the change proves nothing");
            }

            var second = RunProbe(after);
            after.CacheDirectory = null;
            var fresh = RunProbe(after);

            Assert.That(second.CompileError, Is.EqualTo(fresh.CompileError));
            if (change == DependencyChange.AssemblyMissing) {
                Assert.That(second.CompileError, Is.Not.Null);
                return;
            }

            Assert.That(second.CompileError, Is.Null);
            Assert.That(
                second.Compilations[0].AssemblyNames,
                Is.Not.EquivalentTo(first.Compilations[0].AssemblyNames));
            Assert.That(second.Compilations[0].Output, Is.EqualTo(fresh.Compilations[0].Output).And.Not.Empty);
        }

        private (Probe.Request one, Probe.Request two) TwoBuilds()
        {
            var name = SupportLibrary.NewName("Events");
            var one = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name));
            var two = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name, twice: "Val * 3"));
            return (
                LibraryRequest(_cache.Path, name, "Twice", one),
                LibraryRequest(_cache.Path, name, "Twice", two));
        }

        private static List<string> ServedNames(
            Probe.Request request,
            params string[] expectedOutput)
        {
            var response = RunProbe(request);
            Assert.That(response.CompileError, Is.Null);
            Assert.That(response.Compilations[0].Output, Is.EqualTo(expectedOutput));
            return response.Compilations[0].AssemblyNames;
        }

        [Test]
        public void TwoBuildsOfOneLibraryKeepTwoEntries()
        {
            var (one, two) = TwoBuilds();

            var namesOne = ServedNames(one, "10", "20");
            var namesTwo = ServedNames(two, "15", "30");
            Assert.That(namesTwo, Is.Not.EquivalentTo(namesOne));
            Assert.That(_cache.Files.Count(_ => _.EndsWith(".epc", StringComparison.Ordinal)), Is.EqualTo(2));

            Assert.That(ServedNames(one, "10", "20"), Is.EqualTo(namesOne));
            Assert.That(ServedNames(two, "15", "30"), Is.EqualTo(namesTwo));
        }

        [Test]
        public void EarlierBuildIsServedAgainAfterSwitchingBack()
        {
            var (one, two) = TwoBuilds();

            var namesOne = ServedNames(one, "10", "20");
            var namesTwo = ServedNames(two, "15", "30");

            Assert.That(ServedNames(one, "10", "20"), Is.EqualTo(namesOne));
            Assert.That(ServedNames(two, "15", "30"), Is.EqualTo(namesTwo));
        }

        private IList<string> DamageWarnings()
        {
            return SendPathLogSetup.Warnings
                .Where(_ => _.Contains(_cache.Path) && _.Contains(".epc"))
                .ToList();
        }

        [Test]
        public void ConcurrentCompilesNeverReadPartialEntry()
        {
            const int threadCount = 12;
            const int rounds = 5;
            const int compilesPerThread = 3;
            const string other =
                "@public @buseventtype create schema Ev(Val int);\n" +
                "@name('s0') select Val * 3 as c from Ev#lastevent;\n";

            for (var round = 0; round < rounds; round++) {
                _cache.Clear();
                var configurations = Enumerable.Range(0, threadCount).Select(_ => Cached()).ToArray();
                var compiled = new EPCompiled[threadCount, compilesPerThread];
                var failures = new Exception[threadCount];
                using (var start = new Barrier(threadCount)) {
                    var threads = Enumerable.Range(0, threadCount)
                        .Select(
                            i => new Thread(
                                () => {
                                    try {
                                        start.SignalAndWait();
                                        // several compiles each, so that reads overlap other threads' writes
                                        for (var j = 0; j < compilesPerThread; j++) {
                                            compiled[i, j] = Compile(i == 0 ? other : MODULE, configurations[i]);
                                        }
                                    }
                                    catch (Exception e) {
                                        failures[i] = e;
                                    }
                                }))
                        .ToList();
                    threads.ForEach(_ => _.Start());
                    threads.ForEach(_ => _.Join());
                }

                Assert.That(failures.Where(_ => _ != null).Select(_ => _.ToString()), Is.Empty);
                for (var i = 0; i < threadCount; i++) {
                    var expected = i == 0 ? new[] { "15", "30" } : new[] { "10", "20" };
                    for (var j = 0; j < compilesPerThread; j++) {
                        Assert.That(Run(SaveAndRead(compiled[i, j])), Is.EqualTo(expected));
                    }
                }

                Assert.That(DamageWarnings(), Is.Empty);
            }
        }

        [Test]
        public void DamagedEntryIsCompiledAfresh()
        {
            var first = Compile(MODULE, Cached());
            Assert.That(_cache.Files, Is.Not.Empty);
            foreach (var file in _cache.Files) {
                var bytes = File.ReadAllBytes(file);
                File.WriteAllBytes(file, bytes.Take(bytes.Length / 2).ToArray());
            }

            var second = Compile(MODULE, Cached());

            Assert.That(AssemblyNames(second), Is.Not.EquivalentTo(AssemblyNames(first)));
            Assert.That(Run(second), Is.EqualTo(new[] { "10", "20" }));
            Assert.That(DamageWarnings(), Is.Not.Empty, "no warning names the damaged file");
        }

        [Test]
        public void SameInputIsServedFromCacheInLaterProcess()
        {
            var request = Request(_cache.Path, MODULE);

            var first = RunProbe(request);
            var second = RunProbe(request);

            Assert.That(second.Compilations[0].AssemblyNames, Is.EqualTo(first.Compilations[0].AssemblyNames));
            Assert.That(first.Compilations[0].Output, Is.EqualTo(new[] { "10", "20" }));
            Assert.That(second.Compilations[0].Output, Is.EqualTo(first.Compilations[0].Output));
        }

        private Configuration FromXml(string cacheElement)
        {
            var document = new System.Xml.XmlDocument();
            document.LoadXml(
                "<esper-configuration xmlns=\"http://www.espertech.com/schema/esper\"><compiler>" +
                cacheElement +
                "</compiler></esper-configuration>");
            return new Configuration(Container).Configure(document);
        }

        [Test]
        public void CacheConfiguredInXmlIsServed()
        {
            var xml = "<cache enabled=\"true\" directory=\"" + System.Security.SecurityElement.Escape(_cache.Path) + "\"/>";

            var first = Compile(MODULE, FromXml(xml));
            var second = Compile(MODULE, FromXml(xml));

            Assert.That(AssemblyNames(second), Is.EqualTo(AssemblyNames(first)));
            Assert.That(Run(second), Is.EqualTo(new[] { "10", "20" }));

            var entries = _cache.Files.ToList();
            var exception = Assert.Throws<EPCompileException>(
                () => Compile(MODULE, FromXml("<cache enabled=\"true\"/>")));
            Assert.That(exception.Message, Does.Contain("directory").IgnoreCase);

            var inCode = Uncached();
            CacheSettings(inCode).Enabled = true;
            var codeException = Assert.Throws<EPCompileException>(() => Compile(MODULE, inCode));
            Assert.That(exception.Message, Is.EqualTo(codeException.Message));
            Assert.That(_cache.Files.ToList(), Is.EquivalentTo(entries));
        }

        [Test]
        public void ConcurrentProcessesNeverReadPartialEntry()
        {
            var request = Request(_cache.Path, MODULE);
            request.Repeat = 5;

            var processes = new List<SupportProbeProcess>();
            try {
                for (var i = 0; i < 4; i++) {
                    processes.Add(new SupportProbeProcess(request));
                }

                foreach (var response in processes.Select(_ => _.Complete())) {
                    Assert.That(response.CompileError, Is.Null);
                    Assert.That(response.Compilations, Has.Count.EqualTo(request.Repeat));
                    foreach (var compilation in response.Compilations) {
                        Assert.That(compilation.Output, Is.EqualTo(new[] { "10", "20" }));
                    }

                    Assert.That(
                        response.Warnings.Where(_ => _.Contains(_cache.Path) && _.Contains(".epc")),
                        Is.Empty);
                }
            }
            finally {
                processes.ForEach(_ => _.Dispose());
            }
        }
    }
}
