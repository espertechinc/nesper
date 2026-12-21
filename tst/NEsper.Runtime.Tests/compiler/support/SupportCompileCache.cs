using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.client.util;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

using Probe = NEsper.Support.CompileCacheProbe.Program;

namespace com.espertech.esper.runtime.compiler.support
{
    /// <summary>
    /// Helpers shared by the tests of the dependency record, the deploy check and the compile cache.
    /// </summary>
    internal static class SupportCompileCache
    {
        public static EPCompiled Compile(
            string epl,
            Configuration configuration,
            params EPCompiled[] path)
        {
            var arguments = new CompilerArguments(configuration);
            foreach (var parent in path) {
                arguments.Path.Add(parent);
            }

            return EPCompilerProvider.Compiler.Compile(epl, arguments);
        }

        public static EPCompiled SaveAndRead(EPCompiled compiled)
        {
            using var scratch = new SupportScratchDirectory();
            var file = new FileInfo(Path.Combine(scratch.Path, "module.epc"));
            EPCompiledIOUtil.Write(compiled, file);
            return EPCompiledIOUtil.Read(file);
        }

        public static void WithRuntime(
            Configuration configuration,
            Action<EPRuntime> action)
        {
            var runtime = EPRuntimeProvider.GetRuntime($"CompileCache-{Guid.NewGuid():N}", configuration);
            try {
                action.Invoke(runtime);
            }
            finally {
                runtime.Destroy();
            }
        }

        /// <summary>Listens to statement s0 of a deployment and returns the values of its column c.</summary>
        public static List<string> Listen(EPDeployment deployment)
        {
            var values = new List<string>();
            var statement = deployment.Statements.Single(_ => _.Name == "s0");
            statement.Events += (sender, args) => {
                foreach (var newEvent in args.NewEvents) {
                    values.Add(Convert.ToString(newEvent.Get("c")));
                }
            };
            return values;
        }

        public static List<string> AssemblyNames(EPCompiled compiled)
        {
            return compiled.CompiledAssemblies.Select(_ => _.Name).OrderBy(_ => _).ToList();
        }

        /// <summary>The compile cache section of a configuration.</summary>
        public static dynamic CacheSettings(Configuration configuration)
        {
            return ((dynamic) configuration.Compiler).Cache;
        }

        public static void EnableCache(
            Configuration configuration,
            string directory)
        {
            var settings = CacheSettings(configuration);
            settings.Directory = directory;
            settings.Enabled = true;
        }

        /// <summary>The dependency record of a compiled module's manifest.</summary>
        public static dynamic Dependencies(EPCompiled compiled)
        {
            return ((dynamic) compiled.Manifest).Dependencies;
        }

        public static List<dynamic> AssemblyDependencies(EPCompiled compiled)
        {
            var result = new List<dynamic>();
            foreach (var dependency in Dependencies(compiled).Assemblies) {
                result.Add(dependency);
            }

            return result;
        }

        /// <summary>
        /// Creates another instance of a value object through its public constructor, taking each argument from the
        /// property of the same name except those replaced.
        /// </summary>
        public static object CopyWith(
            object original,
            IDictionary<string, object> replaced)
        {
            var type = original.GetType();
            var constructor = type.GetConstructors().OrderByDescending(_ => _.GetParameters().Length).First();
            var arguments = constructor.GetParameters()
                .Select(
                    parameter => {
                        var replacement = replaced.FirstOrDefault(
                            _ => string.Equals(_.Key, parameter.Name, StringComparison.OrdinalIgnoreCase));
                        if (replacement.Key != null) {
                            return replacement.Value;
                        }

                        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
                        var property = type.GetProperty(parameter.Name, flags) ??
                                       type.GetProperty("Is" + parameter.Name, flags);
                        Assert.That(property, Is.Not.Null, $"{type.Name} has no property for '{parameter.Name}'");
                        return property.GetValue(original);
                    })
                .ToArray();
            return constructor.Invoke(arguments);
        }

        /// <summary>Runs the support console program in a process of its own.</summary>
        public static Probe.Response RunProbe(Probe.Request request)
        {
            using var process = new SupportProbeProcess(request);
            return process.Complete();
        }
    }

    internal sealed class SupportScratchDirectory : IDisposable
    {
        public SupportScratchDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NEsperCompileCache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public IList<string> Files => Directory.GetFiles(Path, "*", SearchOption.AllDirectories);

        public void Clear()
        {
            Directory.Delete(Path, true);
            Directory.CreateDirectory(Path);
        }

        public void CopyTo(SupportScratchDirectory target)
        {
            foreach (var file in Files) {
                var copy = System.IO.Path.Combine(target.Path, System.IO.Path.GetRelativePath(Path, file));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(copy));
                File.Copy(file, copy);
            }
        }

        public void Dispose()
        {
            try {
                Directory.Delete(Path, true);
            }
            catch (IOException) {
                // a scratch directory left behind does not matter
            }
            catch (UnauthorizedAccessException) {
            }
        }
    }

    internal sealed class SupportProbeProcess : IDisposable
    {
        private const int TIMEOUT_MILLISECONDS = 180000;

        private readonly SupportScratchDirectory _scratch = new SupportScratchDirectory();
        private readonly Process _process;
        private readonly System.Threading.Tasks.Task<string> _output;
        private readonly System.Threading.Tasks.Task<string> _error;

        public SupportProbeProcess(Probe.Request request)
        {
            var requestFile = System.IO.Path.Combine(_scratch.Path, "request.json");
            File.WriteAllText(requestFile, JsonSerializer.Serialize(request));
            var start = new ProcessStartInfo("dotnet") {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // the probe runs on this test project's output and dependency list, so that it has the very NEsper
            // assemblies of the test process: a module it saves is deployable here
            const string tests = "NEsper.Runtime.Tests";
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--runtimeconfig");
            start.ArgumentList.Add(Output(tests + ".runtimeconfig.json"));
            start.ArgumentList.Add("--depsfile");
            start.ArgumentList.Add(Output(tests + ".deps.json"));
            start.ArgumentList.Add(Output("NEsper.Support.CompileCacheProbe.dll"));
            start.ArgumentList.Add(requestFile);
            start.ArgumentList.Add(ResponseFile);
            _process = Process.Start(start);
            _output = _process.StandardOutput.ReadToEndAsync();
            _error = _process.StandardError.ReadToEndAsync();
        }

        private string ResponseFile => System.IO.Path.Combine(_scratch.Path, "response.json");

        public Probe.Response Complete()
        {
            Assert.That(_process.WaitForExit(TIMEOUT_MILLISECONDS), Is.True, "the probe process did not end");
            Assert.That(_process.ExitCode, Is.Zero, () => _output.Result + _error.Result);
            return JsonSerializer.Deserialize<Probe.Response>(File.ReadAllText(ResponseFile));
        }

        public void Dispose()
        {
            if (!_process.HasExited) {
                _process.Kill();
            }

            _process.Dispose();
            _scratch.Dispose();
        }

        private static string Output(string fileName)
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, fileName);
            Assert.That(File.Exists(path), Is.True, $"not in the test output: {path}");
            return path;
        }
    }
}
