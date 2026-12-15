///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;

namespace com.espertech.esper.compat.threading.locks
{
    /// <summary>
    /// Creates reader-writer locks by category. The factory that an application registered for the category, or
    /// for its closest parent category, comes first; then the built-in factory for exactly that category, if the
    /// manager has one; then the <see cref="DefaultLockFactory" />.
    /// </summary>
    public class DefaultReaderWriterLockManager : IReaderWriterLockManager
    {
        private readonly object _categoryFactoryTableLock = new object();
        private readonly IDictionary<string, Func<int, IReaderWriterLock>> _categoryFactoryTable =
            new Dictionary<string, Func<int, IReaderWriterLock>>();

        private Func<int, IReaderWriterLock> _defaultLockFactory;
        private IDictionary<string, Func<int, IReaderWriterLock>> _builtInFactoryTable;

        /// <summary>
        /// Engine that captures telemetry data.
        /// </summary>
        public readonly TelemetryEngine TelemetryEngine = new TelemetryEngine();

        /// <summary>
        /// Gets or sets a value indicating whether lock telemetry is enabled.
        /// </summary>
        /// <value>
        /// 	<c>true</c> if this instance is telemetry enabled; otherwise, <c>false</c>.
        /// </value>
        public bool IsTelemetryEnabled { get; set; }

        /// <summary>
        /// Gets or sets the default lock factory. Setting it also drops the manager's built-in factories, so that
        /// the new default applies to every category for which nothing is registered.
        /// </summary>
        /// <value>The default lock factory.</value>
        public Func<int, IReaderWriterLock> DefaultLockFactory {
            get => _defaultLockFactory;
            set {
                _defaultLockFactory = value;
                _builtInFactoryTable = null;
            }
        }

        /// <summary>
        /// Gets or sets the default lock timeout.
        /// </summary>
        /// <value>
        /// The default lock timeout.
        /// </value>
        public int DefaultLockTimeout { get; set; }

        /// <summary>
        /// Initializes the <see cref="DefaultLockManager"/> class.
        /// </summary>
        public DefaultReaderWriterLockManager(Func<int, IReaderWriterLock> defaultLockFactory)
        {
            DefaultLockTimeout = 60000;
            DefaultLockFactory = defaultLockFactory;
            IsTelemetryEnabled = false;
        }

        /// <summary>
        /// Initializes a manager that has built-in factories for some categories.
        /// </summary>
        /// <param name="defaultLockFactory">The default lock factory.</param>
        /// <param name="builtInFactories">
        /// Factories by exact category; they do not apply to child categories. They rank below every factory that
        /// is registered for the category or a parent of it, and are dropped when <see cref="DefaultLockFactory" />
        /// is set.
        /// </param>
        public DefaultReaderWriterLockManager(
            Func<int, IReaderWriterLock> defaultLockFactory,
            IDictionary<string, Func<int, IReaderWriterLock>> builtInFactories) : this(defaultLockFactory)
        {
            _builtInFactoryTable = new Dictionary<string, Func<int, IReaderWriterLock>>(builtInFactories);
        }

        /// <summary>
        /// Registers the category lock.
        /// </summary>
        /// <param name="lockFactory">The lock factory.</param>
        public void RegisterCategoryLock<T>(Func<int, IReaderWriterLock> lockFactory)
        {
        	RegisterCategoryLock(typeof(T).FullName, lockFactory);
        }

        /// <summary>
        /// Registers the category lock.
        /// </summary>
        /// <param name="typeCategory">The type category.</param>
        /// <param name="lockFactory">The lock factory.</param>
        public void RegisterCategoryLock(Type typeCategory, Func<int, IReaderWriterLock> lockFactory)
        {
            RegisterCategoryLock(typeCategory.FullName, lockFactory);
        }

