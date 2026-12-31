///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration.common;
using com.espertech.esper.common.client.meta;
using com.espertech.esper.common.client.util;
using com.espertech.esper.common.@internal.@event.bean.core;
using com.espertech.esper.common.@internal.@event.bean.introspect;
using com.espertech.esper.common.@internal.@event.core;
using com.espertech.esper.common.@internal.@event.eventtypefactory;
using com.espertech.esper.common.@internal.util;
using com.espertech.esper.compat.collections;


namespace com.espertech.esper.common.@internal.@event.bean.service
{
    public class BeanEventTypeFactoryPrivate : BeanEventTypeFactory
    {
        private readonly EventBeanTypedEventFactory typedEventFactory;
        private readonly EventTypeFactory eventTypeFactory;
        private readonly BeanEventTypeStemService stemFactory;

        // Concurrent, since reading a nested property may create the type of the nested class on any thread;
        // sized (1, 31) to stay small, since writes are rare.
        private readonly ConcurrentDictionary<Type, BeanEventType> types =
            new ConcurrentDictionary<Type, BeanEventType>(1, 31);

        public BeanEventTypeFactoryPrivate(
            EventBeanTypedEventFactory typedEventFactory,
            EventTypeFactory eventTypeFactory,
            BeanEventTypeStemService stemFactory)
        {
            this.typedEventFactory = typedEventFactory;
            this.eventTypeFactory = eventTypeFactory;
            this.stemFactory = stemFactory;
        }

        public BeanEventType GetCreateBeanType(
            Type clazz,
            bool publicFields)
        {
            var existing = types.Get(clazz);
            if (existing != null) {
                return existing;
            }

            // check-allocate bean-stem
            ConfigurationCommonEventTypeBean config = null;
            if (publicFields) {
                config = new ConfigurationCommonEventTypeBean();
                config.AccessorStyle = AccessorStyle.PUBLIC;
            }

            var stem = stemFactory.GetCreateStem(clazz, config);
            // metadata
            var metadata = new EventTypeMetadata(
                clazz.FullName,
                null,
                EventTypeTypeClass.BEAN_INCIDENTAL,
                EventTypeApplicationType.CLASS,
                NameAccessModifier.TRANSIENT,
                EventTypeBusModifier.NONBUS,
                false,
                ComputeTypeId(clazz.FullName));
            // supertypes
            var superTypes = GetSuperTypes(stem.SuperTypes);
            var deepSuperTypes = GetDeepSupertypes(stem.DeepSuperTypes);
            // bean type
            var eventType = eventTypeFactory.CreateBeanType(
                stem,
                metadata,
                this,
                superTypes,
                deepSuperTypes,
                null,
                null);
            // event types are compared by reference: all callers must get the one that was stored first
            return types.GetOrAdd(clazz, eventType);
        }

        public EventTypeIdPair ComputeTypeId(string eventTypeName)
        {
            var id = CRC32Util.ComputeCRC32(eventTypeName);
            return new EventTypeIdPair(0, id);
        }

        private EventType[] GetSuperTypes(Type[] superTypes)
        {
            if (superTypes == null || superTypes.Length == 0) {
                return null;
            }

            var types = new EventType[superTypes.Length];
            for (var i = 0; i < types.Length; i++) {
                types[i] = GetCreateBeanType(superTypes[i], false);
            }

            return types;
        }

        private ISet<EventType> GetDeepSupertypes(ISet<Type> superTypes)
        {
            if (superTypes == null || superTypes.IsEmpty()) {
                return EmptySet<EventType>.Instance;
            }

            var supers = new LinkedHashSet<EventType>();
            foreach (var clazz in superTypes) {
                supers.Add(GetCreateBeanType(clazz, false));
            }

            return supers;
        }

        public EventBeanTypedEventFactory EventBeanTypedEventFactory => typedEventFactory;

        public NameAccessModifier Visibility => NameAccessModifier.TRANSIENT;

        public EventTypeFactory EventTypeFactory => eventTypeFactory;
    }
} // end of namespace