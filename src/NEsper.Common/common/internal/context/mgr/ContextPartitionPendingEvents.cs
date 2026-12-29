///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////


using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.context.controller.core;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.common.@internal.filtersvc;
using com.espertech.esper.compat.collections;

namespace com.espertech.esper.common.@internal.context.mgr
{
    /// <summary>
    ///     Delivers events that are pending while the partitions of a context change. An event is pending for a statement
    ///     in a partition once it has matched there and until the statement processes it.
    ///     <para />
    ///     The controller path and the key of a partition together are its "place". A partition that starts again for
    ///     the same key is at the same place. Normally one partition runs at a place; when there are several that are
    ///     new to an event, the event goes to the newest.
    /// </summary>
    public class ContextPartitionPendingEvents
    {
        private readonly ContextManagerRealization _realization;
        private readonly ContextControllerWPendingEvents _controller;

        // What was already done with an event that met a filter fault, by event. Used only under the lock of the
        // context; an entry goes away together with its event.
        private readonly ConditionalWeakTable<EventBean, EventRecord> _records =
            new ConditionalWeakTable<EventBean, EventRecord>();

        // The partitions that an event started, also when it met no filter fault: such a partition can have ended
        // before the fault. Read only when a record is created for the event. Used only under the lock of the context.
        private readonly ConditionalWeakTable<EventBean, PartitionOrigin> _startedBy =
            new ConditionalWeakTable<EventBean, PartitionOrigin>();

        public ContextPartitionPendingEvents(
            ContextManagerRealization realization,
            ContextControllerWPendingEvents controller)
        {
            _realization = realization;
            _controller = controller;
        }

        private AgentInstanceContext AgentInstanceContextCreate => _realization.AgentInstanceContextCreate;

        /// <summary>
        ///     Indicates whether an event may not start a partition, because it already started one for the same path and
        ///     key, or because it was already delivered in one that another event started.
        ///     The caller holds the lock of the context.
        /// </summary>
        /// <param name="theEvent">that would start a partition</param>
        /// <param name="controllerPath">path</param>
        /// <param name="key">of the partition</param>
        /// <returns>true if the event starts no partition</returns>
        public bool IsStartedOrDelivered(
            EventBean theEvent,
            IntSeqKey controllerPath,
            object key)
        {
            if (!_records.TryGetValue(theEvent, out var record)) {
                return false;
            }

            var place = (controllerPath, key);
            return record.Started.Contains(place) || record.Delivered.Contains(place);
        }

        /// <summary>
        ///     Notes that a partition is starting and returns what the handlers of its statements share.
        ///     The caller holds the lock of the context.
        /// </summary>
        /// <param name="controllerPath">path</param>
        /// <param name="partitionKey">as passed when the partition is instantiated</param>
        /// <param name="startEvent">the event that starts the partition</param>
        /// <returns>origin of the partition</returns>
        internal PartitionOrigin PartitionStarting(
            IntSeqKey controllerPath,
            object partitionKey,
            EventBean startEvent)
        {
            var place = (controllerPath, _controller.GetPendingEventKey(partitionKey));
            var origin = new PartitionOrigin(place, startEvent);
            if (startEvent == null) {
                return origin;
            }

            if (_records.TryGetValue(startEvent, out var record)) {
                record.Started.Add(place);
            }
            else if (_startedBy.TryGetValue(startEvent, out var first)) {
                origin.NextOfEvent = first.NextOfEvent;
                first.NextOfEvent = origin;
            }
            else {
                _startedBy.Add(startEvent, origin);
            }

            return origin;
        }

        /// <summary>
        ///     Installs the filter fault handler for a statement of a partition that is starting. This must come before
        ///     the statement adds its first filter: a stale event that finds no handler is evaluated by statement, which
        ///     reaches the other partitions a second time.
        /// </summary>
        /// <param name="agentInstanceContext">statement in the partition, not started yet</param>
        /// <param name="origin">of the partition</param>
        internal void InstallFilterFaultHandler(
            AgentInstanceContext agentInstanceContext,
            PartitionOrigin origin)
        {
            agentInstanceContext.EpStatementAgentInstanceHandle.FilterFaultHandler =
                new PendingEventFilterFaultHandler(this, agentInstanceContext, origin);
        }

