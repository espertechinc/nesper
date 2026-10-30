using System.Threading;

using com.espertech.esper.compat.threading.threadlocal;

using NUnit.Framework;

namespace com.espertech.esper.compat.threading
{
    [TestFixture]
    public class FastThreadLocalTests
    {
        // a type of its own, so that the per-type static index table is not shared with other tests
        private class ReclaimedSlotValue
        {
        }

        [Test]
        public void ReclaimedIndex_DoesNotReturnPreviousInstanceValue()
        {
            object previousValue = null;
            object currentValue = null;
            object currentValueByProperty = null;

            // a fresh thread, so that its thread-static table starts empty
            var thread = new Thread(
                () => {
                    var previous = new FastThreadLocal<ReclaimedSlotValue>(() => new ReclaimedSlotValue());
                    previousValue = previous.GetOrCreate();

                    // what the finalizer does when the owning runtime is collected: the index is reclaimed
                    previous.Dispose();

                    var current = new FastThreadLocal<ReclaimedSlotValue>(() => new ReclaimedSlotValue());
                    Assert.That(current.InstanceId, Is.EqualTo(previous.InstanceId), "index was not reclaimed");

                    currentValue = current.GetOrCreate();
                    currentValueByProperty = current.Value;
                });
            thread.Start();
            thread.Join();

            Assert.That(currentValue, Is.Not.SameAs(previousValue), "GetOrCreate returned the disposed instance's value");
            Assert.That(currentValueByProperty, Is.SameAs(currentValue), "Value and GetOrCreate disagree");
        }

        [Test]
        public void Remove_GetOrCreateDoesNotReturnRemovedValue()
        {
            var threadLocal = new FastThreadLocal<object>(() => new object());
            var removed = threadLocal.GetOrCreate();

            threadLocal.Remove();

            Assert.That(threadLocal.Value, Is.Null);
            Assert.That(threadLocal.GetOrCreate(), Is.Not.SameAs(removed));
        }

        [Test]
        public void ValueSetter_GetOrCreateReturnsAssignedValue()
        {
            var threadLocal = new FastThreadLocal<object>(() => new object());
            threadLocal.GetOrCreate();

            var assigned = new object();
            threadLocal.Value = assigned;

            Assert.That(threadLocal.GetOrCreate(), Is.SameAs(assigned));
        }
    }
}
