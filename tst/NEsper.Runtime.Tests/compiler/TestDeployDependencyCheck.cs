using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.client.util;
using com.espertech.esper.runtime.client;
using com.espertech.esper.runtime.compiler.support;

using NUnit.Framework;

using static com.espertech.esper.runtime.compiler.support.SupportCompileCache;

using Probe = NEsper.Support.CompileCacheProbe.Program;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// Deploy refuses a module whose dependencies no longer bind to the code it was compiled against.  Where the
    /// deploying process must bind another build, the module is compiled and saved by a process of its own.
    /// </summary>
    [TestFixture]
    public class TestDeployDependencyCheck : AbstractRuntimeTest
    {
        public enum EventChange
        {
            None,
            PropertyRemoved,
            PropertyTypeChanged,
            MethodBodyChanged
        }

        private const string EVENT_SCHEMA = "@public @buseventtype create schema Ev as {0}.Ev;\n";

        private SupportScratchDirectory _scratch;

        [SetUp]
        public void SetUpScratch()
        {
            _scratch = new SupportScratchDirectory();
        }

        [TearDown]
        public void TearDownScratch()
        {
            _scratch.Dispose();
        }

        private Configuration NewConfiguration()
        {
            return new Configuration(Container);
        }

        /// <summary>Compiles and saves the module in a process that binds the given builds.</summary>
        private EPCompiled CompileElsewhere(
            string epl,
            IDictionary<string, string> functions,
            params SupportLibrary[] libraries)
        {
            var file = Path.Combine(_scratch.Path, Guid.NewGuid().ToString("N") + ".epc");
            var request = new Probe.Request {
                Epl = epl,
                Libraries = libraries.Select(_ => _.Path).ToList(),
                SaveTo = file
            };
            if (functions != null) {
                request.SingleRowFunctions = new Dictionary<string, string>(functions);
            }

            var response = RunProbe(request);
            Assert.That(response.CompileError, Is.Null);
            return EPCompiledIOUtil.Read(new FileInfo(file));
        }

        private static void AssertRefused(
            EPRuntime runtime,
            EPCompiled compiled,
            string expectedInMessage)
        {
            var before = runtime.DeploymentService.Deployments;
            var exception = Assert.Throws<EPDeployException>(() => runtime.DeploymentService.Deploy(compiled));
            Assert.That(exception.Message, Does.Contain(expectedInMessage));
            Assert.That(exception.Message, Does.Contain("compil").IgnoreCase, "the message does not say to recompile");
            Assert.That(runtime.DeploymentService.Deployments, Is.EquivalentTo(before), "a deployment was left behind");
        }

        private static List<string> SendValue(
            EPRuntime runtime,
            EPDeployment deployment,
            Type eventType,
            int value)
        {
            var output = Listen(deployment);
            var instance = Activator.CreateInstance(eventType);
            eventType.GetProperty("Val").SetValue(instance, value);
            runtime.EventService.SendEventBean(instance, "Ev");
            return output;
        }

        [Test]
        [Ignore("Not implemented yet")]
        [TestCase(EventChange.None)]
        [TestCase(EventChange.PropertyRemoved)]
        [TestCase(EventChange.PropertyTypeChanged)]
        [TestCase(EventChange.MethodBodyChanged)]
        public void DeployRefusesChangedEventAssembly(EventChange change)
        {
            var name = SupportLibrary.NewName("Events");
            var counterName = SupportLibrary.NewName("Counter");
            var original = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name));
            var changed = change switch {
                EventChange.PropertyRemoved => SupportLibrary.Emit(
                    name, SupportDependencyLibraries.Event(name, other: false)),
                EventChange.PropertyTypeChanged => SupportLibrary.Emit(
                    name, SupportDependencyLibraries.Event(name, "long")),
                EventChange.MethodBodyChanged => SupportLibrary.Emit(
                    name, SupportDependencyLibraries.Event(name, twice: "Val * 3")),
                _ => original
            };
            var counter = SupportLibrary.Emit(counterName, SupportDependencyLibraries.Counter(counterName));

            var compiled = CompileElsewhere(
                string.Format(EVENT_SCHEMA, name) +
                "create variable int v = nextCall();\n" +
                "@name('s0') select Twice as c from Ev#lastevent;\n",
                new Dictionary<string, string> { { "nextCall", counterName + ".Counter.Next" } },
                original,
                counter);

            changed.LoadInDefaultContext();
            var calls = counter.LoadInDefaultContext().GetType(counterName + ".Counter").GetField("Calls");

            WithRuntime(
                NewConfiguration(),
                runtime => {
                    if (change == EventChange.None) {
                        // the control: deploying runs the generated code, which counts the call
                        runtime.DeploymentService.Deploy(compiled);
                        Assert.That(calls.GetValue(null), Is.EqualTo(1));
                    }
                    else {
                        AssertRefused(runtime, compiled, name);
                        Assert.That(calls.GetValue(null), Is.EqualTo(0), "generated code ran");
                    }
                });
        }

        [Test]
        [Ignore("Not implemented yet")]
        public void DeployRefusesOtherBuildWithSameNameAndVersion()
        {
            var name = SupportLibrary.NewName("Events");
            var original = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name));
            var other = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name, "string", "Val + Val"));

            var compiled = CompileElsewhere(
                string.Format(EVENT_SCHEMA, name) + "@name('s0') select Val as c from Ev#lastevent;\n",
                null,
                original);
            other.LoadInDefaultContext();

            WithRuntime(NewConfiguration(), runtime => AssertRefused(runtime, compiled, name));
        }

        [Test]
        [Ignore("Not implemented yet")]
        public void DeployRefusesChangedConstant()
        {
            var name = SupportLibrary.NewName("Constants");
            var original = SupportLibrary.Emit(name, SupportDependencyLibraries.Constant(name, 10));
            var changed = SupportLibrary.Emit(name, SupportDependencyLibraries.Constant(name, 100));

            var compiled = CompileElsewhere(
                "@public @buseventtype create schema Ev(Val int);\n" +
                $"@name('s0') select Val + {name}.Limits.Max as c from Ev#lastevent;\n",
                null,
                original);
            changed.LoadInDefaultContext();

            WithRuntime(NewConfiguration(), runtime => AssertRefused(runtime, compiled, name));
        }

        [Test]
        [Ignore("Not implemented yet")]
        [TestCase(null)]
        [TestCase("0.9.0.0")]
        public void DeployRefusesMissingOrLowerVersionAssembly(string boundVersion)
        {
            var name = SupportLibrary.NewName("Events");
            var original = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name));

            var compiled = CompileElsewhere(
                string.Format(EVENT_SCHEMA, name) + "@name('s0') select Twice as c from Ev#lastevent;\n",
                null,
                original);
            if (boundVersion != null) {
                SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name), boundVersion).LoadInDefaultContext();
            }

            WithRuntime(NewConfiguration(), runtime => AssertRefused(runtime, compiled, name));
        }

        [Test]
        [Ignore("Not implemented yet")]
        [TestCase(false)]
        [TestCase(true)]
        public void DeployRefusesRecompiledPathParent(bool changeShape)
        {
            const string parentModule =
                "module dependencyParent;\n" +
                "@public @buseventtype create schema ParentEvent(Val int{0});\n" +
                "@public create window ParentWindow#keepall as ParentEvent;\n" +
                "insert into ParentWindow select * from ParentEvent;\n";
            var parent = string.Format(parentModule, "");

            WithRuntime(
                NewConfiguration(),
                runtime => {
                    var parentDeployment = runtime.DeploymentService.Deploy(Compile(parent, NewConfiguration()));

                    var arguments = new CompilerArguments(NewConfiguration());
                    arguments.Path.Add(runtime.RuntimePath);
                    var child = SaveAndRead(
                        EPCompilerProvider.Compiler.Compile(
                            "@name('s0') select Val as c from ParentWindow;\n", arguments));

                    runtime.DeploymentService.Undeploy(parentDeployment.DeploymentId);
                    var recompiled = changeShape ? string.Format(parentModule, ", Added string") : parent;
                    runtime.DeploymentService.Deploy(Compile(recompiled, NewConfiguration()));

                    AssertRefused(runtime, child, "dependencyParent");
                });
        }

        [Test]
        [Ignore("Not implemented yet")]
        [TestCase("NEsper.Common")]
        [TestCase("NEsper.Compat")]
        public void DeployRefusesOtherNEsperBuild(string assemblyName)
        {
            var compiled = Compile(
                "@public @buseventtype create schema Ev(Val int);\n@name('s0') select Val as c from Ev;\n",
                NewConfiguration());

            // the same module, its record naming another build of the NEsper assembly
            var found = false;
            var assemblies = AssemblyDependencies(compiled)
                .Select(
                    entry => {
                        if ((string) entry.Name != assemblyName) {
                            return (object) entry;
                        }

                        found = true;
                        object mvid = entry.Mvid;
                        object identity = entry.ContentIdentity;
                        return CopyWith(
                            (object) entry,
                            new Dictionary<string, object> {
                                { "mvid", mvid is Guid ? (object) Guid.NewGuid() : Guid.NewGuid().ToString() },
                                { "contentIdentity", Altered(identity) }
                            });
                    })
                .ToList();
            Assert.That(found, Is.True, $"the record does not name {assemblyName}");

            var typed = Array.CreateInstance(assemblies[0].GetType(), assemblies.Count);
            for (var i = 0; i < assemblies.Count; i++) {
                typed.SetValue(assemblies[i], i);
            }

            var changedRecord = CopyWith(
                (object) Dependencies(compiled),
                new Dictionary<string, object> { { "assemblies", typed } });
            var manifest = (EPCompiledManifest) CopyWith(
                compiled.Manifest,
                new Dictionary<string, object> { { "dependencies", changedRecord } });
            var tampered = SaveAndRead(new EPCompiled(compiled.CompiledAssemblies, manifest));

            WithRuntime(NewConfiguration(), runtime => AssertRefused(runtime, tampered, assemblyName));
        }

        private static object Altered(object identity)
        {
            if (identity is byte[] bytes) {
                return bytes.Select(_ => (byte) ~_).ToArray();
            }

            var text = (string) identity;
            var last = text[text.Length - 1] == '0' ? '1' : '0';
            return text.Substring(0, text.Length - 1) + last;
        }

        [Test]
        [Ignore("Not implemented yet")]
        public void CheckFollowsSplitLoadCopy()
        {
            var name = SupportLibrary.NewName("Events");
            var epl = string.Format(EVENT_SCHEMA, name) + "@name('s0') select Twice as c from Ev#lastevent;\n";

            SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name)).LoadInDefaultContext();
            var onDefault = SaveAndRead(Compile(epl, NewConfiguration()));

            var copy = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name, twice: "Val * 3"))
                .LoadInOwnContext();
            EPCompiled onCopy;
            using (copy.Context.EnterContextualReflection()) {
                onCopy = SaveAndRead(Compile(epl, new Configuration(SupportContainer.CreateContainer())));
            }

            WithRuntime(
                NewConfiguration(),
                runtime => {
                    AssertRefused(runtime, onDefault, name);

                    var deployment = runtime.DeploymentService.Deploy(onCopy);
                    var output = SendValue(runtime, deployment, copy.Assembly.GetType(name + ".Ev"), 10);
                    Assert.That(output, Is.EqualTo(new[] { "30" }));
                });
        }

        [Test]
        [Ignore("Not implemented yet")]
        public void CheckFollowsResolvingHook()
        {
            var name = SupportLibrary.NewName("Events");
            var epl = string.Format(EVENT_SCHEMA, name) + "@name('s0') select Twice as c from Ev#lastevent;\n";
            var supplied = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name));
            var other = SupportLibrary.Emit(name, SupportDependencyLibraries.Event(name, twice: "Val * 3"));

            var onSupplied = CompileElsewhere(epl, null, supplied);
            var onOther = CompileElsewhere(epl, null, other);

            var library = supplied.LoadInOwnContext();
            using var hook = new SupportResolvingHook();
            hook.Supply(library.Assembly);

            WithRuntime(
                NewConfiguration(),
                runtime => {
                    AssertRefused(runtime, onOther, name);

                    var deployment = runtime.DeploymentService.Deploy(onSupplied);
                    var output = SendValue(runtime, deployment, library.Assembly.GetType(name + ".Ev"), 10);
                    Assert.That(output, Is.EqualTo(new[] { "20" }));
                });
        }

        [Test]
        [Ignore("Not implemented yet")]
        public void UnchangedDependenciesDeployAndMatchFreshCompile()
        {
            var eventName = SupportLibrary.NewName("Events");
            var functionName = SupportLibrary.NewName("Functions");
            var events = SupportLibrary.Emit(eventName, SupportDependencyLibraries.Event(eventName))
                .LoadInDefaultContext();
            SupportLibrary.Emit(functionName, SupportDependencyLibraries.Functions(functionName))
                .LoadInDefaultContext();

            Configuration MakeConfiguration()
            {
                var configuration = NewConfiguration();
                configuration.Compiler.AddPlugInSingleRowFunction("doubled", functionName + ".Fn", "Twice");
                return configuration;
            }

            var parent = "module unchangedParent;\n" +
                         string.Format(EVENT_SCHEMA, eventName) +
                         "@public create window ParentWindow#keepall as Ev;\n" +
                         "insert into ParentWindow select * from Ev;\n";
            const string child = "@name('s0') select doubled(Twice) as c from ParentWindow;\n";

            WithRuntime(
                MakeConfiguration(),
                runtime => {
                    runtime.DeploymentService.Deploy(Compile(parent, MakeConfiguration()));

                    EPCompiled CompileChild()
                    {
                        var arguments = new CompilerArguments(MakeConfiguration());
                        arguments.Path.Add(runtime.RuntimePath);
                        return EPCompilerProvider.Compiler.Compile(child, arguments);
                    }

                    var saved = SaveAndRead(CompileChild());
                    var fromFile = Listen(runtime.DeploymentService.Deploy(saved));
                    var fresh = Listen(runtime.DeploymentService.Deploy(CompileChild()));

                    var eventType = events.GetType(eventName + ".Ev");
                    foreach (var value in new[] { 1, 5 }) {
                        var instance = Activator.CreateInstance(eventType);
                        eventType.GetProperty("Val").SetValue(instance, value);
                        runtime.EventService.SendEventBean(instance, "Ev");
                    }

                    Assert.That(fromFile, Is.EqualTo(new[] { "4", "20" }));
                    Assert.That(fromFile, Is.EqualTo(fresh));
                });
        }
    }
}