        /// <summary>
        ///     Installs the filter fault handler for a statement that is added while the partition is running,
        ///     also before the statement adds its first filter. The other statements of the partition know its origin.
        /// </summary>
        /// <param name="agentInstanceContext">statement in the partition, not started yet</param>
        internal void InstallFilterFaultHandlerLate(AgentInstanceContext agentInstanceContext)
        {
            var cpid = agentInstanceContext.AgentInstanceId;
            foreach (var statement in _realization.ContextManager.Statements.Values) {
                var handler = GetHandler(statement, cpid);
                if (handler != null) {
                    InstallFilterFaultHandler(agentInstanceContext, handler.Origin);
                    return;
                }
            }
        }

        /// <summary>
        ///     Handles a filter fault of the context itself: the event goes to the statements of the partitions that were
        ///     allocated after it was matched, except where it was already served or started the partition.
        ///     The caller holds the lock of the context.
        /// </summary>
        /// <param name="theEvent">event</param>
        /// <param name="version">filter version that the event was matched at</param>
        internal void HandleContextFilterFault(
            EventBean theEvent,
            long version)
        {
            var record = GetOrCreateRecord(theEvent);
            var evaluationContext = new EvaluationContext(AgentInstanceContextCreate);

            // find the targets first, since a listener can start partitions
            var targets = new List<PendingEventFilterFaultHandler>();
            foreach (var statement in _realization.ContextManager.Statements.Values) {
                foreach (var target in GetRunning(statement)) {
                    if (!target.IsNewTo(version)) {
                        continue;
                    }

                    if (target.IsStartedBy(theEvent)) {
                        record.Started.Add(target.Origin.Place);
                    }

                    if (!record.Started.Contains(target.Origin.Place) &&
                        record.Served.TryAdd((target.Handle.StatementId, target.Origin.Place), false)) {
                        targets.Add(target);
                    }
                }
            }

            // a drop-statement takes an event in the first partition only
            var dropped = new HashSet<int>();
            foreach (var target in targets) {
                var statementId = target.Handle.StatementId;
                if (dropped.Contains(statementId)) {
                    // counts as matched, the statement takes the event nowhere else
                    record.Served[(statementId, target.Origin.Place)] = true;
                    continue;
                }

                if (DeliverServed(theEvent, target, record, evaluationContext) && IsDrop(target.Handle)) {
                    dropped.Add(statementId);
                }
            }
        }

        // Returns the record of an event that met a filter fault. A new record takes over the places at which the event
        // already started a partition. The caller holds the lock of the context.
        private EventRecord GetOrCreateRecord(EventBean theEvent)
        {
            if (_records.TryGetValue(theEvent, out var record)) {
                return record;
            }

            record = new EventRecord();
            if (_startedBy.TryGetValue(theEvent, out var first)) {
                for (var origin = first; origin != null; origin = origin.NextOfEvent) {
                    record.Started.Add(origin.Place);
                }

                // from now on the record notes the starts
                _startedBy.Remove(theEvent);
            }

            _records.Add(theEvent, record);
            return record;
        }

        // Hands an event to the statement of an ended partition in the partition that now runs at the same place. The
        // caller holds the lock of the context and no partition lock. Returns true if the statement has had the event
        // at the place.
        private bool HandleEndedPartition(
            EventBean theEvent,
            long version,
            PendingEventFilterFaultHandler ended,
            EvaluationContext evaluationContext)
        {
            var place = ended.Origin.Place;
            var statementId = ended.Handle.StatementId;
            var record = GetOrCreateRecord(theEvent);
            if (record.Started.Contains(place)) {
                return true;
            }

            if (record.Served.TryGetValue((statementId, place), out var matched)) {
                return matched;
            }

            if (!_realization.ContextManager.Statements.TryGetValue(statementId, out var statement)) {
                return false;
            }

            PendingEventFilterFaultHandler running = null;
            foreach (var candidate in GetRunning(statement)) {
                if (candidate.IsNewTo(version) &&
                    candidate.Origin.Place.Equals(place) &&
                    (running == null || candidate.AllocationVersion >= running.AllocationVersion)) {
                    running = candidate;
                }
            }

            if (running == null) {
                return false;
            }

            if (running.IsStartedBy(theEvent)) {
                // the statements were given the event when it started the partition
                record.Started.Add(place);
                return true;
            }

            record.Served.Add((statementId, place), false);
            return DeliverServed(theEvent, running, record, evaluationContext);
        }

