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

namespace com.espertech.esper.common.@internal.context.util
{
    /// <summary>
    /// Records, for an event that is being processed, the deliveries that are made outside the event's own match
    /// list: to partitions that started after the event was matched, and on behalf of partitions that ended.
    /// <para />
    /// The record belongs to the event object and lasts as long as that. It holds identity objects and not the
    /// handles, so that an event kept in a data window does not keep the state of an ended partition alive.
    /// </summary>
    public class PendingEventDeliveries
    {
        private static readonly ConditionalWeakTable<EventBean, PendingEventDeliveries> Records =
            new ConditionalWeakTable<EventBean, PendingEventDeliveries>();

        private readonly HashSet<StatementAgentInstanceFilterVersion> _given =
            new HashSet<StatementAgentInstanceFilterVersion>();

        private readonly HashSet<StatementAgentInstanceFilterVersion> _handedOver =
            new HashSet<StatementAgentInstanceFilterVersion>();

        /// <summary>
        /// Claims the delivery of the event to a partition that started after the event was matched. Only the
        /// caller that gets "true" delivers the event there. A partition that replaces a restarted one counts as
        /// the same partition.
        /// </summary>
        /// <param name="theEvent">event</param>
        /// <param name="handle">partition that started after the event was matched</param>
        /// <returns>false if the event was given to the partition already</returns>
        public static bool TryGive(
            EventBean theEvent,
            EPStatementAgentInstanceHandle handle)
        {
            var record = Records.GetOrCreateValue(theEvent);
            lock (record) {
                return record._given.Add(handle.DeliveryIdentity);
            }
        }

        /// <summary>
        /// Claims passing on the event for a partition that ended before it processed the event.
        /// </summary>
        /// <param name="theEvent">event</param>
        /// <param name="ended">partition that ended</param>
        /// <returns>false if the event was passed on for this partition already</returns>
        public static bool TryHandOver(
            EventBean theEvent,
            EPStatementAgentInstanceHandle ended)
        {
            var record = Records.GetOrCreateValue(theEvent);
            lock (record) {
                return record._handedOver.Add(ended.StatementFilterVersion);
            }
        }
    }
} // end of namespace
