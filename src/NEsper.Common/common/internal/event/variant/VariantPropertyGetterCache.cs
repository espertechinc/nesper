///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Concurrent;
using System.Collections.Generic;

using com.espertech.esper.common.client;

namespace com.espertech.esper.common.@internal.@event.variant
{
    /// <summary>
    ///     A thread-safe cache for property getters per event type.
    ///     <para />
    ///     Since most often getters are used in a row for the same type, keeps a row of last used getters for
    ///     fast lookup based on type.
    ///     <para />
    ///     Getters are looked up before they are first read: for the known types when a property is added, and for all
    ///     properties added so far when a type is first seen. Both happen under a lock; reading a cached getter takes none.
    /// </summary>
    public class VariantPropertyGetterCache
    {
        // Concurrent, since any thread that reads a property may add to it; sized (1, 31) to stay small, since writes
        // are rare.
        private readonly ConcurrentDictionary<EventType, VariantPropertyGetterRow> allGetters =
            new ConcurrentDictionary<EventType, VariantPropertyGetterRow>(1, 31);

        // names of the properties added so far; read and changed only under the lock
        private readonly ISet<string> properties = new HashSet<string>();

        private volatile VariantPropertyGetterRow lastUsedGetters;

        /// <summary>
        ///     Ctor.
        /// </summary>
        /// <param name="knownTypes">types known at cache construction type, may be an empty list for the ANY type variance.</param>
        public VariantPropertyGetterCache(EventType[] knownTypes)
        {
            foreach (var type in knownTypes) {
                allGetters[type] = new VariantPropertyGetterRow(type);
            }
        }

        /// <summary>
        ///     Adds the getters of all known types for a property.
        /// </summary>
        /// <param name="propertyName">to add</param>
        public void AddGetters(string propertyName)
        {
            lock (this) {
                if (!properties.Add(propertyName)) {
                    return;
                }

                foreach (var entry in allGetters) {
                    entry.Value.AddGetter(propertyName, entry.Value.EventType);
                }
            }
        }

        /// <summary>
        ///     Fast lookup of a getter for a property and type.
        /// </summary>
        /// <param name="propertyName">property name</param>
        /// <param name="eventType">type of underlying event</param>
        /// <returns>getter</returns>
        public EventPropertyGetter GetGetter(
            string propertyName,
            EventType eventType)
        {
            var row = lastUsedGetters;
            if (row == null || row.EventType != eventType) {
                // newly seen type (Using ANY type variance or as a subtype of an existing variance type)
                if (!allGetters.TryGetValue(eventType, out row)) {
                    row = AddType(eventType);
                }

                lastUsedGetters = row;
            }

            if (row.GetterPerProp.TryGetValue(propertyName, out var getter)) {
                return getter;
            }

            // ask the type of the event, not that of the row: equal types share a row, but their properties can differ
            return row.AddGetter(propertyName, eventType);
        }

        private VariantPropertyGetterRow AddType(EventType eventType)
        {
            lock (this) {
                if (!allGetters.TryGetValue(eventType, out var row)) {
                    row = new VariantPropertyGetterRow(eventType);
                    foreach (var propertyName in properties) {
                        row.AddGetter(propertyName, eventType);
                    }

                    // other threads may see the row only once it is filled
                    allGetters[eventType] = row;
                }

                return row;
            }
        }

        internal class VariantPropertyGetterRow
        {
            internal VariantPropertyGetterRow(EventType eventType)
            {
                EventType = eventType;
            }

            public EventType EventType { get; }

            public ConcurrentDictionary<string, EventPropertyGetter> GetterPerProp { get; } =
                new ConcurrentDictionary<string, EventPropertyGetter>(1, 31);

            /// <summary>
            ///     Looks up the getter in the event type and stores it. A getter that the type does not have is not stored.
            /// </summary>
            /// <param name="propertyName">property name</param>
            /// <param name="eventType">type to ask for the getter, equal to the type of the row</param>
            /// <returns>getter, or null if the type does not have one</returns>
            internal EventPropertyGetter AddGetter(
                string propertyName,
                EventType eventType)
            {
                var getter = eventType.GetGetter(propertyName);
                if (getter != null) {
                    GetterPerProp[propertyName] = getter;
                }

                return getter;
            }
        }
    }
} // end of namespace