        // With prioritized execution the event service gives an event to a drop-statement in the first matched partition
        // only and drops the others. When the event was not delivered there it goes to the next partition that was already
        // running when the event was matched. The caller holds the lock of the context and no partition lock.
        private void HandleDropped(
            EventBean theEvent,
            long version,
            int statementId,
            EvaluationContext evaluationContext)
        {
            if (!_realization.ContextManager.Statements.TryGetValue(statementId, out var statement)) {
                return;
            }

            var matches = new ArrayDeque<FilterHandle>();
            evaluationContext.FilterService.Evaluate(theEvent, matches, statementId, evaluationContext);
            var matched = new HashSet<int>();
            foreach (var match in matches) {
                matched.Add(match.AgentInstanceId);
            }

            foreach (var target in GetRunning(statement)) {
                if (matched.Contains(target.Handle.AgentInstanceId) &&
                    !target.IsNewTo(version) &&
                    Deliver(theEvent, target, null, evaluationContext)) {
                    return;
                }
            }
        }

        private bool DeliverServed(
            EventBean theEvent,
            PendingEventFilterFaultHandler target,
            EventRecord record,
            EvaluationContext evaluationContext)
        {
            var place = target.Origin.Place;
            return Deliver(
                theEvent,
                target,
                () => {
                    record.Served[(target.Handle.StatementId, place)] = true;
                    record.Delivered.Add(place);
                },
                evaluationContext);
        }

        // Delivers to a partition other than the one that the event service is processing. The caller holds the lock
        // of the context and no partition lock. An exception is given to the exception handler for the target, so that a
        // failing statement does not stop the others.
        private static bool Deliver(
            EventBean theEvent,
            PendingEventFilterFaultHandler target,
            Action onMatched,
            EvaluationContext evaluationContext)
        {
            var handle = target.Handle;
            var partitionLock = handle.StatementAgentInstanceLock;
            while (true) {
                var filterVersion = handle.StatementFilterVersion.StmtFilterVersion;
                var callbacks = target.EvaluateOwnFilters(theEvent, evaluationContext);

                partitionLock.EnterWriteLock();
                try {
                    if (handle.IsDestroyed) {
                        return false;
                    }

                    if (handle.StatementFilterVersion.StmtFilterVersion != filterVersion) {
                        continue;
                    }

                    if (callbacks.IsEmpty()) {
                        return false;
                    }

                    onMatched?.Invoke();
                    target.Process(theEvent, callbacks);
                    return true;
                }
                catch (Exception ex) {
                    target.AgentInstanceContext.ExceptionHandlingService.HandleException(
                        ex,
                        handle,
                        ExceptionHandlerExceptionType.PROCESS,
                        theEvent);
                    return true;
                }
                finally {
                    if (handle.HasTableAccess) {
                        target.AgentInstanceContext.TableExprEvaluatorContext.ReleaseAcquiredLocks();
                    }

                    partitionLock.ReleaseWriteLock();
                }
            }
        }

        // The running partitions of a statement in the order of their ids. This does not create an instance where the
        // statement has none.
        private IList<PendingEventFilterFaultHandler> GetRunning(ContextControllerStatementDesc statement)
        {
            var running = new List<PendingEventFilterFaultHandler>();
            foreach (var cpid in _realization.ContextManager.ContextPartitionIdService.Ids) {
                var handler = GetHandler(statement, cpid);
                if (handler != null) {
                    running.Add(handler);
                }
            }

            running.Sort((a, b) => a.Handle.AgentInstanceId.CompareTo(b.Handle.AgentInstanceId));
            return running;
        }

