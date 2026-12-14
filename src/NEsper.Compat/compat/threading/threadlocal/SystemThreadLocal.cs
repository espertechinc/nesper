///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Threading;

namespace com.espertech.esper.compat.threading.threadlocal
{
    /// <summary>
    /// IThreadLocal implementation that uses the native support
    /// in the CLR (i.e. <see cref="ThreadLocal{T}"/>).
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public class SystemThreadLocal<T> : IThreadLocal<T>
        where T : class
    {
        /// <summary>
        /// Holds the value of each thread. It is not given the factory: <see cref="Value"/> must stay null until a
        /// thread creates or sets its value, and a factory that returns null is asked again each time.
        /// </summary>
        private readonly ThreadLocal<T> _threadLocal;

        /// <summary>
        /// Factory delegate for construction of data on miss.
        /// </summary>

        private readonly Func<T> _dataFactory;

        /// <summary>
        /// Gets or sets the value.
        /// </summary>
        /// <value>The value.</value>
        public T Value
        {
            get => _threadLocal.Value;
            set => _threadLocal.Value = value;
        }

        /// <summary>
        /// Gets the data or creates it if not found.
        /// </summary>
        /// <returns></returns>
        public T GetOrCreate()
        {
            T value;

            value = _threadLocal.Value;
            if ( value == null )
            {
                value = _dataFactory();
                _threadLocal.Value = value;
            }

            return value;
        }

        /// <summary>
        /// Resets the thread local instance.
        /// </summary>
        public void Remove()
        {
            _threadLocal.Value = null;
        }

        /// <summary>
        /// Does nothing: a value may still be read after the owner of this instance was destroyed.
        /// </summary>
        public void Dispose()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SystemThreadLocal&lt;T&gt;"/> class.
        /// </summary>
        /// <param name="factory">The factory used to create values when not found.</param>
        public SystemThreadLocal(Func<T> factory)
        {
            _threadLocal = new ThreadLocal<T>();
            _dataFactory = factory;
        }
    }

    /// <summary>
    /// Creates system thread local objects.
    /// </summary>
    public class SystemThreadLocalFactory : IThreadLocalFactory
    {
        #region ThreadLocalFactory Members

        /// <summary>
        /// Create a thread local object of the specified type param.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <param name="factory"></param>
        /// <returns></returns>
        public IThreadLocal<T> CreateThreadLocal<T>(Func<T> factory) where T : class
        {
            return new SystemThreadLocal<T>(factory);
        }

        #endregion
    }
}
