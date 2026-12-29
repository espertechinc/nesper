///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.hook.exception;
using com.espertech.esper.common.@internal.epl.expression.core;
using com.espertech.esper.common.@internal.epl.table.core;
using com.espertech.esper.common.@internal.epl.variable.core;
using com.espertech.esper.common.@internal.filtersvc;
using com.espertech.esper.common.@internal.settings;
using com.espertech.esper.compat.collections;

namespace com.espertech.esper.common.@internal.context.util
{
    /// <summary>
    /// Delivers an event whose match for a context partition is stale: the filters of the partition changed, or the
    /// partition ended, after the event was matched and before the statement processed it.
    /// <para />
    /// Esper for Java evaluates such an event again for all partitions of the statement and delivers it to each one
    /// found, once for every partition that is stale and in addition to the deliveries of the original match. Here
    /// the event is evaluated again for the stale partition alone, so that it reaches each partition once. The
    /// difference is deliberate: a repeated event makes counts, sums and joins wrong without an error.
    /// <para />
    /// An instance serves one stale match. It is created while the lock of the partition is held, and
    /// <see cref="Deliver" /> is called after that lock is released: the event is never evaluated while a
    /// partition is locked, since a thread that restarts a context locks the filters first and then the partitions.
    /// </summary>
    public class StaleEventDelivery
    {
        private readonly EventBean _theEvent;
        private readonly long _matchVersion;
        private readonly EPStatementAgentInstanceHandle _handle;
        private readonly bool _handleEnded;
        private readonly long _handleFilterVersion;
        private readonly bool _isPrioritized;
        private readonly FilterService _filterService;
        private readonly ExprEvaluatorContext _filterEvaluatorContext;
        private readonly VariableManagementService _variableManagementService;
        private readonly TableExprEvaluatorContext _tableExprEvaluatorContext;
        private readonly ExceptionHandlingService _exceptionHandlingService;

        /// <summary>
        /// Ctor, to be called while the lock of the partition is held.
        /// </summary>
        /// <param name="theEvent">event to deliver</param>
        /// <param name="matchVersion">filter version of the match that is stale</param>
        /// <param name="handle">partition that the match is for</param>
        /// <param name="isPrioritized">whether prioritized execution is configured</param>
        /// <param name="filterService">filter service that matched the event</param>
        /// <param name="filterEvaluatorContext">context for evaluating filters</param>
        /// <param name="variableManagementService">variables</param>
        /// <param name="tableExprEvaluatorContext">tables</param>
        /// <param name="exceptionHandlingService">receives the exceptions of evaluations and deliveries</param>
        public StaleEventDelivery(
            EventBean theEvent,
            long matchVersion,
            EPStatementAgentInstanceHandle handle,
            bool isPrioritized,
            FilterService filterService,
            ExprEvaluatorContext filterEvaluatorContext,
            VariableManagementService variableManagementService,
            TableExprEvaluatorContext tableExprEvaluatorContext,
            ExceptionHandlingService exceptionHandlingService)
        {
            _theEvent = theEvent;
            _matchVersion = matchVersion;
            _handle = handle;
            _handleEnded = handle.IsDestroyed;
            _handleFilterVersion = handle.StatementFilterVersion.StmtFilterVersion;
            _isPrioritized = isPrioritized;
            _filterService = filterService;
            _filterEvaluatorContext = filterEvaluatorContext;
            _variableManagementService = variableManagementService;
            _tableExprEvaluatorContext = tableExprEvaluatorContext;
            _exceptionHandlingService = exceptionHandlingService;
        }

        private enum Outcome
        {
            /// <summary>The partition got the event, also when processing it failed.</summary>
            Delivered,

            /// <summary>The event does not match in the partition any more.</summary>
            NoMatch,

            /// <summary>The partition ended before it got the event.</summary>
            Ended,

            /// <summary>The evaluation failed, which was reported.</summary>
            EvaluationFailed
        }

