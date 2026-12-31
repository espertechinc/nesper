///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;
using System.Runtime.CompilerServices;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.context.controller.condition;
using com.espertech.esper.common.@internal.context.mgr;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.common.@internal.filtersvc;
using com.espertech.esper.compat.collections;

using static com.espertech.esper.common.@internal.context.controller.initterm.ContextControllerInitTermUtil;

namespace com.espertech.esper.common.@internal.context.controller.initterm
{
    public class ContextControllerInitTermNonOverlap : ContextControllerInitTermBase
    {
        // What was already done with an event that met a filter fault, by event. Used only under the lock of the
        // context; an entry goes away together with its event.
        private readonly ConditionalWeakTable<EventBean, FaultedEventRecord> _faultedEvents =
            new ConditionalWeakTable<EventBean, FaultedEventRecord>();

        public ContextControllerInitTermNonOverlap(
            ContextControllerInitTermFactory factory,
            ContextManagerRealization realization) : base(factory, realization)
        {
        }

        public override void Activate(
            IntSeqKey path,
            object[] parentPartitionKeys,
            EventBean optionalTriggeringEvent,
            IDictionary<string, object> optionalTriggeringPattern)
        {
            initTermSvc.MgmtCreate(path, parentPartitionKeys);

            var startCondition = ContextControllerConditionFactory.GetEndpoint(
                path,
                parentPartitionKeys,
                _factory.initTermSpec.StartCondition,
                this,
                this);
            var currentlyRunning = DetermineCurrentlyRunning(startCondition, this);

            if (!currentlyRunning) {
                initTermSvc.MgmtUpdSetStartCondition(path, startCondition);
                var isTriggeringEventMatchesFilter = startCondition.Activate(
                    optionalTriggeringEvent,
                    null,
                    optionalTriggeringPattern);
                if (isTriggeringEventMatchesFilter) {
                    RangeNotificationStart(path, optionalTriggeringEvent, null, null, null);
                }
            }
            else {
                InstantiateAndActivateEndCondition(
                    path,
                    optionalTriggeringEvent,
                    optionalTriggeringPattern,
                    optionalTriggeringPattern,
                    startCondition);
            }
        }

        public override void RangeNotification(
            IntSeqKey conditionPath,
            ContextControllerConditionNonHA originCondition,
            EventBean optionalTriggeringEvent,
            IDictionary<string, object> optionalTriggeringPattern,
            EventBean optionalTriggeringEventPattern,
            IDictionary<string, object> optionalPatternForInclusiveEval,
            IDictionary<string, object> terminationProperties)
        {
            var endConditionNotification = originCondition.Descriptor != _factory.InitTermSpec.StartCondition;
            if (endConditionNotification) {
                RangeNotificationEnd(
                    conditionPath,
                    originCondition,
                    optionalTriggeringEvent,
                    optionalTriggeringPattern,
                    optionalTriggeringEventPattern,
                    terminationProperties);
            }
            else {
                if (optionalTriggeringEvent != null &&
                    _faultedEvents.TryGetValue(optionalTriggeringEvent, out var record) &&
                    record.IsStartedOrDelivered(conditionPath)) {
                    // the event has had its partition here, the start condition keeps waiting for another event
                    return;
                }

                RangeNotificationStart(
                    conditionPath,
                    optionalTriggeringEvent,
                    optionalTriggeringPattern,
                    optionalTriggeringEventPattern,
                    optionalPatternForInclusiveEval);
            }
        }

        private void RangeNotificationStart(
            IntSeqKey controllerPath,
            EventBean optionalTriggeringEvent,
            IDictionary<string, object> optionalTriggeringPattern,
            EventBean optionalTriggeringEventPattern,
            IDictionary<string, object> optionalPatternForInclusiveEval)
        {
            if (optionalTriggeringEvent != null &&
                _faultedEvents.TryGetValue(optionalTriggeringEvent, out var record)) {
                record.Started.Add(controllerPath);
            }

            var startCondition = initTermSvc.MgmtUpdClearStartCondition(controllerPath);
            if (startCondition.IsRunning) {
                startCondition.Deactivate();
            }

            InstantiateAndActivateEndCondition(
                controllerPath,
                optionalTriggeringEvent,
                optionalTriggeringPattern,
                optionalPatternForInclusiveEval,
                startCondition);
        }

