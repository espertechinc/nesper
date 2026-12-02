using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

using com.espertech.esper.compat.threading.locks;
using com.espertech.esper.compat.threading.threadlocal;

using NUnit.Framework;

namespace com.espertech.esper.common.@internal.epl.table.core
{
    [TestFixture]
    public class TestTableExprEvaluatorContext
    {
        private static IThreadLocalManager MakeThreadLocalManager()
        {
            return new DefaultThreadLocalManager(new FastThreadLocalFactory());
        }

        private static int ThreadLocalIndexOf(TableExprEvaluatorContext context)
        {
            var field = typeof(TableExprEvaluatorContext).GetField(
                "_threadLocal",
                BindingFlags.Instance | BindingFlags.NonPublic);
            var threadLocal = (FastThreadLocal<IDictionary<ILockable, IDisposable>>) field.GetValue(context);
            return threadLocal.InstanceId;
        }

        /// <summary>
        /// Uses a context on the calling thread the way an event does (acquire, then release at the end) and drops
        /// it, as happens when its runtime is destroyed.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference UseAndDropContext(out int index)
        {
            var context = new TableExprEvaluatorContext(MakeThreadLocalManager());
            var tableLock = new SlimReaderWriterLock();
            context.AddAcquiredLock(tableLock.ReadLock);
            context.ReleaseAcquiredLocks();

            index = ThreadLocalIndexOf(context);
            return new WeakReference(context);
        }

        [Test]
        public void TestLocksReleasedWhenThreadLocalIndexIsReclaimed()
        {
            Exception failure = null;
            var reclaimedIndexReused = false;

            // a fresh thread, so that its thread-local table and cache start empty
            var thread = new Thread(
                () => {
                    try {
                        var previous = UseAndDropContext(out var previousIndex);
                        for (var i = 0; i < 20 && previous.IsAlive; i++) {
                            GC.Collect();
                            GC.WaitForPendingFinalizers();
                        }

                        // a context created after the previous one was finalized is given its reclaimed index
                        var context = new TableExprEvaluatorContext(MakeThreadLocalManager());
                        reclaimedIndexReused = !previous.IsAlive && ThreadLocalIndexOf(context) == previousIndex;

                        // an event reads the table, then releases its locks when it completes
                        var tableLock = new SlimReaderWriterLock();
                        context.AddAcquiredLock(tableLock.ReadLock);
                        context.ReleaseAcquiredLocks();

                        // a later event on the same thread writes to the table
                        tableLock.WriteLock.Acquire().Dispose();
                    }
                    catch (Exception ex) {
                        failure = ex;
                    }
                });
            thread.Start();
            thread.Join();

            // other contexts in this process may be finalized at the same time and take the reclaimed index first
            Assume.That(reclaimedIndexReused, Is.True, "the reclaimed thread-local index was not reused");
            Assert.That(failure, Is.Null, "the read lock was not released: " + failure);
        }
    }
}