        /// <summary>
        /// Delivers the event, to be called without holding the lock of a partition.
        /// </summary>
        /// <param name="optionalCallback">
        /// the callback that the match is for when each match is processed by itself, or null when the match stands
        /// for all callbacks of the partition
        /// </param>
        public void Deliver(FilterHandleCallback optionalCallback)
        {
            var outcome = _handleEnded
                ? Outcome.Ended
                : DeliverToPartition(_handle, _handleFilterVersion, optionalCallback);

            if (_isPrioritized && _handle.IsPreemptive) {
                if (outcome == Outcome.NoMatch || outcome == Outcome.Ended) {
                    DeliverToFirstPartition();
                }

                return;
            }

            if (outcome == Outcome.Ended) {
                HandOver(_handle);
            }
        }

        /// <summary>
        /// Passes on the event for a partition that ended: to the partition that replaced it, or else to the
        /// partitions that started after the event was matched and that were not given it. These can end as well
        /// before they get the event, which is why there is a list of ended partitions.
        /// </summary>
        private void HandOver(EPStatementAgentInstanceHandle handle)
        {
            var endedPartitions = new Queue<EPStatementAgentInstanceHandle>();
            endedPartitions.Enqueue(handle);

            while (endedPartitions.Count > 0) {
                var ended = endedPartitions.Dequeue();
                if (!PendingEventDeliveries.TryHandOver(_theEvent, ended)) {
                    continue;
                }

                // this also waits for a restart in progress, which links the partitions before it releases the filters
                if (!TryEvaluate(ended, out var matches)) {
                    continue;
                }

                var successor = ended.Successor;
                if (successor != null) {
                    // One that was replaced as well has ended. Skipping it keeps the cost of an event that waits
                    // through many restarts at one evaluation.
                    while (successor.Successor != null) {
                        successor = successor.Successor;
                    }

                    if (DeliverToPartition(successor, null, null) == Outcome.Ended) {
                        endedPartitions.Enqueue(successor);
                    }

                    continue;
                }

                foreach (var partition in PartitionsOf(matches)) {
                    if (IsNew(partition) &&
                        PendingEventDeliveries.TryGive(_theEvent, partition) &&
                        DeliverToPartition(partition, null, null) == Outcome.Ended) {
                        endedPartitions.Enqueue(partition);
                    }
                }
            }
        }

        /// <summary>
        /// With prioritized execution, only the first partition of a statement that has the drop annotation processes
        /// an event, and no other match of the statement is looked at. When that partition cannot take the event,
        /// the next one that matches does.
        /// </summary>
        private void DeliverToFirstPartition()
        {
            HashSet<StatementAgentInstanceFilterVersion> claimed = null;
            bool changed;
            do {
                changed = false;
                if (!TryEvaluate(_handle, out var matches)) {
                    return;
                }

                var partitions = PartitionsOf(matches);
                partitions.Sort(ComparePartitions);
                foreach (var partition in partitions) {
                    if (IsNew(partition) && (claimed == null || !claimed.Contains(partition.DeliveryIdentity))) {
                        if (!PendingEventDeliveries.TryGive(_theEvent, partition)) {
                            return; // the statement has the event
                        }

                        claimed ??= new HashSet<StatementAgentInstanceFilterVersion>();
                        claimed.Add(partition.DeliveryIdentity);
                    }

                    var outcome = DeliverToPartition(partition, null, null);
                    if (outcome == Outcome.Delivered || outcome == Outcome.EvaluationFailed) {
                        return;
                    }

                    // the partition matched and does not any more, so its filters changed again
                    changed = true;
                }
            } while (changed);
        }

        private int ComparePartitions(
            EPStatementAgentInstanceHandle first,
            EPStatementAgentInstanceHandle second)
        {
            var firstIsNew = IsNew(first);
            return firstIsNew == IsNew(second)
                ? EPStatementAgentInstanceHandleComparer.INSTANCE.Compare(first, second)
                : firstIsNew
                    ? 1
                    : -1;
        }

