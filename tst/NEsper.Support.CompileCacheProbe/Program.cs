using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text.Json;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compat.logging;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.client.util;
using com.espertech.esper.runtime.client;

namespace NEsper.Support.CompileCacheProbe
{
    /// <summary>
    /// One application run: loads the given libraries, compiles a module (with the compile cache on when a directory
    /// is given), optionally deploys it and sends events, and reports what happened.  The tests start it to get a
    /// "later process" or a process that binds another build of a library.
    /// </summary>
    public static class Program
    {
        public class Request
        {
            public List<string> Libraries { get; set; } = new List<string>();
            public string CacheDirectory { get; set; }
            public string ParentEpl { get; set; }
            public string Epl { get; set; }
            public Dictionary<string, string> SingleRowFunctions { get; set; } = new Dictionary<string, string>();
            public string EventClass { get; set; }
            public string EventTypeName { get; set; }
            public List<int> Values { get; set; } = new List<int>();
            public string SaveTo { get; set; }
            public bool Deploy { get; set; }
            public int Repeat { get; set; } = 1;
        }

        public class Compilation
        {
            public List<string> AssemblyNames { get; set; } = new List<string>();
            public List<string> Output { get; set; } = new List<string>();
        }

        public class Response
        {
            public List<Compilation> Compilations { get; set; } = new List<Compilation>();
            public List<string> Warnings { get; set; } = new List<string>();
            public string CompileError { get; set; }
        }

        private static readonly ConcurrentQueue<string> Warnings = new ConcurrentQueue<string>();

        public static int Main(string[] args)
        {
            LogManager.FactoryLoggerFromType = type => new WarningLog();
            LogManager.FactoryLoggerFromName = name => new WarningLog();

            var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(args[0]));
            var response = new Response();
            foreach (var library in request.Libraries) {
                AssemblyLoadContext.Default.LoadFromAssemblyPath(library);
            }

            try {
                for (var i = 0; i < request.Repeat; i++) {
                    response.Compilations.Add(Run(request));
                }
            }
            catch (EPCompileException ex) {
                response.CompileError = ex.GetType().Name;
            }

            response.Warnings = Warnings.ToList();
            File.WriteAllText(args[1], JsonSerializer.Serialize(response));
            return 0;
        }

        private static Configuration MakeConfiguration(Request request, bool cache)
        {
            var configuration = new Configuration();
            foreach (var function in request.SingleRowFunctions) {
                var separator = function.Value.LastIndexOf('.');
                configuration.Compiler.AddPlugInSingleRowFunction(
                    function.Key,
                    function.Value.Substring(0, separator),
                    function.Value.Substring(separator + 1));
            }

            if (cache && request.CacheDirectory != null) {
                dynamic settings = ((dynamic) configuration.Compiler).Cache;
                settings.Directory = request.CacheDirectory;
                settings.Enabled = true;
            }

            return configuration;
        }

        private static Compilation Run(Request request)
        {
            var configuration = MakeConfiguration(request, true);
            var compiler = EPCompilerProvider.Compiler;
            var arguments = new CompilerArguments(configuration);

            EPCompiled parent = null;
            if (request.ParentEpl != null) {
                parent = compiler.Compile(
                    request.ParentEpl,
                    new CompilerArguments(MakeConfiguration(request, false)));
                arguments.Path.Add(parent);
            }

            var compiled = compiler.Compile(request.Epl, arguments);
            var result = new Compilation {
                AssemblyNames = compiled.CompiledAssemblies.Select(_ => _.Name).OrderBy(_ => _).ToList()
            };

            if (request.SaveTo != null) {
                EPCompiledIOUtil.Write(compiled, new FileInfo(request.SaveTo));
            }

            if (request.Deploy) {
                var runtime = EPRuntimeProvider.GetRuntime(
                    "probe-" + Guid.NewGuid().ToString("N"),
                    new Configuration());
                try {
                    if (parent != null) {
                        runtime.DeploymentService.Deploy(parent);
                    }

                    var deployment = runtime.DeploymentService.Deploy(compiled);
                    var statement = deployment.Statements.Single(_ => _.Name == "s0");
                    statement.Events += (sender, e) => {
                        foreach (var newEvent in e.NewEvents) {
                            result.Output.Add(Convert.ToString(newEvent.Get("c")));
                        }
                    };

                    var eventClass = request.EventClass == null
                        ? null
                        : AssemblyLoadContext.Default.Assemblies
                            .Select(_ => _.GetType(request.EventClass, false))
                            .FirstOrDefault(_ => _ != null);
                    foreach (var value in request.Values) {
                        if (request.EventClass == null) {
                            runtime.EventService.SendEventMap(
                                new Dictionary<string, object> { { "Val", value } },
                                request.EventTypeName);
                        }
                        else {
                            var instance = Activator.CreateInstance(eventClass);
                            var property = eventClass.GetProperty("Val");
                            property.SetValue(instance, Convert.ChangeType(value, property.PropertyType));
                            runtime.EventService.SendEventBean(instance, request.EventTypeName);
                        }
                    }
                }
                finally {
                    runtime.Destroy();
                }
            }

            return result;
        }

        private class WarningLog : ILog
        {
            public bool IsDebugEnabled => false;
            public bool IsInfoEnabled => false;
            public bool IsWarnEnabled => true;
            public bool IsErrorEnabled => true;
            public bool IsFatalEnabled => true;

            // some messages use "{}" placeholders, which string.Format refuses; the logger must not throw
            private static void Record(string messageFormat, object[] args)
            {
                try {
                    Warnings.Enqueue(string.Format(messageFormat, args));
                }
                catch (FormatException) {
                    Warnings.Enqueue(messageFormat + " " + string.Join(" ", args));
                }
            }

            public void Debug(string message) { }
            public void Debug(string messageFormat, params object[] args) { }
            public void Debug(string message, Exception e) { }
            public void Info(string message) { }
            public void Info(string messageFormat, params object[] args) { }
            public void Info(string message, Exception e) { }
            public void Warn(string message) => Warnings.Enqueue(message);
            public void Warn(string messageFormat, params object[] args) => Record(messageFormat, args);
            public void Warn(string message, Exception e) => Warnings.Enqueue(message + " " + e.Message);
            public void Error(string message) => Warnings.Enqueue(message);
            public void Error(string messageFormat, params object[] args) => Record(messageFormat, args);
            public void Error(string message, Exception e) => Warnings.Enqueue(message + " " + e.Message);
            public void Fatal(string message) => Warnings.Enqueue(message);
            public void Fatal(string messageFormat, params object[] args) => Record(messageFormat, args);
            public void Fatal(string message, Exception e) => Warnings.Enqueue(message + " " + e.Message);
        }
    }
}