        private void RangeNotificationEnd(
            IntSeqKey conditionPath,
            ContextControllerConditionNonHA endCondition,
            EventBean optionalTriggeringEvent,
            IDictionary<string, object> optionalTriggeringPattern,
            EventBean optionalTriggeringEventPattern,
            IDictionary<string, object> terminationProperties)
        {
            var instance = initTermSvc.EndDelete(conditionPath);
            if (instance != null &&
                optionalTriggeringEvent != null &&
                ReferenceEquals(instance.PartitionKey.TriggeringEvent, optionalTriggeringEvent) &&
                _faultedEvents.TryGetValue(optionalTriggeringEvent, out var record) &&
                record.Started.Contains(conditionPath.RemoveFromEnd())) {
                // the event started this very partition after a filter fault and does not end it as well
                initTermSvc.EndCreate(
                    conditionPath,
                    instance.SubpathIdOrCPId,
                    instance.TerminationCondition,
                    instance.PartitionKey);
                return;
            }

            if (endCondition.IsRunning) {
                endCondition.Deactivate();
            }

            if (instance == null) {
                return;
            }

            // start "@now" we maintain the locks
            var startNow = _factory.InitTermSpec.StartCondition is ContextConditionDescriptorImmediate;
            IList<AgentInstance> agentInstancesLocksHeld = null;
            if (startNow) {
                realization.AgentInstanceContextCreate.FilterService.AcquireWriteLock();
                agentInstancesLocksHeld = new List<AgentInstance>(2);
            }

            realization.ContextPartitionTerminate(
                conditionPath.RemoveFromEnd(),
                instance.SubpathIdOrCPId,
                this,
                terminationProperties,
                startNow,
                agentInstancesLocksHeld);

            try {
                var controllerPath = conditionPath.RemoveFromEnd();
                var partitionKeys = initTermSvc.MgmtGetParentPartitionKeys(controllerPath);

                var startDesc = _factory.initTermSpec.StartCondition;
                var startCondition = ContextControllerConditionFactory.GetEndpoint(
                    controllerPath,
                    partitionKeys,
                    startDesc,
                    this,
                    this);
                if (!startCondition.IsImmediate) {
                    startCondition.Activate(optionalTriggeringEvent, null, optionalTriggeringPattern);
                    initTermSvc.MgmtUpdSetStartCondition(controllerPath, startCondition);
                }
                else {
                    // we do not forward triggering events of termination
                    InstantiateAndActivateEndCondition(controllerPath, null, null, null, startCondition);
                }
            }
            finally {
                if (agentInstancesLocksHeld != null) {
                    foreach (var agentInstance in agentInstancesLocksHeld) {
                        agentInstance.AgentInstanceContext.EpStatementAgentInstanceHandle.StatementFilterVersion
                            .StmtFilterVersion = long.MaxValue;
                        if (agentInstance.AgentInstanceContext.StatementContext.EpStatementHandle.HasTableAccess) {
                            agentInstance.AgentInstanceContext.TableExprEvaluatorContext.ReleaseAcquiredLocks();
                        }

                        agentInstance.AgentInstanceContext.AgentInstanceLock.ReleaseWriteLock();
                    }
                }

                if (startNow) {
                    realization.AgentInstanceContextCreate.FilterService.ReleaseWriteLock();
                }
            }
        }

        /// <summary>
        ///     Indicates whether this controller creates the partitions of the statements and starts them on an event.
        /// </summary>
        internal bool IsLeafStartingOnEvent =>
            _factory.FactoryEnv.IsLeaf && _factory.InitTermSpec.StartCondition is ContextConditionDescriptorFilter;

