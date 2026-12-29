///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

namespace com.espertech.esper.common.@internal.context.controller.core
{
    /// <summary>
    ///     A controller that has at most one running partition for each controller path and key, and whose partitions
    ///     can end and start again while an event is on its way to a statement.
    /// </summary>
    public interface ContextControllerWPendingEvents
    {
        /// <summary>
        ///     Indicates whether this controller creates the partitions of the statements, and is of a kind that hands
        ///     pending events to the partition that is running.
        /// </summary>
        bool IsDeliverPendingEvents { get; }

        /// <summary>
        ///     Returns the key of a partition, by which the next partition for the same key is found.
        ///     The caller holds the lock of the context.
        /// </summary>
        /// <param name="partitionKey">as passed when the partition is instantiated</param>
        /// <returns>key, can be null</returns>
        object GetPendingEventKey(object partitionKey);
    }
} // end of namespace