        private static PendingEventFilterFaultHandler GetHandler(
            ContextControllerStatementDesc statement,
            int cpid)
        {
            var holder = statement.Lightweight.StatementContext.StatementCPCacheService.StatementResourceService
                .GetPartitioned(cpid);
            return holder?.AgentInstanceContext.EpStatementAgentInstanceHandle.FilterFaultHandler as
                PendingEventFilterFaultHandler;
        }

        private bool IsDrop(EPStatementAgentInstanceHandle handle)
        {
            return handle.IsPreemptive &&
                   AgentInstanceContextCreate.RuntimeSettingsService.ConfigurationRuntime.Execution.IsPrioritized;
        }

        /// <summary>
        ///     Where and by which event a partition was started. The statements of the partition share it.
        /// </summary>
        internal class PartitionOrigin
        {
            public PartitionOrigin(
                (IntSeqKey, object) place,
                EventBean startEvent)
            {
                Place = place;
                StartEvent = startEvent;
            }

            /// <summary>Controller path and key.</summary>
            public (IntSeqKey, object) Place { get; }

            public EventBean StartEvent { get; }

            /// <summary>
            ///     Another partition that the same event started, or null. Used only under the lock of the context.
            /// </summary>
            public PartitionOrigin NextOfEvent { get; set; }
        }

        /// <summary>
        ///     What was done with an event that met a filter fault. It holds across the filter versions that the event is
        ///     evaluated at.
        /// </summary>
        private class EventRecord
        {
            /// <summary>
            ///     Statement id and place: the event was evaluated for the statement in a partition that is new to the
            ///     event. The value tells whether it matched.
            /// </summary>
            public IDictionary<(int, (IntSeqKey, object)), bool> Served { get; } =
                new Dictionary<(int, (IntSeqKey, object)), bool>();

            /// <summary>Places at which the event matched in a partition that another event started.</summary>
            public ISet<(IntSeqKey, object)> Delivered { get; } = new HashSet<(IntSeqKey, object)>();

            /// <summary>Places at which the event started a partition.</summary>
            public ISet<(IntSeqKey, object)> Started { get; } = new HashSet<(IntSeqKey, object)>();
        }

        /// <summary>
        ///     Handles an event that matched a statement in a partition whose filters changed, or that ended, before
        ///     the statement processed the event.
        ///     <para />
        ///     This differs from Esper for Java on purpose. Esper for Java does not deliver such an event to the statement.
        ///     Here the event goes to the partition that is running for the same key, because a change of filters
        ///     must not lose events.
        ///     <para />
        ///     There is one handler for each statement and partition, and it serves only that statement at its own place.
        ///     It always reports the event as handled: the evaluation by statement that would follow otherwise reaches
        ///     every partition of the statement, once for each partition that is stale.
        /// </summary>
        private class PendingEventFilterFaultHandler : FilterFaultHandler
        {
            private readonly ContextPartitionPendingEvents _parent;
            private readonly FilterService _allocationFilterService;

            public PendingEventFilterFaultHandler(
                ContextPartitionPendingEvents parent,
                AgentInstanceContext agentInstanceContext,
                PartitionOrigin origin)
            {
                _parent = parent;
                _allocationFilterService = agentInstanceContext.FilterService;
                AgentInstanceContext = agentInstanceContext;
                Origin = origin;
            }

            public AgentInstanceContext AgentInstanceContext { get; }

            public PartitionOrigin Origin { get; }

            public EPStatementAgentInstanceHandle Handle => AgentInstanceContext.EpStatementAgentInstanceHandle;

            public long AllocationVersion => AgentInstanceContext.FilterVersionAfterAllocation;

            /// <summary>
            ///     Indicates whether the partition was allocated after an event was matched. Filter versions compare
            ///     only within the filter service that the partition was allocated in.
            /// </summary>
            public bool IsNewTo(long version)
            {
                return AllocationVersion >= version &&
                       ReferenceEquals(_allocationFilterService, AgentInstanceContext.FilterService);
            }

            public bool IsStartedBy(EventBean theEvent)
            {
                return ReferenceEquals(Origin.StartEvent, theEvent);
            }