        /// <summary>
        ///     Installs the filter fault handler for a statement of a partition that is starting.
        /// </summary>
        internal void InstallFilterFaultHandler(
            AgentInstance agentInstance,
            IntSeqKey controllerPath,
            EventBean startEvent)
        {
            if (!IsLeafStartingOnEvent) {
                return;
            }

            var agentInstanceContext = agentInstance.AgentInstanceContext;
            agentInstanceContext.EpStatementAgentInstanceHandle.FilterFaultHandler =
                new NonOverlapWFilterStartFilterFaultHandler(
                    this,
                    agentInstanceContext,
                    controllerPath,
                    startEvent);
        }

        /// <summary>
        ///     Installs the filter fault handler for a statement that was added while the partition was running.
        /// </summary>
        internal void InstallFilterFaultHandlerLate(AgentInstance agentInstance)
        {
            if (!IsLeafStartingOnEvent) {
                return;
            }

            var agentInstanceContext = agentInstance.AgentInstanceContext;
            foreach (var statement in realization.ContextManager.Statements) {
                var other = GetPartitioned(statement.Value, agentInstanceContext.AgentInstanceId);
                if (other?.EpStatementAgentInstanceHandle.FilterFaultHandler is
                    NonOverlapWFilterStartFilterFaultHandler handler) {
                    InstallFilterFaultHandler(agentInstance, handler.ControllerPath, handler.StartEvent);
                    return;
                }
            }
        }

        /// <summary>
        ///     Handles a filter fault of the context itself: the event goes to the partitions that were allocated
        ///     after it was matched, except where it was already served. The caller holds the lock of the context.
        /// </summary>
        internal void HandleContextFilterFault(
            EventBean theEvent,
            long version)
        {
            var record = GetRecord(theEvent, version);
            var evaluationContext = new EvaluationContext(realization.AgentInstanceContextCreate);

            foreach (var cpid in realization.ContextManager.ContextPartitionIdService.Ids) {
                IntSeqKey path = null;
                IList<AgentInstance> pending = new List<AgentInstance>(2);
                foreach (var statement in realization.ContextManager.Statements) {
                    var agentInstanceContext = GetPartitioned(statement.Value, cpid);
                    if (!(agentInstanceContext?.EpStatementAgentInstanceHandle.FilterFaultHandler is
                            NonOverlapWFilterStartFilterFaultHandler handler)) {
                        continue;
                    }

                    path = handler.ControllerPath;
                    if (ReferenceEquals(handler.StartEvent, theEvent)) {
                        record.Started.Add(path);
                    }

                    if (record.Started.Contains(path)) {
                        break;
                    }

                    // filter versions compare only within the filter service that the partition was allocated in
                    if (agentInstanceContext.FilterVersionAfterAllocation >= version &&
                        handler.IsInAllocationFilterService &&
                        record.Served.Add((agentInstanceContext.StatementId, path))) {
                        pending.Add(new AgentInstance(null, agentInstanceContext, null));
                    }
                }

                if (!pending.IsEmpty()) {
                    Deliver(theEvent, pending, path, record, evaluationContext);
                }
            }
        }

