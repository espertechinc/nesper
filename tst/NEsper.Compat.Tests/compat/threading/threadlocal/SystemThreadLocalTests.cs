using System;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading;

using NUnit.Framework;

namespace com.espertech.esper.compat.threading.threadlocal
{
    [TestFixture]
    public class SystemThreadLocalTests
    {
        private class Box
        {
        }

        [Test]
        public void EachThreadSeesOnlyItsOwnValue()
        {
            var firstCalls = 0;
            var secondCalls = 0;
            var first = new SystemThreadLocal<Box>(
                () => {
                    Interlocked.Increment(ref firstCalls);
                    return new Box();
                });
            var second = new SystemThreadLocal<Box>(
                () => {
                    Interlocked.Increment(ref secondCalls);
                    return new Box();
                });

            using var one = new Worker();
            using var two = new Worker();

            void AssertUnset()
            {
                Assert.That(first.Value, Is.Null);
                Assert.That(second.Value, Is.Null);
            }

            one.Run(AssertUnset);
            two.Run(AssertUnset);
            Assert.That(firstCalls, Is.EqualTo(0), "reading the value called the factory");

            Box createdByOne = null;
            one.Run(
                () => {
                    createdByOne = first.GetOrCreate();
                    Assert.That(createdByOne, Is.Not.Null);
                    Assert.That(first.GetOrCreate(), Is.SameAs(createdByOne));
                    Assert.That(first.Value, Is.SameAs(createdByOne));
                    Assert.That(second.Value, Is.Null, "the other instance changed");
                });
            Assert.That(firstCalls, Is.EqualTo(1));

            Box createdByTwo = null;
            two.Run(
                () => {
                    Assert.That(first.Value, Is.Null, "a value of the other thread is visible");
                    createdByTwo = first.GetOrCreate();
                    Assert.That(createdByTwo, Is.Not.SameAs(createdByOne));
                    Assert.That(first.GetOrCreate(), Is.SameAs(createdByTwo));
                });
            Assert.That(firstCalls, Is.EqualTo(2));

            var setByOne = new Box();
            var setByTwo = new Box();
            one.Run(
                () => {
                    first.Value = setByOne;
                    Assert.That(first.Value, Is.SameAs(setByOne));
                    Assert.That(first.GetOrCreate(), Is.SameAs(setByOne));
                });
            two.Run(
                () => {
                    Assert.That(first.Value, Is.SameAs(createdByTwo), "the other thread's set is visible");
                    first.Value = setByTwo;
                    Assert.That(first.Value, Is.SameAs(setByTwo));
                    Assert.That(second.Value, Is.Null, "the other instance changed");
                });
            Assert.That(firstCalls, Is.EqualTo(2));

            one.Run(
                () => {
                    Assert.That(first.Value, Is.SameAs(setByOne), "the other thread's set is visible");
                    first.Remove();
                    Assert.That(first.Value, Is.Null);

                    var recreated = first.GetOrCreate();
                    Assert.That(recreated, Is.Not.Null);
                    Assert.That(recreated, Is.Not.SameAs(setByOne));
                    Assert.That(recreated, Is.Not.SameAs(createdByOne));
                    Assert.That(first.GetOrCreate(), Is.SameAs(recreated));
                    Assert.That(second.Value, Is.Null, "the other instance changed");
                });
            two.Run(() => Assert.That(first.Value, Is.SameAs(setByTwo), "the other thread's remove is visible"));

            Assert.That(firstCalls, Is.EqualTo(3));
            Assert.That(secondCalls, Is.EqualTo(0));
        }

        /// <summary>
        /// One thread that stays alive and runs what it is given, so that steps on two threads can be ordered.
        /// </summary>
        private sealed class Worker : IDisposable
        {
            private readonly BlockingCollection<Action> _actions = new BlockingCollection<Action>();
            private readonly Thread _thread;

            public Worker()
            {
                _thread = new Thread(
                    () => {
                        foreach (var action in _actions.GetConsumingEnumerable()) {
                            action();
                        }
                    }) {
                    IsBackground = true
                };
                _thread.Start();
            }

            /// <summary>
            /// Runs the action on the worker's thread and waits for it; what it throws is thrown here.
            /// </summary>
            public void Run(Action action)
            {
                var done = new ManualResetEventSlim();
                ExceptionDispatchInfo failure = null;
                _actions.Add(
                    () => {
                        try {
                            action();
                        }
                        catch (Exception e) {
                            failure = ExceptionDispatchInfo.Capture(e);
                        }
                        finally {
                            done.Set();
                        }
                    });

                Assert.That(done.Wait(TimeSpan.FromSeconds(30)), Is.True, "the worker thread hangs");
                failure?.Throw();
            }

            public void Dispose()
            {
                _actions.CompleteAdding();
                _thread.Join(TimeSpan.FromSeconds(30));
            }
        }
    }
}
