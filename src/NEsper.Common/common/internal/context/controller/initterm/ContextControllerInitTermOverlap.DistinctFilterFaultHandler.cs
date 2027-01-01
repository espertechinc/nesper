using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.compat.collections;

namespace com.espertech.esper.common.@internal.context.controller.initterm
{
    public partial class ContextControllerInitTermOverlap
    {
        public class DistinctFilterFaultHandler : FilterFaultHandler
        {
            private readonly ContextControllerInitTermWDistinct contextControllerInitTerm;
            private readonly IntSeqKey controllerPath;

            public DistinctFilterFaultHandler(
                ContextControllerInitTermWDistinct contextControllerInitTerm,
                IntSeqKey controllerPath)
            {
                this.contextControllerInitTerm = contextControllerInitTerm;
                this.controllerPath = controllerPath;
            }

            public bool HandleFilterFault(
                EventBean theEvent,
                long version)
            {
                // Handle filter faults such as, for hashed non-preallocated-context, for example:
                // - a) App thread determines event E1 applies to CTX + CP1
                // b) Timer thread destroys CP1
                // c) App thread processes E1 for CTX allocating CP2, processing E1 for CP2
                // d) App thread processes E1 for CP1, filter-faulting and ending up dropping the event for CP1 because of this handler
                //
                // The handler never starts a context partition: the context's own statement matches the event as well, and it alone
                // decides whether the event starts one. This differs from Esper for Java on purpose. There the handler evaluates
                // the event against the context when it does not find the event's key among the last ones used. One event could then
                // start two partitions, when the first of them had ended, and its key was free again, before the second evaluation.
                var aiCreate = contextControllerInitTerm.Realization.AgentInstanceContextCreate;
                var @lock = aiCreate.EpStatementAgentInstanceHandle.StatementAgentInstanceLock;
                
                using (@lock.AcquireWriteLock())
                {
                    var key = contextControllerInitTerm.GetDistinctKey(theEvent);
                    var trigger = contextControllerInitTerm.DistinctLastTriggerEvents.Get(key);

                    // true when the context has already handled this event, or when it no longer remembers the key
                    // false for a filter fault, when the last event of the key is another one
                    return trigger == null || trigger.Equals(theEvent);
                }
            }
        }
    }
}