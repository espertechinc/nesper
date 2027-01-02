///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Concurrent;

using com.espertech.esper.common.@internal.@event.avro;

namespace NEsper.Avro.Core
{
    public class AvroEventTypeFragmentTypeCache
    {
        // Concurrent, since any thread that reads a property may add to it; sized (1, 31) to stay small, since writes
        // are rare.
        private readonly ConcurrentDictionary<string, AvroSchemaEventType> _cacheByRecordSchemaName =
            new ConcurrentDictionary<string, AvroSchemaEventType>(1, 31);

        public AvroSchemaEventType Get(string recordSchemaName)
        {
            return _cacheByRecordSchemaName.TryGetValue(recordSchemaName, out var fragmentType) ? fragmentType : null;
        }

        /// <summary>
        ///     Stores the type unless the record schema already has one.
        /// </summary>
        /// <param name="recordSchemaName">name of the record schema</param>
        /// <param name="fragmentType">type to store</param>
        /// <returns>the stored type, which is the one that was added first</returns>
        public AvroSchemaEventType GetOrAdd(
            string recordSchemaName,
            AvroSchemaEventType fragmentType)
        {
            return _cacheByRecordSchemaName.GetOrAdd(recordSchemaName, fragmentType);
        }
    }
} // end of namespace