        /// <summary>
        /// Registers the category lock.
        /// </summary>
        /// <param name="category">The category.</param>
        /// <param name="lockFactory">The lock factory.</param>
        public void RegisterCategoryLock(string category, Func<int, IReaderWriterLock> lockFactory)
        {
            lock( _categoryFactoryTableLock ) {
                _categoryFactoryTable[category] = lockFactory;
            }
        }

        /// <summary>
        /// Creates a lock for the category defined by the type.
        /// </summary>
        /// <param name="typeCategory">The type category.</param>
        /// <returns></returns>
        public IReaderWriterLock CreateLock(Type typeCategory)
        {
            var typeName = typeCategory.FullName;
            if (typeName != null) {
                var typeNameIndex = typeName.IndexOf('`');
                if (typeNameIndex != -1) {
                    typeName = typeName.Substring(0, typeNameIndex);
                }
            }

            return CreateLock(typeName);
        }

        /// <summary>
        /// Creates a specific type of lock.
        /// </summary>
        /// <param name="lockFactory">The lock factory.</param>
        /// <returns></returns>
        public IReaderWriterLock CreateLock(Func<int, IReaderWriterLock> lockFactory)
        {
            return WrapLock(lockFactory.Invoke(DefaultLockTimeout), string.Empty);
        }

        /// <summary>
        /// Wraps the lock.
        /// </summary>
        /// <param name="readerWriterLock">The reader writer lock.</param>
        /// <param name="category">The category.</param>
        /// <returns></returns>
        private IReaderWriterLock WrapLock(IReaderWriterLock readerWriterLock, string category)
        {
            if (IsTelemetryEnabled) {
                var rLockCategory = TelemetryEngine.GetCategory($"{category}.Read");
                var wLockCategory = TelemetryEngine.GetCategory($"{category}.Write");
                var lockObject = new TelemetryReaderWriterLock(readerWriterLock);
                lockObject.ReadLockReleased += rLockCategory.OnLockReleased;
                lockObject.WriteLockReleased += wLockCategory.OnLockReleased;
                return lockObject;
            }

            return readerWriterLock;
        }

        /// <summary>
        /// Creates a lock for the category.
        /// </summary>
        /// <param name="category">The category.</param>
        /// <returns></returns>
        public IReaderWriterLock CreateLock(string category)
        {
            var trueCategory = category;

            if (category != null) {
                lock (_categoryFactoryTableLock) {
                    trueCategory = category = category.TrimEnd('.');

                    while( category != string.Empty ) {
                        Func<int, IReaderWriterLock> lockFactory;
                        // Lookup a factory for the category
                        if (_categoryFactoryTable.TryGetValue(category, out lockFactory)) {
                            return WrapLock(lockFactory.Invoke(DefaultLockTimeout), category);
                        }
                        // Lock factory not found, back-up one segment of the category
                        int lastIndex = category.LastIndexOf('.');
                        if (lastIndex == -1) {
                            break;
                        }

                        category = category.Substring(0, lastIndex).TrimEnd('.');
                    }
                }

                var builtInFactoryTable = _builtInFactoryTable;
                if (builtInFactoryTable != null &&
                    builtInFactoryTable.TryGetValue(trueCategory, out var builtInFactory)) {
                    return WrapLock(builtInFactory.Invoke(DefaultLockTimeout), trueCategory);
                }
            }

            return CreateDefaultLock(trueCategory);
        }

        /// <summary>
        /// Creates the default lock.
        /// </summary>
        /// <returns></returns>
        public IReaderWriterLock CreateDefaultLock()
        {
            return CreateDefaultLock(string.Empty);
        }

        /// <summary>
        /// Creates the default lock.
        /// </summary>
        /// <param name="category">The category.</param>
        /// <returns></returns>
        public IReaderWriterLock CreateDefaultLock(string category)
        {
            var lockFactory = DefaultLockFactory;
            if (lockFactory == null) {
                throw new InvalidOperationException("default lock factory is not set");
            }

            return WrapLock(lockFactory.Invoke(DefaultLockTimeout), category);
        }
    }
}
