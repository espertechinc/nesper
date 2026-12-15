///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Concurrent;

namespace com.espertech.esper.compat.magic
{
    /// <summary>
    /// A cache that builds each entry once. Looking up an entry that is already present takes no lock;
    /// only a missing entry is built under the cache's lock.
    /// </summary>
    /// <typeparam name="TKey">The type of the key.</typeparam>
    /// <typeparam name="TValue">The type of the value, which may be null.</typeparam>
    internal sealed class BuildOnceCache<TKey, TValue>
    {
        private readonly ConcurrentDictionary<TKey, TValue> _table = new ConcurrentDictionary<TKey, TValue>();
        private readonly object _buildLock = new object();
        private readonly Func<TKey, TValue> _build;

        /// <summary>
        /// Initializes a new instance of the <see cref="BuildOnceCache{TKey, TValue}"/> class.
        /// </summary>
        /// <param name="build">
        /// Builds the value for a missing key. It runs under the cache's lock and may look up other keys
        /// in the same cache. If it throws, nothing is cached and the next lookup builds again.
        /// </param>
        public BuildOnceCache(Func<TKey, TValue> build)
        {
            _build = build;
        }

        /// <summary>
        /// Returns the value for the key, building it if it is missing.
        /// </summary>
        /// <param name="key">The key.</param>
        /// <returns>the cached value, which is null if that is what was built</returns>
        public TValue Get(TKey key)
        {
            if (_table.TryGetValue(key, out var value)) {
                return value;
            }

            lock (_buildLock) {
                if (!_table.TryGetValue(key, out value)) {
                    value = _build(key);
                    _table[key] = value;
                }

                return value;
            }
        }
    }
}
