using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.@internal.support;
using com.espertech.esper.compat.concurrency;
using com.espertech.esper.compat.threading;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.client.util;
using com.espertech.esper.container;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// The shutdown of the compiler's thread pool: a compile does not wait for idle pool threads, loses no statement
    /// and leaves no pool thread running.
    /// </summary>
    [TestFixture]
    public class TestCompilerPoolShutdown : AbstractRuntimeTest
    {
        private const int POOL_THREADS = 8;
        private const int TIMED_COMPILES = 5;
        private const double ALLOWED_EXTRA_MILLIS = 400;
        private const string UNKNOWN_PROPERTY = "NoSuchProperty";

        private const string VALID_MODULE =
            "@name('s1') select * from SupportBean#length(3);\n" +
            "@name('s2') select count(*) as c from SupportBean;\n";

        private const string FAILING_MODULE =
            "@name('s1') select * from SupportBean#length(3);\n" +
            "@name('s2') select " + UNKNOWN_PROPERTY + " from SupportBean;\n";

        private static Configuration MakeConfiguration(IContainer container, bool singleAssembly, int threads)
        {
            var configuration = new Configuration(container);
            configuration.Common.AddEventType(typeof(SupportBean));
            configuration.Compiler.ByteCode.IsSingleAssemblyPerModule = singleAssembly;
            configuration.Compiler.ByteCode.ThreadPoolCompilerNumThreads = threads;
            return configuration;
        }

        private static EPCompiled Compile(string epl, Configuration configuration)
        {
            return EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(configuration));
        }

        private static void CompileExpectingUnknownProperty(string epl, Configuration configuration)
        {
            var exception = Assert.Throws<EPCompileException>(() => Compile(epl, configuration));
            Assert.That(exception.Message, Does.Contain(UNKNOWN_PROPERTY));
        }

        private static double TimeMillis(Action action)
        {
            var stopwatch = Stopwatch.StartNew();
            action.Invoke();
            stopwatch.Stop();
            return stopwatch.Elapsed.TotalMilliseconds;
        }

        /// <summary>
        /// Warms up once with each configuration, then times compiles that alternate between the two, and compares
        /// the fastest of each.
        /// </summary>
        private static void AssertPoolAddsLittleTime(Action compileWithPool, Action compileWithoutPool)
        {
            compileWithPool.Invoke();
            compileWithoutPool.Invoke();

            var withPool = new List<double>();
            var withoutPool = new List<double>();
            for (var i = 0; i < TIMED_COMPILES; i++) {
                withPool.Add(TimeMillis(compileWithPool));
                withoutPool.Add(TimeMillis(compileWithoutPool));
            }

            var summary = new StringBuilder()
                .Append("compile millis with pool [")
                .Append(string.Join(", ", withPool.Select(_ => _.ToString("F0"))))
                .Append("], without pool [")
                .Append(string.Join(", ", withoutPool.Select(_ => _.ToString("F0"))))
                .Append(']')
                .ToString();
            TestContext.Out.WriteLine(summary);

            Assert.That(
                withPool.Min(),
                Is.LessThanOrEqualTo(withoutPool.Min() + ALLOWED_EXTRA_MILLIS),
                summary);
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void TestSmallModuleCompileDoesNotWaitForIdleThreads(bool singleAssembly)
        {
            var withPool = MakeConfiguration(Container, singleAssembly, POOL_THREADS);
            var withoutPool = MakeConfiguration(Container, singleAssembly, 0);

            AssertPoolAddsLittleTime(
                () => Compile(VALID_MODULE, withPool),
                () => Compile(VALID_MODULE, withoutPool));
        }

        [Test]
        public void TestFailingModuleCompileDoesNotWaitForIdleThreads()
        {
            var withPool = MakeConfiguration(Container, false, POOL_THREADS);
            var withoutPool = MakeConfiguration(Container, false, 0);

            AssertPoolAddsLittleTime(
                () => CompileExpectingUnknownProperty(FAILING_MODULE, withPool),
                () => CompileExpectingUnknownProperty(FAILING_MODULE, withoutPool));
        }

        [Test]
        [TestCase(2)]
        [TestCase(8)]
        [TestCase(24)]
        public void TestEveryStatementCompilesWhateverTheModuleSize(int statementCount)
        {
            var configuration = MakeConfiguration(Container, false, POOL_THREADS);
            var module = string.Concat(
                Enumerable.Range(0, statementCount)
                    .Select(i => $"@name('s{i}') select {100 + i} as c from SupportBean;\n"));
            var compiled = Compile(module, configuration);

            var runtime = EPRuntimeProvider.GetRuntime(
                $"TestCompilerPoolShutdown-{Guid.NewGuid():N}",
                configuration);
            try {
                var deployment = runtime.DeploymentService.Deploy(compiled);
                Assert.That(deployment.Statements.Length, Is.EqualTo(statementCount));

                var received = new Dictionary<string, List<object>>();
                foreach (var statement in deployment.Statements) {
                    var values = new List<object>();
                    received.Add(statement.Name, values);
                    statement.Events += (sender, args) => values.AddRange(args.NewEvents.Select(_ => _.Get("c")));
                }

                runtime.EventService.SendEventBean(new SupportBean("E1", 10), "SupportBean");

                for (var i = 0; i < statementCount; i++) {
                    Assert.That(received[$"s{i}"], Is.EqualTo(new object[] { 100 + i }), $"output of statement s{i}");
                }
            }
            finally {
                runtime.Destroy();
            }
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void TestNoPoolThreadOutlivesTheCompile(bool moduleFails)
        {
            var poolThreads = new List<Thread>();
            CompilerThreadPoolFactory poolFactory = (_, threadFactory) => Executors.NewFixedThreadPool(
                POOL_THREADS,
                threadStart => {
                    var thread = threadFactory.Invoke(threadStart);
                    poolThreads.Add(thread);
                    return thread;
                });

            var container = SupportContainer.CreateContainer();
            container.Register<CompilerThreadPoolFactory>(poolFactory, Lifespan.Singleton);
            var configuration = MakeConfiguration(container, false, POOL_THREADS);

            if (moduleFails) {
                CompileExpectingUnknownProperty(FAILING_MODULE, configuration);
            }
            else {
                Compile(VALID_MODULE, configuration);
            }

            Assert.That(poolThreads, Has.Count.EqualTo(POOL_THREADS), "pool threads created");
            Assert.That(poolThreads.Count(_ => _.IsAlive), Is.Zero, "pool threads still alive");
        }
    }
}