        // Hands an event to the statement of an ended partition in the partition that is running now. The caller
        // holds no partition lock.
        private void HandleEndedPartition(
            EventBean theEvent,
            long version,
            int statementId,
            IntSeqKey controllerPath)
        {
            var aiCreate = realization.AgentInstanceContextCreate;
            using (aiCreate.EpStatementAgentInstanceHandle.StatementAgentInstanceLock.AcquireWriteLock()) {
                var evaluationContext = new EvaluationContext(aiCreate);
                var record = GetRecord(theEvent, version);
                if (record.Started.Contains(controllerPath) ||
                    record.Served.Contains((statementId, controllerPath)) ||
                    !realization.ContextManager.Statements.TryGetValue(statementId, out var statement)) {
                    return;
                }

                int? running = null;
                var startedByEvent = false;
                initTermSvc.EndVisit(
                    controllerPath,
                    (
                        partitionKey,
                        cpid) => {
                        running = cpid;
                        startedByEvent = ReferenceEquals(partitionKey.TriggeringEvent, theEvent);
                    });

                if (running == null) {
                    if (!record.Delivered.Contains(controllerPath) &&
                        initTermSvc.MgmtGetStartCondition(controllerPath) is ContextControllerConditionFilter start) {
                        start.EvaluateEvent(theEvent, evaluationContext);
                    }

                    return;
                }

                if (startedByEvent) {
                    record.Started.Add(controllerPath);
                    return;
                }

                var agentInstanceContext = GetPartitioned(statement, running.Value);
                if (agentInstanceContext == null) {
                    return;
                }

                record.Served.Add((statementId, controllerPath));
                Deliver(
                    theEvent,
                    Collections.SingletonList(new AgentInstance(null, agentInstanceContext, null)),
                    controllerPath,
                    record,
                    evaluationContext);
            }
        }

        private static void Deliver(
            EventBean theEvent,
            IList<AgentInstance> agentInstances,
            IntSeqKey controllerPath,
            FaultedEventRecord record,
            EvaluationContext evaluationContext)
        {
            // find out before the delivery, which can itself change the filters
            var matches = new ArrayDeque<FilterHandle>();
            evaluationContext.FilterService.Evaluate(theEvent, matches, evaluationContext);
            foreach (var match in matches) {
                foreach (var agentInstance in agentInstances) {
                    if (((EPStatementHandleCallbackFilter)match).AgentInstanceHandle ==
                        agentInstance.AgentInstanceContext.EpStatementAgentInstanceHandle) {
                        record.Delivered.Add(controllerPath);
                    }
                }
            }

            if (record.Delivered.Contains(controllerPath)) {
                AgentInstanceUtil.EvaluateEventForStatement(theEvent, null, agentInstances, evaluationContext);
            }
        }

        private static AgentInstanceContext GetPartitioned(
            ContextControllerStatementDesc statement,
            int cpid)
        {
            return statement.Lightweight.StatementContext.StatementCPCacheService.StatementResourceService
                .GetPartitioned(cpid)
                ?.AgentInstanceContext;
        }

        private FaultedEventRecord GetRecord(
            EventBean theEvent,
            long version)
        {
            if (_faultedEvents.TryGetValue(theEvent, out var record) && record.Version == version) {
                return record;
            }

            record = new FaultedEventRecord(version);
            _faultedEvents.AddOrUpdate(theEvent, record);
            return record;
        }

        /// <summary>
        ///     What was done with an event that met a filter fault, for the filter version that it was matched at.
        /// </summary>
        private class FaultedEventRecord
        {
            public FaultedEventRecord(long version)
            {
                Version = version;
            }

            public long Version { get; }

            /// <summary>Statement and path: the event was evaluated for the statement in a running partition.</summary>
            public ISet<(int, IntSeqKey)> Served { get; } = new HashSet<(int, IntSeqKey)>();

            /// <summary>Paths on which the event started a partition.</summary>
            public ISet<IntSeqKey> Started { get; } = new HashSet<IntSeqKey>();

            /// <summary>Paths on which the event matched in a partition that another event started.</summary>
            public ISet<IntSeqKey> Delivered { get; } = new HashSet<IntSeqKey>();

            public bool IsStartedOrDelivered(IntSeqKey path)
            {
                return Started.Contains(path) || Delivered.Contains(path);
            }
        }

