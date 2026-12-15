using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;

using com.espertech.esper.common.client.configuration;
using com.espertech.esper.compat.magic;
using com.espertech.esper.compiler.client;
using com.espertech.esper.runtime.client;

using NUnit.Framework;

namespace com.espertech.esper.runtime.compiler
{
    /// <summary>
    /// Map events whose mapped property holds a typed, string-keyed dictionary, sent from several threads and
    /// while the type caches are busy.
    /// </summary>
    [TestFixture]
    public class TestMagicCacheEvents : AbstractRuntimeTest
    {
        private const string EVENT_TYPE = "MapEvent";
        private const int THREADS = 8;
        private const int EVENTS_PER_THREAD = 1000;
        private const int NEW_TYPES_PER_THREAD = 50;

        /// <summary>
        /// Exists only so that a wrong build fails instead of hanging.
        /// </summary>
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

        private static readonly TimeSpan SendLimit = TimeSpan.FromSeconds(120);

        private EPRuntime _runtime;
        private Configuration _configuration;

        [SetUp]
        public void SetUp()
        {
            _configuration = new Configuration(Container);
            _configuration.Common.AddEventType(
                EVENT_TYPE,
                new Dictionary<string, object> {
                    { "Symbol", typeof(string) },
                    { "Props", typeof(IDictionary<string, object>) }
                });
            _runtime = EPRuntimeProvider.GetRuntime($"TestMagicCacheEvents-{Guid.NewGuid():N}", _configuration);
        }

        [TearDown]
        public void TearDown()
        {
            _runtime?.Destroy();
        }

        [Test]
        public void TypedMapEventIsDeliveredWhileAnotherCacheEntryIsBeingBuilt()
        {
            var received = Listen($"@name('s0') select Props('k') as p from {EVENT_TYPE}");

            Send("S0", new Dictionary<string, string> { { "k", "first" } });
            Assert.That(received[0], Is.EqualTo(new object[] { "first" }));

            var reached = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var probe = new PausingType(
                typeof(NeverCached),
                () => {
                    reached.Set();
                    release.Wait(TimeSpan.FromSeconds(60));
                });

            Exception sendError = null;
            var builder = Start(() => MagicMarker.SingletonInstance.GetStringDictionaryFactory(probe), _ => { });
            Thread sender = null;
            try {
                Assert.That(reached.Wait(Limit), Is.True, "the other thread did not reach its pause point");

                sender = Start(
                    () => Send("S0", new Dictionary<string, string> { { "k", "second" } }),
                    e => sendError = e);

                Assert.That(
                    sender.Join(Limit),
                    Is.True,
                    "the event was not delivered while another thread was building a cache entry");
                Assert.That(sendError, Is.Null);
                Assert.That(received[0], Is.EqualTo(new object[] { "first", "second" }));
            }
            finally {
                release.Set();
                builder.Join(Limit);
                sender?.Join(Limit);
            }
        }

        [Test]
        public void TypedMapEventsFromManyThreadsKeepTheirValues()
        {
            var received = ListenPerThread();
            Send("S0", new Dictionary<string, string> { { "k", "warm-up" } });
            received[0].Clear();

            var events = new IDictionary<string, string>[THREADS][];
            for (var thread = 0; thread < THREADS; thread++) {
                events[thread] = Enumerable.Range(0, EVENTS_PER_THREAD)
                    .Select(i => (IDictionary<string, string>) new Dictionary<string, string> { { "k", $"v-{thread}-{i}" } })
                    .ToArray();
            }

            var errors = SendTogether(
                thread => {
                    foreach (var props in events[thread]) {
                        Send("S" + thread, props);
                    }
                });

            Assert.That(errors, Is.Empty);
            for (var thread = 0; thread < THREADS; thread++) {
                var expected = events[thread].Select(props => (object) props["k"]).ToArray();
                Assert.That(received[thread], Is.EqualTo(expected));
            }
        }

