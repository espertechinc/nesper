using System;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.epl.classprovided.core;
using com.espertech.esper.common.@internal.util;
using com.espertech.esper.compat;

namespace com.espertech.esper.common.@internal.context.module
{
    public class ModuleProviderUtil
    {
        public static ModuleProviderCLPair Analyze(
            EPCompiled compiled,
            TypeResolver typeResolverParent,
            PathRegistry<string, ClassProvided> classProvidedPathRegistry)
        {
            var classLoader = ClassProvidedImportClassLoaderFactory.GetClassLoader(
                compiled.ArtifactRepository,
                typeResolverParent,
                classProvidedPathRegistry);
            return Analyze(compiled, classLoader);
        }

        public static ModuleProviderCLPair Analyze(
            EPCompiled compiled,
            ModuleLoadContext loadContext,
            TypeResolver typeResolverParent,
            PathRegistry<string, ClassProvided> classProvidedPathRegistry)
        {
            var classLoader = ClassProvidedImportClassLoaderFactory.GetClassLoader(
                loadContext,
                typeResolverParent,
                classProvidedPathRegistry);
            return Analyze(compiled, classLoader);
        }

        private static ModuleProviderCLPair Analyze(
            EPCompiled compiled,
            TypeResolver classLoader)
        {
            var resourceClassName = compiled.Manifest.ModuleProviderClassName;

            // load module resource class
            Type clazz;
            try {
                clazz = classLoader.ResolveType(resourceClassName, true);
                if (clazz == null)
                {
                    throw new TypeLoadException($"unable to load class {resourceClassName}");
                }
            }
            catch (Exception e) {
                throw new EPException(e);
            }

            // instantiate
            ModuleProvider moduleResource;
            try {
                moduleResource = (ModuleProvider)TypeHelper.Instantiate(clazz);
            }
            catch (EPException) {
                throw;
            }
            catch (Exception e) {
                throw new EPException(e);
            }

            return new ModuleProviderCLPair(classLoader, moduleResource);
        }
    }
}