        /// <summary>
        ///     Handles an event that matched a statement in a partition whose filters changed, or that ended, before
        ///     the statement processed the event.
        ///     <para />
        ///     This differs from Esper for Java on purpose. Esper for Java evaluates such an event only against the
        ///     start and end conditions of the context, so that the statement does not get it. Here the event is delivered to
        ///     the partition that is running, because a change of filters must not lose events.
        ///     <para />
        ///     There is one handler for each statement and partition, and it serves only that statement on its own
        ///     controller path. It always reports the event as handled: the evaluation by statement that would
        ///     follow otherwise reaches every partition of the statement, once for each partition that is stale.
        /// </summary>
        public class NonOverlapWFilterStartFilterFaultHandler : FilterFaultHandler
        {
            private readonly ContextControllerInitTermNonOverlap _controller;
            private readonly AgentInstanceContext _agentInstanceContext;
            private readonly FilterService _allocationFilterService;

            internal NonOverlapWFilterStartFilterFaultHandler(
                ContextControllerInitTermNonOverlap controller,
                AgentInstanceContext agentInstanceContext,
                IntSeqKey controllerPath,
                EventBean startEvent)
            {
                _controller = controller;
                _agentInstanceContext = agentInstanceContext;
                _allocationFilterService = agentInstanceContext.FilterService;
                ControllerPath = controllerPath;
                StartEvent = startEvent;
            }

            internal IntSeqKey ControllerPath { get; }

            internal EventBean StartEvent { get; }

            internal bool IsInAllocationFilterService =>
                ReferenceEquals(_allocationFilterService, _agentInstanceContext.FilterService);

            public bool HandleFilterFault(
                EventBean theEvent,
                long version)
            {
                // The caller holds the lock of the partition, and the statement has not touched the event yet. A
                // thread that ends a partition holds the lock of the context, and possibly of the filter service,
                // while it waits for the partition. Therefore wait for either of them only without the partition.
                var handle = _agentInstanceContext.EpStatementAgentInstanceHandle;
                var partitionLock = handle.StatementAgentInstanceLock;

                while (!handle.IsDestroyed) {
                    var filterVersion = handle.StatementFilterVersion.StmtFilterVersion;
                    ArrayDeque<FilterHandleCallback> callbacks;
                    partitionLock.ReleaseWriteLock();
                    try {
                        callbacks = EvaluateOwnFilters(theEvent, handle);
                    }
                    finally {
                        partitionLock.EnterWriteLock();
                    }

                    // when the filters changed in the meantime then the matches are out of date again
                    if (!handle.IsDestroyed &&
                        handle.StatementFilterVersion.StmtFilterVersion == filterVersion) {
                        Process(theEvent, handle, callbacks);
                        return true;
                    }
                }

                partitionLock.ReleaseWriteLock();
                try {
                    _controller.HandleEndedPartition(theEvent, version, handle.StatementId, ControllerPath);
                }
                finally {
                    partitionLock.EnterWriteLock();
                }

                return true;
            }

            private ArrayDeque<FilterHandleCallback> EvaluateOwnFilters(
                EventBean theEvent,
                EPStatementAgentInstanceHandle handle)
            {
                var matches = new ArrayDeque<FilterHandle>();
                _agentInstanceContext.FilterService.Evaluate(
                    theEvent,
                    matches,
                    handle.StatementId,
                    new EvaluationContext(_controller.realization.AgentInstanceContextCreate));

                var callbacks = new ArrayDeque<FilterHandleCallback>();
                foreach (var match in matches) {
                    var callback = (EPStatementHandleCallbackFilter)match;
                    if (callback.AgentInstanceHandle == handle) {
                        callbacks.Add(callback.FilterCallback);
                    }
                }

                return callbacks;
            }

            private void Process(
                EventBean theEvent,
                EPStatementAgentInstanceHandle handle,
                ArrayDeque<FilterHandleCallback> callbacks)
            {
                if (callbacks.IsEmpty()) {
                    return;
                }

                if (handle.HasVariables) {
                    // the thread has waited, use the current variable values
                    _agentInstanceContext.VariableManagementService.SetLocalVersion();
                }

                if (callbacks.Count == 1) {
                    callbacks.First.MatchFound(theEvent, null);
                }
                else {
                    handle.MultiMatchHandler.Handle(callbacks, theEvent);
                }

                handle.InternalDispatch();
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