        [Test]
        public void NewDictionaryTypesFromManyThreadsAreDelivered()
        {
            var received = ListenPerThread();
            var module = AssemblyBuilder
                .DefineDynamicAssembly(new AssemblyName("MagicCacheEventTypes"), AssemblyBuilderAccess.Run)
                .DefineDynamicModule("MagicCacheEventTypes");

            var props = new object[THREADS][];
            var values = new object[THREADS][];
            for (var thread = 0; thread < THREADS; thread++) {
                props[thread] = new object[NEW_TYPES_PER_THREAD];
                values[thread] = new object[NEW_TYPES_PER_THREAD];
                for (var i = 0; i < NEW_TYPES_PER_THREAD; i++) {
                    var valueType = module
                        .DefineType($"Value_{thread}_{i}", TypeAttributes.Public)
                        .CreateType();
                    var dictionaryType = typeof(Dictionary<,>).MakeGenericType(typeof(string), valueType);
                    var dictionary = (System.Collections.IDictionary) Activator.CreateInstance(dictionaryType);
                    values[thread][i] = Activator.CreateInstance(valueType);
                    dictionary.Add("k", values[thread][i]);
                    props[thread][i] = dictionary;
                }
            }

            var errors = SendTogether(
                thread => {
                    foreach (var value in props[thread]) {
                        Send("S" + thread, value);
                    }
                });

            Assert.That(errors, Is.Empty);
            for (var thread = 0; thread < THREADS; thread++) {
                Assert.That(received[thread], Has.Count.EqualTo(NEW_TYPES_PER_THREAD));
                for (var i = 0; i < NEW_TYPES_PER_THREAD; i++) {
                    Assert.That(received[thread][i], Is.SameAs(values[thread][i]));
                }
            }
        }

        private void Send(
            string symbol,
            object props)
        {
            _runtime.EventService.SendEventMap(
                new Dictionary<string, object> {
                    { "Symbol", symbol },
                    { "Props", props }
                },
                EVENT_TYPE);
        }

        /// <summary>
        /// Deploys the statements and returns, for each in turn, the values of "p" its listener receives.
        /// </summary>
        private IList<List<object>> Listen(params string[] statements)
        {
            var epl = string.Join(";\n", statements) + ";\n";
            var compiled = EPCompilerProvider.Compiler.Compile(epl, new CompilerArguments(_configuration));
            var deployment = _runtime.DeploymentService.Deploy(compiled);

            var received = new List<List<object>>();
            for (var i = 0; i < statements.Length; i++) {
                var values = new List<object>();
                var name = "s" + i;
                deployment.Statements.Single(s => s.Name == name).Events += (sender, args) => {
                    lock (values) {
                        foreach (var newEvent in args.NewEvents) {
                            values.Add(newEvent.Get("p"));
                        }
                    }
                };
                received.Add(values);
            }

            return received;
        }

        private IList<List<object>> ListenPerThread()
        {
            return Listen(
                Enumerable.Range(0, THREADS)
                    .Select(t => $"@name('s{t}') select Props('k') as p from {EVENT_TYPE}(Symbol='S{t}')")
                    .ToArray());
        }

        private static Thread Start(
            Action action,
            Action<Exception> onError)
        {
            var thread = new Thread(
                () => {
                    try {
                        action();
                    }
                    catch (Exception e) {
                        onError(e);
                    }
                }) {
                IsBackground = true
            };
            thread.Start();
            return thread;
        }

        /// <summary>
        /// Runs the sends on one thread each, released together, and returns what they threw.
        /// </summary>
        private static IList<Exception> SendTogether(Action<int> send)
        {
            var errors = new List<Exception>();
            var barrier = new Barrier(THREADS);
            var threads = new Thread[THREADS];
            for (var i = 0; i < THREADS; i++) {
                var index = i;
                threads[i] = Start(
                    () => {
                        barrier.SignalAndWait(Limit);
                        send(index);
                    },
                    e => {
                        lock (errors) {
                            errors.Add(e);
                        }
                    });
            }

            foreach (var thread in threads) {
                Assert.That(thread.Join(SendLimit), Is.True, "a sending thread did not finish");
            }

            return errors;
        }

        /// <summary>
        /// Stands for a type only the pausing key has asked about.
        /// </summary>
        private class NeverCached
        {
        }

        /// <summary>
        /// A type key that runs a hook when a cache entry is built for it, as its interfaces are read.
        /// </summary>
        private class PausingType : TypeDelegator
        {
            private readonly Action _onGetInterfaces;

            public PausingType(
                Type underlying,
                Action onGetInterfaces) : base(underlying)
            {
                _onGetInterfaces = onGetInterfaces;
            }

            public override Type[] GetInterfaces()
            {
                _onGetInterfaces.Invoke();
                return base.GetInterfaces();
            }
        }
    }
}
