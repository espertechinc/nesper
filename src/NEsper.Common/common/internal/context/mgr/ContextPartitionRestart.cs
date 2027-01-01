///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

using com.espertech.esper.common.@internal.context.controller.condition;
using com.espertech.esper.common.@internal.context.controller.core;
using com.espertech.esper.common.@internal.context.controller.initterm;
using com.espertech.esper.common.@internal.context.util;

namespace com.espertech.esper.common.@internal.context.mgr
{
    /// <summary>
    /// The restart of a "start @now" context, from ending its partition until the new one is started. Links each
    /// partition that ends to the one that replaces it, so that an event that was matched before the restart and is
    /// still to be processed can follow.
    /// <para />
    /// A partition below the restarted context is replaced by the one with the same partition keys below it. One
    /// that was started by an event is not replaced.
    /// </summary>
    public class ContextPartitionRestart : IDisposable
    {
        private readonly ContextManagerRealization _realization;
        private readonly ContextPartitionRestart _enclosing;
        private readonly int _nestingLevel;
        private readonly List<EndedPartition> _ended = new List<EndedPartition>(2);

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="realization">context</param>
        /// <param name="enclosing">restart in progress, or null</param>
        /// <param name="nestingLevel">nesting level of the context that restarts, starting at 1</param>
        internal ContextPartitionRestart(
            ContextManagerRealization realization,
            ContextPartitionRestart enclosing,
            int nestingLevel)
        {
            _realization = realization;
            _enclosing = enclosing;
            _nestingLevel = nestingLevel;
        }

        internal void AddEnded(
            object[] partitionKeys,
            EPStatementAgentInstanceHandle handle)
        {
            for (var i = _nestingLevel; i < partitionKeys.Length; i++) {
                if (IsStartedByEvent(_realization.ContextControllers[i], partitionKeys[i])) {
                    return;
                }
            }

            _ended.Add(new EndedPartition(partitionKeys, handle));
        }

        internal void LinkStarted(
            object[] partitionKeys,
            EPStatementAgentInstanceHandle handle)
        {
            for (var i = 0; i < _ended.Count; i++) {
                var ended = _ended[i];
                if (ended.Handle.StatementId == handle.StatementId && IsSameBelow(ended.PartitionKeys, partitionKeys)) {
                    handle.Replace(ended.Handle);
                    _ended.RemoveAt(i);
                    return;
                }
            }
        }

        public void Dispose()
        {
            _realization.EndRestart(_enclosing);
        }

        private bool IsSameBelow(
            object[] endedKeys,
            object[] startedKeys)
        {
            for (var i = _nestingLevel; i < endedKeys.Length; i++) {
                // the key of an initiated or terminated context has the start time, which differs
                if (!(endedKeys[i] is ContextControllerInitTermPartitionKey) && !Equals(endedKeys[i], startedKeys[i])) {
                    return false;
                }
            }

            return true;
        }

        private static bool IsStartedByEvent(
            ContextController controller,
            object partitionKey)
        {
            if (!(partitionKey is ContextControllerInitTermPartitionKey key) ||
                !(controller is ContextControllerInitTerm initTerm)) {
                return false;
            }

            // A partition that starts together with its parent partition has the event that started the parent in
            // its key, so the key alone does not tell.
            switch (initTerm.InitTermFactory.InitTermSpec.StartCondition) {
                case ContextConditionDescriptorFilter _:
                    return true;

                case ContextConditionDescriptorPattern pattern:
                    return !pattern.IsImmediate || key.TriggeringPattern != null;

                default:
                    return false;
            }
        }

        private readonly struct EndedPartition
        {
            public EndedPartition(
                object[] partitionKeys,
                EPStatementAgentInstanceHandle handle)
            {
                PartitionKeys = partitionKeys;
                Handle = handle;
            }

            public object[] PartitionKeys { get; }

            public EPStatementAgentInstanceHandle Handle { get; }
        }
    }
} // end of namespace
