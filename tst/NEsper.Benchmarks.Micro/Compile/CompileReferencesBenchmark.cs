using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;

using Microsoft.CodeAnalysis;

namespace NEsper.Benchmarks.Micro.Compile
{
    /// <summary>
    /// Compares compile time with the default configuration against a configuration whose resolver reads every
    /// referenced assembly anew.  A plain program rather than a BenchmarkDotNet benchmark: the two variants take turns
    /// in one process.  Run with:
    /// <c>dotnet run -c Release -f net9.0 --project tst/NEsper.Benchmarks.Micro -- compile-references</c>
    /// </summary>
    public static class CompileReferencesBenchmark
    {
        private const int RUNS = 3;
        private const int COMPILES_PER_RUN = 15;
        private const double LIMIT = 1.0 / 3.0;

        private static int _sequence = 1000;

        /// <returns>zero when every comparison is within the limit, one otherwise</returns>
        public static int DefaultAgainstReferencesReadAnew()
        {
#if DEBUG
            Console.WriteLine("This comparison needs a Release build.");
            return 1;
#else
            if (Environment.Version.Major != 9) {
                Console.WriteLine("This comparison is made on net9.0.");
                return 1;
            }

            // the module on the path of the fire-and-forget query
            var windowName = $"BenchWindow{Next()}";
            var window = Compile($"@public create window {windowName}#keepall as SupportBean;\n", DefaultConfiguration());

            var cases = new List<(string name, Func<Action<Configuration>> prepare)> {
                ("module of 1 statement", () => Module(StatementModule(1))),
                ("module of 3 statements", () => Module(StatementModule(3))),
                ("module of 10 statements", () => Module(StatementModule(10))),
                ("module with an inlined class", () => Module(InlinedClassModule())),
                ("fire-and-forget query", () => Query($"select * from {windowName} where IntPrimitive = {Next()}", window))
            };

            Console.WriteLine(
                $".NET {Environment.Version}, {Environment.ProcessorCount} processors, compiler pool off, " +
                $"{RUNS} runs of {COMPILES_PER_RUN} compiles per variant, limit {LIMIT:F3}");

            var passed = true;
            foreach (var (name, prepare) in cases) {
                foreach (var newPerCompile in new[] { false, true }) {
                    var byDefault = new List<double>();
                    var byReReading = new List<double>();
                    var variants = new[] {
                        (make: (Func<Configuration>) DefaultConfiguration, times: byDefault),
                        (make: (Func<Configuration>) ReReadingConfiguration, times: byReReading)
                    };
                    var shared = variants.Select(_ => _.make()).ToArray();

                    for (var run = 0; run < RUNS; run++) {
                        for (var v = 0; v < variants.Length; v++) {
                            // the first compile of each run is a warm-up and is not timed
                            for (var i = 0; i <= COMPILES_PER_RUN; i++) {
                                var configuration = newPerCompile ? variants[v].make() : shared[v];
                                var compile = prepare();
                                var stopwatch = Stopwatch.StartNew();
                                compile(configuration);
                                stopwatch.Stop();
                                if (i > 0) {
                                    variants[v].times.Add(stopwatch.Elapsed.TotalMilliseconds);
                                }
                            }
                        }
                    }

                    var defaultMedian = Median(byDefault);
                    var reReadingMedian = Median(byReReading);
                    var ratio = defaultMedian / reReadingMedian;
                    var within = ratio <= LIMIT;
                    passed &= within;

                    Console.WriteLine(
                        $"{name}, {(newPerCompile ? "new configuration per compile" : "one configuration")}: " +
                        $"default {defaultMedian:F1} ms, read anew {reReadingMedian:F1} ms, ratio {ratio:F2} " +
                        (within ? "ok" : "OVER THE LIMIT"));
                }
            }

            Console.WriteLine($"assemblies in the default load context: {AssemblyLoadContext.Default.Assemblies.Count()}");
            Console.WriteLine(passed ? "PASS" : "FAIL");
            return passed ? 0 : 1;
#endif
        }

        private static int Next()
        {
            return ++_sequence;
        }

        private static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(_ => _).ToList();
            var middle = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
        }

        private static Action<Configuration> Module(string epl)
        {
            return configuration => Compile(epl, configuration);
        }

        private static Action<Configuration> Query(string epl, EPCompiled path)
        {
            return configuration => {
                var arguments = new CompilerArguments(configuration);
                arguments.Path.Add(path);
                EPCompilerProvider.Compiler.CompileQuery(epl, arguments);
            };
        }

        private static string StatementModule(int statements)
        {
            return string.Concat(
                Enumerable.Range(0, statements)
                    .Select(i => $"@name('s{i}') select * from SupportBean(IntPrimitive = {Next()});\n"));
        }

        private static string InlinedClassModule()
        {
            var id = Next();
            return
                "create inlined_class \"\"\"\n" +
                $" namespace BenchNs{id} {{\n" +
                "   public class Helper {\n" +
                $"     public static int Add(int value) {{ return value + {id}; }}\n" +
                "   }\n" +
                " }\n" +
                "\"\"\";\n" +
                $"@name('s0') select BenchNs{id}.Helper.Add(IntPrimitive) as c from SupportBean;\n";
        }

        private static EPCompiled Compile(string epl, Configuration configuration)
        {
            var compiler = EPCompilerProvider.Compiler;
            return compiler.Compile(compiler.ParseModule(epl), new CompilerArguments(configuration));
        }

        private static Configuration Prepare(Configuration configuration)
        {
            configuration.Compiler.ByteCode.ThreadPoolCompilerNumThreads = 0;
            configuration.Common.AddEventType(typeof(SupportBean));
            return configuration;
        }

        private static Configuration DefaultConfiguration()
        {
            return Prepare(new Configuration());
        }

        private static Configuration ReReadingConfiguration()
        {
            var container = ContainerExtensions.CreateDefaultContainer(false);
            if (!container.RegisterMetadataReferenceResolver(ReadAnew)) {
                throw new InvalidOperationException("the re-reading resolver was not registered");
            }

            container
                .InitializeDefaultServices()
                .InitializeDatabaseDrivers();

            return Prepare(new Configuration(container));
        }

        private static MetadataReference ReadAnew(Assembly assembly)
        {
            return string.IsNullOrEmpty(assembly.Location)
                ? null!
                : MetadataReference.CreateFromFile(assembly.Location);
        }
    }
}
