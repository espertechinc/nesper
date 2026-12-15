using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

namespace NEsper.Benchmarks.Micro.Compile
{
    /// <summary>
    /// Checks that compiles work again once the file of a loaded assembly, which could not be read for a moment, can be
    /// read.  It takes real files away, so it is a program of its own, run in a fresh process with:
    /// <c>dotnet run -c Release -f &lt;net8.0|net9.0&gt; --project tst/NEsper.Benchmarks.Micro -- compile-references-check</c>
    /// </summary>
    public static class CompileReferencesCheck
    {
        private static int _sequence = 1000;

        /// <returns>zero when the check passes, one otherwise</returns>
        public static int CompileSucceedsOnceAnUnreadableAssemblyFileIsBack()
        {
            Console.WriteLine($".NET {Environment.Version}");
            try {
                var root = Path.Combine(Path.GetTempPath(), "nesper-compile-references-check");
                RemoveEarlierRuns(root);

                // each way of making the gap needs an assembly no compile has referenced yet
                var passed = Check(root, "One", "file renamed away", false);
                passed &= Check(root, "Two", "file renamed away, an empty file in its place", true);

                Console.WriteLine(passed ? "PASS" : "FAIL");
                return passed ? 0 : 1;
            }
            catch (Exception e) {
                Console.WriteLine(e);
                Console.WriteLine("FAIL");
                return 1;
            }
        }

        private static void RemoveEarlierRuns(string root)
        {
            if (!Directory.Exists(root)) {
                return;
            }

            foreach (var folder in Directory.GetDirectories(root)) {
                try {
                    Directory.Delete(folder, true);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
                    Console.WriteLine($"could not remove {folder}: {e.Message}");
                }
            }
        }

        private static bool Check(string root, string suffix, string gap, bool emptyFileInPlace)
        {
            var assemblyName = "NEsper.Support.LateAssembly" + suffix;
            if (AssemblyLoadContext.Default.Assemblies.Any(_ => _.GetName().Name == assemblyName)) {
                Console.WriteLine($"{gap}: {assemblyName} is already loaded");
                return false;
            }

            var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, assemblyName + ".dll");
            File.Copy(Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll"), path);

            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
            var eventType = assembly.GetType("com.espertech.esper.lateassembly.LateEvent" + suffix, true)!;
            var epl = $"@name('s0') select LateValue from {eventType.Name}(LateValue != -{++_sequence});\n";
            var configuration = MakeConfiguration(eventType);

            var away = path + ".away";
            File.Move(path, away);
            try {
                if (emptyFileInPlace) {
                    File.WriteAllBytes(path, Array.Empty<byte>());
                }

                try {
                    Compile(epl, configuration);
                    Console.WriteLine($"{gap}: the compile during the gap succeeded");
                }
                catch (Exception e) {
                    Console.WriteLine($"{gap}: the compile during the gap threw {e.GetType().Name}: {e.Message}");
                }
            }
            finally {
                if (File.Exists(path)) {
                    File.Delete(path);
                }

                File.Move(away, path);
            }

            var passed = CompileAndRun(gap + ", then same configuration", epl, configuration, eventType);
            passed &= CompileAndRun(gap + ", then new configuration", epl, MakeConfiguration(eventType), eventType);
            return passed;
        }

        private static bool CompileAndRun(string label, string epl, Configuration configuration, Type eventType)
        {
            EPRuntime? runtime = null;
            try {
                var compiled = Compile(epl, configuration);
                runtime = EPRuntimeProvider.GetRuntime($"CompileReferencesCheck-{Guid.NewGuid():N}", configuration);

                var received = new List<object>();
                var statement = runtime.DeploymentService.Deploy(compiled).Statements[0];
                statement.Events += (sender, args) => {
                    foreach (var newEvent in args.NewEvents) {
                        received.Add(newEvent.Get("LateValue"));
                    }
                };

                const int value = 42;
                var instance = Activator.CreateInstance(eventType)!;
                eventType.GetProperty("LateValue")!.SetValue(instance, value);
                runtime.EventService.SendEventBean(instance, eventType.Name);

                var passed = received.Count == 1 && Equals(received[0], value);
                Console.WriteLine(
                    $"{label}: " +
                    (passed ? "ok" : $"FAILED, received [{string.Join(",", received)}] instead of [{value}]"));
                return passed;
            }
            catch (Exception e) {
                Console.WriteLine($"{label}: FAILED, {e}");
                return false;
            }
            finally {
                runtime?.Destroy();
            }
        }

        private static Configuration MakeConfiguration(Type eventType)
        {
            var configuration = new Configuration();
            configuration.Compiler.ByteCode.ThreadPoolCompilerNumThreads = 0;
            configuration.Runtime.Threading.IsInternalTimerEnabled = false;
            configuration.Common.AddEventType(eventType);
            return configuration;
        }

        private static EPCompiled Compile(string epl, Configuration configuration)
        {
            var compiler = EPCompilerProvider.Compiler;
            return compiler.Compile(compiler.ParseModule(epl), new CompilerArguments(configuration));
        }
    }
}
