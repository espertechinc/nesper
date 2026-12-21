///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Linq;

using Castle.MicroKernel.Registration;

using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.client.db;
using com.espertech.esper.common.client.util;
using com.espertech.esper.common.@internal.db;
using com.espertech.esper.common.@internal.db.drivers;
using com.espertech.esper.common.@internal.util;
using com.espertech.esper.common.@internal.util.serde;
using com.espertech.esper.compat;
using com.espertech.esper.compat.directory;
using com.espertech.esper.compat.threading.locks;
using com.espertech.esper.compat.threading.threadlocal;
using com.espertech.esper.compat.timers;

namespace com.espertech.esper.container
{
    /// <summary>
    /// Initializes a service container with a "default" set of services.
    /// </summary>
    public static class ContainerInitializer
    {
        /// <summary>
        /// A marker registered beside NEsper's default <see cref="MetadataReferenceProvider" />, which provides no
        /// references.  A container that has it was given no provider of its own, which can be checked without
        /// resolving the provider (and so without loading the Roslyn assemblies its signature names).
        /// </summary>
        public sealed class DefaultMetadataReferenceProviderMarker
        {
        }

        /// <summary>
        /// Category of the lock that every event takes for read and every deployment change takes for write.
        /// </summary>
        private const string EventProcessingLockCategory = "EventProcLock";

        /// <summary>
        /// Category of the filter service's lock: the full name of the runtime's FilterServiceLockCoarse class, which
        /// this assembly cannot reference. If that class is renamed or moved, this has to change with it, or the
        /// filter service silently gets the default lock.
        /// </summary>
        private const string FilterServiceLockCategory =
            "com.espertech.esper.runtime.internal.filtersvcimpl.FilterServiceLockCoarse";

        private static void RegisterDatabaseDriver(this ContainerImpl container, Type driverType)
        {
            container.WindsorContainer.Register(
                Component.For(typeof(DbDriver))
                    .Named(driverType.FullName)
                    .ImplementedBy(driverType)
                    .LifestyleSingleton()
            );
        }

        public static IContainer RegisterDatabaseDriver(this IContainer container, Type driverType)
        {
            if (container is ContainerImpl containerImpl) {
                RegisterDatabaseDriver(containerImpl, driverType);
            }

            return container;
        }

        public static IContainer InitializeDatabaseDrivers(this IContainer container, bool scanAssembliesInAppDomain = false)
        {
            if (container.DoesNotHave<DbProviderFactoryManager>())
            {
                container.Register<DbProviderFactoryManager, DbProviderFactoryManagerDefault>(Lifespan.Singleton);
            }

            if (scanAssembliesInAppDomain) {
                if (container is ContainerImpl containerImpl) {
                    var types = AppDomain.CurrentDomain
                        .GetAssemblies()
                        .SelectMany(assembly => assembly.GetTypes())
                        .Where(TypeExtensions.IsImplementsInterface<DbDriver>);

                    foreach (var type in types) {
                        if ((type != typeof(DbDriver)) && (!type.IsAbstract)) {
                            RegisterDatabaseDriver(containerImpl, type);
                        }
                    }
                }
            }

            return container;
        }

        /// <summary>
        /// Initializes the default services.
        /// </summary>
        /// <param name="container">The service container.</param>
        public static IContainer InitializeDefaultServices(this IContainer container)
        {
            if (container.DoesNotHave<IContainer>())
                container.Register<IContainer>(
                    container, Lifespan.Singleton);
            if (container.DoesNotHave<ILockManager>())
                container.Register<ILockManager>(
                    ic => DefaultLockManager(), Lifespan.Singleton);
            if (container.DoesNotHave<IReaderWriterLockManager>())
                container.Register<IReaderWriterLockManager>(
                    ic => DefaultRWLockManager(), Lifespan.Singleton);
            if (container.DoesNotHave<IThreadLocalManager>())
                container.Register<IThreadLocalManager>(
                    ic => DefaultThreadLocalManager(), Lifespan.Singleton);
            if (container.DoesNotHave<IResourceManager>())
                container.Register<IResourceManager>(
                    ic => DefaultResourceManager(), Lifespan.Singleton);
            if (container.DoesNotHave<ITimerFactory>())
                container.Register<ITimerFactory>(
                    ic => new SimpleTimerFactory(), Lifespan.Singleton);

#region TypeResolverProvider
            // Application classes only.  Compiled classes are never resolved through this provider (the import
            // services, the script engines, the serializers and copiers all use it): they resolve through the
            // compile's path or the deployment's load context, so that a by-name lookup cannot hand out a copy of
            // a class from a compile the caller was not given.
            if (container.DoesNotHave<TypeResolverProvider>())
                container.Register<TypeResolverProvider>(
                    ic => new TypeResolverProviderDefault(new TypeResolverDefault()),
                    Lifespan.Singleton);
#endregion

            if (container.DoesNotHave<INamingContext>())
                container.Register<INamingContext, SimpleNamingContext>(
                    Lifespan.Singleton);
            if (container.DoesNotHave<IObjectCopier>()) {
                container.Register<IObjectCopier>(
                    ic => new SerializableObjectCopier(
                        ic.Resolve<TypeResolverProvider>().TypeResolver),
                    Lifespan.Singleton);
            }
            if (container.DoesNotHave<SerializerFactory>())
                container.Register<SerializerFactory>(
                    ic => new SerializerFactory(new ObjectSerializer(ic.Resolve<TypeResolverProvider>().TypeResolver)),
                    Lifespan.Singleton);

#region Database::Driver
           if (container.DoesNotHave<IDriverResolver>())
                container.Register<IDriverResolver, StatefulDriverResolver>(
                    Lifespan.Singleton);
#endregion
 
#region Roslyn::Metadata
            if (container.DoesNotHave<MetadataReferenceResolver>())
                container.Register<MetadataReferenceResolver>(
                    _ => MetadataReferenceResolverExtensions.GetMetadataReference,
                    Lifespan.Singleton);
            if (container.DoesNotHave<MetadataReferenceProvider>()) {
                container.Register<MetadataReferenceProvider>(
                    _ => Array.Empty<Microsoft.CodeAnalysis.MetadataReference>,
                    Lifespan.Singleton);
                container.Register(
                    new DefaultMetadataReferenceProviderMarker(),
                    Lifespan.Singleton);
            }
#endregion

            return container;
        }

        private static ILockManager DefaultLockManager()
        {
            return new DefaultLockManager(
                lockTimeout => new MonitorLock(lockTimeout));
        }

        private static IReaderWriterLockManager DefaultRWLockManager()
        {
            // Every event takes these two locks for read, whatever statements it matches, so their read side has to
            // scale with the number of sending threads. Other locks exist once per statement or context partition,
            // where the memory that the striped lock takes would add up.
            Func<int, IReaderWriterLock> stripedLockFactory = lockTimeout => new StripedReaderWriterLock(lockTimeout);
            return new DefaultReaderWriterLockManager(
                lockTimeout => new SlimReaderWriterLock(lockTimeout),
                new Dictionary<string, Func<int, IReaderWriterLock>> {
                    { EventProcessingLockCategory, stripedLockFactory },
                    { FilterServiceLockCategory, stripedLockFactory }
                });
        }

        private static IThreadLocalManager DefaultThreadLocalManager()
        {
            return new DefaultThreadLocalManager(new FastThreadLocalFactory());
        }

        private static IResourceManager DefaultResourceManager()
        {
            return new DefaultResourceManager(true);
        }
    }
}