        /// <summary>
        /// Evaluates the event for one partition and delivers it there, under the lock of that partition only. When
        /// the filters of the partition changed between the two, the event is evaluated again.
        /// </summary>
        /// <param name="handle">partition</param>
        /// <param name="filterVersion">filter version of the partition when it was last locked, null if not known</param>
        /// <param name="optionalCallback">the only callback to deliver to, or null for all</param>
        private Outcome DeliverToPartition(
            EPStatementAgentInstanceHandle handle,
            long? filterVersion,
            FilterHandleCallback optionalCallback)
        {
            while (true) {
                IList<FilterHandleCallback> callbacks = null;
                if (filterVersion != null) {
                    if (!TryEvaluate(handle, out var matches)) {
                        return Outcome.EvaluationFailed;
                    }

                    callbacks = CallbacksOf(matches, handle, optionalCallback);
                }

                handle.StatementAgentInstanceLock.EnterWriteLock();
                try {
                    if (handle.IsDestroyed) {
                        return Outcome.Ended;
                    }

                    // Compared for equality and not with the version of the evaluation, since the filter service of
                    // a stage counts versions on its own.
                    var current = handle.StatementFilterVersion.StmtFilterVersion;
                    if (filterVersion != current) {
                        filterVersion = current;
                        continue;
                    }

                    if (callbacks.Count == 0) {
                        return Outcome.NoMatch;
                    }

                    Process(handle, callbacks);
                    return Outcome.Delivered;
                }
                catch (Exception ex) {
                    _exceptionHandlingService.HandleException(
                        ex,
                        handle,
                        ExceptionHandlerExceptionType.PROCESS,
                        _theEvent);
                    return Outcome.Delivered;
                }
                finally {
                    if (handle.HasTableAccess) {
                        _tableExprEvaluatorContext.ReleaseAcquiredLocks();
                    }

                    handle.StatementAgentInstanceLock.ReleaseWriteLock();
                }
            }
        }

        private void Process(
            EPStatementAgentInstanceHandle handle,
            IList<FilterHandleCallback> callbacks)
        {
            if (handle.HasVariables) {
                _variableManagementService.SetLocalVersion();
            }

            // same grouping as for a match that is not stale
            if (handle.IsCanSelfJoin || _isPrioritized) {
                if (callbacks.Count == 1) {
                    callbacks[0].MatchFound(_theEvent, null);
                }
                else {
                    handle.MultiMatchHandler.Handle(new ArrayDeque<FilterHandleCallback>(callbacks), _theEvent);
                }

                handle.InternalDispatch();
                return;
            }

            foreach (var callback in callbacks) {
                callback.MatchFound(_theEvent, null);
                handle.InternalDispatch();
            }
        }

        private bool TryEvaluate(
            EPStatementAgentInstanceHandle handle,
            out ArrayDeque<FilterHandle> matches)
        {
            matches = new ArrayDeque<FilterHandle>();
            try {
                _filterService.Evaluate(_theEvent, matches, handle.StatementId, _filterEvaluatorContext);
                return true;
            }
            catch (Exception ex) {
                _exceptionHandlingService.HandleException(
                    ex,
                    handle,
                    ExceptionHandlerExceptionType.PROCESS,
                    _theEvent);
                return false;
            }
        }

        /// <summary>
        /// Returns whether the partition, or the one that it replaced, started after the event was matched.
        /// </summary>
        private bool IsNew(EPStatementAgentInstanceHandle handle)
        {
            return handle.NewSinceFilterVersion >= _matchVersion;
        }

        private static IList<FilterHandleCallback> CallbacksOf(
            ArrayDeque<FilterHandle> matches,
            EPStatementAgentInstanceHandle handle,
            FilterHandleCallback optionalCallback)
        {
            var callbacks = new List<FilterHandleCallback>(2);
            foreach (var match in matches) {
                var filterHandle = (EPStatementHandleCallbackFilter) match;

                // Partition ids are not used again, so for a context this is the same as comparing references. The
                // instances of a data flow have equal handles, and their matches are processed as one.
                if (!handle.Equals(filterHandle.AgentInstanceHandle)) {
                    continue;
                }

                if (optionalCallback == null) {
                    callbacks.Add(filterHandle.FilterCallback);
                }
                else if (ReferenceEquals(optionalCallback, filterHandle.FilterCallback)) {
                    callbacks.Add(optionalCallback);
                    break;
                }
            }

            return callbacks;
        }

        private static List<EPStatementAgentInstanceHandle> PartitionsOf(ArrayDeque<FilterHandle> matches)
        {
            var partitions = new List<EPStatementAgentInstanceHandle>(2);
            var seen = new HashSet<EPStatementAgentInstanceHandle>();
            foreach (var match in matches) {
                var handle = ((EPStatementHandleCallbackFilter) match).AgentInstanceHandle;
                if (seen.Add(handle)) {
                    partitions.Add(handle);
                }
            }

            return partitions;
        }
    }
} // end of namespace