            public bool HandleFilterFault(
                EventBean theEvent,
                long version)
            {
                // The caller holds the lock of the partition, and the statement has not touched the event yet. A
                // thread that ends a partition holds the lock of the context, and possibly of the filter service,
                // while it waits for the partition. Therefore wait for either of them only without the partition.
                var handle = Handle;
                var partitionLock = handle.StatementAgentInstanceLock;
                var evaluationContext = new EvaluationContext(_parent.AgentInstanceContextCreate);
                var ended = true;

                while (!handle.IsDestroyed) {
                    var filterVersion = handle.StatementFilterVersion.StmtFilterVersion;
                    ArrayDeque<FilterHandleCallback> callbacks;
                    partitionLock.ReleaseWriteLock();
                    try {
                        callbacks = EvaluateOwnFilters(theEvent, evaluationContext);
                    }
                    finally {
                        partitionLock.EnterWriteLock();
                    }

                    // when the filters changed in the meantime then the matches are out of date again
                    if (!handle.IsDestroyed && handle.StatementFilterVersion.StmtFilterVersion == filterVersion) {
                        if (!callbacks.IsEmpty()) {
                            Process(theEvent, callbacks);
                            return true;
                        }

                        ended = false;
                        break;
                    }
                }

                var isDrop = _parent.IsDrop(handle);
                if (!ended && !isDrop) {
                    return true;
                }

                partitionLock.ReleaseWriteLock();
                try {
                    var contextLock = _parent.AgentInstanceContextCreate.EpStatementAgentInstanceHandle
                        .StatementAgentInstanceLock;
                    using (contextLock.AcquireWriteLock()) {
                        var hadEvent = ended &&
                                       _parent.HandleEndedPartition(theEvent, version, this, evaluationContext);
                        if (isDrop && !hadEvent) {
                            _parent.HandleDropped(theEvent, version, handle.StatementId, evaluationContext);
                        }
                    }
                }
                finally {
                    partitionLock.EnterWriteLock();
                }

                return true;
            }

            /// <summary>
            ///     Evaluates the event and returns only what matches in this very partition.
            /// </summary>
            public ArrayDeque<FilterHandleCallback> EvaluateOwnFilters(
                EventBean theEvent,
                EvaluationContext evaluationContext)
            {
                var matches = new ArrayDeque<FilterHandle>();
                AgentInstanceContext.FilterService.Evaluate(
                    theEvent,
                    matches,
                    Handle.StatementId,
                    evaluationContext);

                var callbacks = new ArrayDeque<FilterHandleCallback>();
                foreach (var match in matches) {
                    var callback = (EPStatementHandleCallbackFilter)match;
                    if (ReferenceEquals(callback.AgentInstanceHandle, Handle)) {
                        callbacks.Add(callback.FilterCallback);
                    }
                }

                return callbacks;
            }

            /// <summary>
            ///     Processes current matches as the event service does. The caller holds the lock of the partition.
            /// </summary>
            public void Process(
                EventBean theEvent,
                ArrayDeque<FilterHandleCallback> callbacks)
            {
                if (Handle.HasVariables) {
                    // the thread has waited, use the current variable values
                    AgentInstanceContext.VariableManagementService.SetLocalVersion();
                }

                if (callbacks.Count == 1) {
                    callbacks.First.MatchFound(theEvent, null);
                }
                else {
                    Handle.MultiMatchHandler.Handle(callbacks, theEvent);
                }

                Handle.InternalDispatch();
            }
        }

        /// <summary>
        ///     Stands in for the context of the create-context statement while one event is evaluated by one thread.
        ///     It holds the constant that the filter index for "regexp" and "like" sets for the expression that it
        ///     evaluates next, without which such a filter does not match.
        /// </summary>
        private class EvaluationContext : AgentInstanceContext
        {
            public EvaluationContext(AgentInstanceContext aiCreate) : base(
                aiCreate.StatementContext,
                aiCreate.EpStatementAgentInstanceHandle,
                aiCreate.AgentInstanceFilterProxy,
                null,
                aiCreate.AuditProvider,
                aiCreate.InstrumentationProvider)
            {
            }

            public override object FilterReboolConstant { get; set; }
        }
    }
} // end of namespace
