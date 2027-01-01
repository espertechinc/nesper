///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.context.controller.condition;
using com.espertech.esper.common.@internal.context.controller.core;
using com.espertech.esper.common.@internal.context.mgr;
using com.espertech.esper.common.@internal.context.util;
using com.espertech.esper.compat;
using com.espertech.esper.compat.collections;

namespace com.espertech.esper.common.@internal.context.controller.initterm
{
    public class ContextControllerInitTermOverlap : ContextControllerInitTermBase,
        ContextControllerWPendingEvents
    {
        private readonly EventBean[] eventsPerStreamDistinct;

        public ContextControllerInitTermOverlap(
            ContextControllerInitTermFactory factory,
            ContextManagerRealization realization) : base(factory, realization)
        {
            if (factory.InitTermSpec.DistinctEval != null) {
                if (factory.FactoryEnv.NumNestingLevels == 1) {
                    DistinctSvc = new ContextControllerInitTermDistinctSvcNonNested();
                }
                else {
                    DistinctSvc = new ContextControllerInitTermDistinctSvcNested();
                }

                eventsPerStreamDistinct = new EventBean[1];
            }
            else {
                DistinctSvc = null;
                eventsPerStreamDistinct = null;
            }
        }

        public ContextControllerInitTermDistinctSvc DistinctSvc { get; }

        public bool IsDeliverPendingEvents => DistinctSvc != null && _factory.FactoryEnv.IsLeaf;

        public object GetPendingEventKey(object partitionKey)
        {
            // the key of the event that started the partition, since only that event is sure to have one
            return GetDistinctKey(((ContextControllerInitTermPartitionKey)partitionKey).TriggeringEvent);
        }

        public object GetDistinctKey(EventBean eventBean)
        {
            eventsPerStreamDistinct[0] = eventBean;
            return _factory.InitTermSpec.DistinctEval.Evaluate(
                eventsPerStreamDistinct,
                true,
                realization.AgentInstanceContextCreate);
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
            var isTriggeringEventMatchesFilter = startCondition.Activate(
                optionalTriggeringEvent,
                null,
                optionalTriggeringPattern);
            initTermSvc.MgmtUpdSetStartCondition(path, startCondition);

            if (isTriggeringEventMatchesFilter || startCondition.IsImmediate) {
                InstantiateAndActivateEndCondition(
                    path,
                    optionalTriggeringEvent,
                    optionalTriggeringPattern,
                    optionalTriggeringPattern,
                    startCondition);
            }
        }

        public override void Deactivate(
            IntSeqKey path,
            bool terminateChildContexts)
        {
            base.Deactivate(path, terminateChildContexts);
            if (DistinctSvc != null) {
                DistinctSvc.Clear(path);
            }
        }

        public override void Destroy()
        {
            base.Destroy();
            if (DistinctSvc != null) {
                DistinctSvc.Destroy();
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
                RangeNotificationStart(
                    conditionPath,
                    originCondition,
                    optionalTriggeringEvent,
                    optionalTriggeringPattern,
                    optionalTriggeringEventPattern);
            }
        }

        private void RangeNotificationStart(
            IntSeqKey controllerPath,
            ContextControllerConditionNonHA startCondition,
            EventBean optionalTriggeringEvent,
            IDictionary<string, object> optionalTriggeringPattern,
            EventBean optionalTriggeringEventPattern)
        {
            if (DistinctSvc != null) {
                var added = AddDistinctKey(controllerPath, optionalTriggeringEvent);
                if (!added) {
                    return;
                }
            }

            // For overlapping mode, make sure we activate again or stay activated
            if (!startCondition.IsRunning) {
                startCondition.Activate(optionalTriggeringEvent, null, optionalTriggeringPattern);
            }

            InstantiateAndActivateEndCondition(
                controllerPath,
                optionalTriggeringEvent,
                optionalTriggeringPattern,
                optionalTriggeringPattern,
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
            if (endCondition.IsRunning) {
                endCondition.Deactivate();
            }

            var instance = initTermSvc.EndDelete(conditionPath);
            if (instance == null) {
                return;
            }

            if (DistinctSvc != null) {
                RemoveDistinctKey(conditionPath.RemoveFromEnd(), instance);
            }

            realization.ContextPartitionTerminate(
                conditionPath.RemoveFromEnd(),
                instance.SubpathIdOrCPId,
                this,
                terminationProperties,
                false,
                null);
        }

        private bool AddDistinctKey(
            IntSeqKey controllerPath,
            EventBean optionalTriggeringEvent)
        {
            if (optionalTriggeringEvent == null) {
                throw new IllegalStateException("No trgiggering event provided");
            }

            var key = GetDistinctKey(optionalTriggeringEvent);
            if (IsDeliverPendingEvents &&
                realization.PendingEvents.IsStartedOrDelivered(optionalTriggeringEvent, controllerPath, key)) {
                // the event has had its partition for this key
                return false;
            }

            return DistinctSvc.AddUnlessExists(controllerPath, key);
        }

        private void RemoveDistinctKey(
            IntSeqKey controllerPath,
            ContextControllerInitTermSvcEntry value)
        {
            var @event = value.PartitionKey.TriggeringEvent;
            var key = GetDistinctKey(@event);
            DistinctSvc.Remove(controllerPath, key);
        }
    }
} // end of namespace