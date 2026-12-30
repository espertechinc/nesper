using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NEsper.Scripting.ClearScript;

using NUnit.Framework;

namespace com.espertech.esper.runtime.script
{
    /// <summary>
    /// JavaScript expressions through NEsper.Scripting.ClearScript, and the native engine libraries that a project
    /// or a package user gets with it. This project references no ClearScript package itself.
    /// </summary>
    [TestFixture]
    public class TestJavaScriptScripting : AbstractRuntimeTest
    {
        private const string LINUX_LIBRARY = "ClearScriptV8.linux-x64.so";

        [Test]
        public void ScriptExpressionReturnsItsResult()
        {
            var configuration = new Configuration(Container);
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Common.Scripting.AddEngine(typeof(ScriptingEngineJavascriptV8));

            var runtime = EPRuntimeProvider.GetRuntime("TestJavaScriptScripting-" + Guid.NewGuid(), configuration);
            try {
                var compiled = EPCompilerProvider.Compiler.Compile(
                    "@name('s0') expression int js:combine(a, b) [ return a * 100 + b; ] " +
                    "select combine(IntPrimitive, IntBoxed) as c0 from SupportBean",
                    new CompilerArguments(configuration));
                var deployment = runtime.DeploymentService.Deploy(compiled);
                object received = null;
                deployment.Statements[0].Events += (sender, args) => received = args.NewEvents[0].Get("c0");

                runtime.EventService.SendEventBean(
                    new SupportBean("E1", 7) { IntBoxed = 35 },
                    nameof(SupportBean));

                Assert.That(received, Is.EqualTo(735));
            }
            finally {
                runtime.Destroy();
            }
        }

        [Test]
        public void BuildOutputHasTheEngineLibraryForLinux()
        {
            Assert.That(NativeLibrary("win-x64", "ClearScriptV8.win-x64.dll"), Does.Exist);
            Assert.That(NativeLibrary("win-x86", "ClearScriptV8.win-x86.dll"), Does.Exist);
            Assert.That(NativeLibrary("linux-x64", LINUX_LIBRARY), Does.Exist);
        }

        [Test]
        public void PackageBringsTheEngineLibraryForLinux()
        {
            // the build of this project writes the package and copies it here
            var path = Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                "packages-under-test",
                "NEsper.Scripting.ClearScript.nupkg");

            using var package = ZipFile.OpenRead(path);
            var holdsTheLibrary = package.Entries.Any(
                entry => entry.FullName == "runtimes/linux-x64/native/" + LINUX_LIBRARY);

            XDocument nuspec;
            using (var stream = package.Entries.Single(entry => entry.FullName.EndsWith(".nuspec")).Open()) {
                nuspec = XDocument.Load(stream);
            }

            foreach (var framework in new[] { "net8.0", "net9.0" }) {
                var group = nuspec.Descendants()
                    .Single(e => e.Name.LocalName == "group" && (string) e.Attribute("targetFramework") == framework);
                var dependencies = group.Elements()
                    .ToDictionary(e => (string) e.Attribute("id"), e => (string) e.Attribute("version"));

                Assert.That(dependencies.Keys, Does.Contain("Microsoft.ClearScript"), framework);
                if (!holdsTheLibrary) {
                    Assert.That(
                        dependencies.Keys,
                        Does.Contain("Microsoft.ClearScript.V8.Native.linux-x64"),
                        framework);
                    Assert.That(
                        dependencies["Microsoft.ClearScript.V8.Native.linux-x64"],
                        Is.EqualTo(dependencies["Microsoft.ClearScript"]),
                        framework);
                }
            }
        }

        private static string NativeLibrary(
            string runtimeIdentifier,
            string fileName)
        {
            return Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                "runtimes",
                runtimeIdentifier,
                "native",
                fileName);
        }
    }
}
