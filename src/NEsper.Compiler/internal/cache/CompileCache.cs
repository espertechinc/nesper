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
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.annotation;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.util;
using com.espertech.esper.common.@internal.util;
using com.espertech.esper.common.@internal.util.serde;
using com.espertech.esper.compat.logging;
using com.espertech.esper.compiler.client;
using com.espertech.esper.container;

using Module = com.espertech.esper.common.client.module.Module;

namespace com.espertech.esper.compiler.@internal.cache
{
    /// <summary>
    /// The opt-in compile cache.  A compile with the cache on is served the newest stored compile of the same input
    /// whose recorded dependencies still bind to the same code; otherwise it compiles as without the cache and stores
    /// the result.  Nothing here names a Roslyn type, so a compile that is served does not load Roslyn.
    /// </summary>
    internal static class CompileCache
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(CompileCache));

        private static readonly PropertyInfo[] OUTPUT_OPTIONS = OutputOptions();

        private const string SCHEMA_RESOURCE = nameof(XMLSchemaAttribute.SchemaResource);

        /// <summary>
        /// Compiles EPL text, through the cache when it is on.
        /// </summary>
        public static EPCompiled Compile(
            string epl,
            CompilerArguments arguments,
            Func<EPCompiled> compile)
        {
            var directory = Directory(arguments);
            if (directory == null || Bypass(arguments) || NamesSchemaResource(epl)) {
                return compile.Invoke();
            }

            var memo = IdentityMemoFile.For(directory);
            var build = StartNEsperBuild(memo);
            return Compile(CompileCacheKey.Of(epl, arguments, build), directory, memo, arguments, compile);
        }

        /// <summary>
        /// Compiles a module object, through the cache when it is on.
        /// </summary>
        public static EPCompiled Compile(
            Module module,
            CompilerArguments arguments,
            Func<EPCompiled> compile)
        {
            var directory = Directory(arguments);
            if (directory == null ||
                module == null ||
                module.UserObjectCompileTime != null ||
                Bypass(arguments) ||
                NamesSchemaResource(module)) {
                return compile.Invoke();
            }

            var memo = IdentityMemoFile.For(directory);
            var build = StartNEsperBuild(memo);
            return Compile(CompileCacheKey.Of(module, arguments, build), directory, memo, arguments, compile);
        }

        private static EPCompiled Compile(
            string key,
            string directory,
            IdentityMemoFile memo,
            CompilerArguments arguments,
            Func<EPCompiled> compile)
        {
            if (key == null) {
                return compile.Invoke();
            }

            var store = new CompileCacheStore(directory);
            var context = AssemblyLoadContext.CurrentContextualReflectionContext ?? AssemblyLoadContext.Default;
            var entries = store.Entries(key);
            for (var i = 0; i < entries.Count; i++) {
                var stored = store.Read(entries[i]);
                if (stored != null && Matches(stored.Manifest.Dependencies, context, memo)) {
                    // the entries are listed most recently used first, so the first needs no marking
                    if (i > 0) {
                        store.Touch(entries[i]);
                    }

                    return stored;
                }
            }

            var compiled = compile.Invoke();
            if (compiled.Manifest?.Dependencies != null && !ReadsDatabaseMetadata(arguments.Configuration)) {
                store.Store(key, compiled);
            }

            return compiled;
        }

        /// <summary>
        /// Starts working out NEsper's own build for the key on a pool thread, since in a fresh process that means
        /// reading the identity memo and the files of NEsper's assemblies, which can go on while the input and the
        /// configuration are encoded.  The returned function gives the result, waiting for it if it is being worked
        /// out, or working it out on the calling thread if no pool thread has taken it up yet.
        /// </summary>
        private static Func<IList<string>> StartNEsperBuild(IdentityMemoFile memo)
        {
            var build = new Lazy<IList<string>>(
                () => CompileCacheKey.NEsperBuild(memo),
                LazyThreadSafetyMode.ExecutionAndPublication);
            ThreadPool.UnsafeQueueUserWorkItem(
                _ => {
                    try {
                        _ = build.Value;
                    }
                    catch (Exception) {
                        // the caller sees the same failure when it asks for the value, and compiles without the cache
                    }
                },
                null);
            return () => build.Value;
        }

        /// <summary>
        /// Returns the cache directory when the cache is on, or null when it is off.
        /// </summary>
        /// <exception cref="EPCompileException">the cache is on and no directory is set</exception>
        private static string Directory(CompilerArguments arguments)
        {
            var settings = arguments.Configuration?.Compiler?.Cache;
            if (settings == null || !settings.Enabled) {
                return null;
            }

            if (string.IsNullOrWhiteSpace(settings.Directory)) {
                throw new EPCompileException(
                    "The compile cache is enabled but no cache directory is configured: set the compile cache's " +
                    "Directory, or turn the cache off");
            }

            return settings.Directory;
        }

        /// <summary>
        /// A compile whose output depends on something the key cannot see is compiled as without the cache, and not
        /// stored.
        /// </summary>
        private static bool Bypass(CompilerArguments arguments)
        {
            try {
                return SetsOutputOption(arguments.Options) ||
                       HasTransientConfiguration(arguments.Configuration) ||
                       NamesXmlSchemaResource(arguments.Configuration) ||
                       !HasDefaultCompileServices(arguments.Configuration);
            }
            catch (Exception ex) {
                Log.Debug("Compile cache: compiling without the cache: " + ex.Message);
                return true;
            }
        }

        /// <summary>
        /// Every compiler option except the path cache is a callback the key cannot see.
        /// </summary>
        private static bool SetsOutputOption(CompilerOptions options)
        {
            if (options == null) {
                return false;
            }

            foreach (var option in OUTPUT_OPTIONS) {
                if (option.GetValue(options) != null) {
                    return true;
                }
            }

            return false;
        }

        private static PropertyInfo[] OutputOptions()
        {
            var options = new List<PropertyInfo>();
            foreach (var property in typeof(CompilerOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
                if (property.CanRead &&
                    property.GetIndexParameters().Length == 0 &&
                    property.Name != nameof(CompilerOptions.PathCache)) {
                    options.Add(property);
                }
            }

            return options.ToArray();
        }

        private static bool HasTransientConfiguration(Configuration configuration)
        {
            var transients = configuration.Common.TransientConfiguration;
            return transients != null && transients.Count > 0;
        }

        /// <summary>
        /// An XML event type whose schema is named by resource reads a file or URL whose content the key cannot see.
        /// </summary>
        private static bool NamesXmlSchemaResource(Configuration configuration)
        {
            return configuration.Common.EventTypesXMLDOM.Values
                .Any(_ => !string.IsNullOrEmpty(_.SchemaResource));
        }

        /// <summary>
        /// EPL that may name an XML schema by resource (<c>@XMLSchema(SchemaResource=...)</c> on a
        /// <c>create xml schema</c>) reads a file or URL at compile time whose content the key cannot see.  The text is
        /// matched conservatively: any mention of the attribute name, in any letter case, compiles without the cache.
        /// </summary>
        private static bool NamesSchemaResource(string epl)
        {
            return epl != null && epl.IndexOf(SCHEMA_RESOURCE, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool NamesSchemaResource(Module module)
        {
            try {
                if (NamesSchemaResource(module.ModuleText)) {
                    return true;
                }

                if (module.Items == null) {
                    return false;
                }

                foreach (var item in module.Items) {
                    if (item == null) {
                        continue;
                    }

                    if (NamesSchemaResource(item.Expression) ||
                        (item.Model != null && NamesSchemaResource(item.Model.ToEPL()))) {
                        return true;
                    }
                }

                return false;
            }
            catch (Exception ex) {
                Log.Debug("Compile cache: compiling without the cache: " + ex.Message);
                return true;
            }
        }

        /// <summary>
        /// A compile that reads database metadata is not stored: the schema it read is in neither the key nor the
        /// dependency record.
        /// </summary>
        private static bool ReadsDatabaseMetadata(Configuration configuration)
        {
            return configuration.Common.DatabaseReferences.Count > 0;
        }

        /// <summary>
        /// The container services that can change compile output must be NEsper's defaults.
        /// </summary>
        private static bool HasDefaultCompileServices(Configuration configuration)
        {
            var container = configuration.Container;
            if (container == null) {
                return true;
            }

            var typeResolverProvider = container.Resolve<TypeResolverProvider>();
            if (typeResolverProvider?.GetType() != typeof(TypeResolverProviderDefault) ||
                typeResolverProvider.TypeResolver?.GetType() != typeof(TypeResolverDefault)) {
                return false;
            }

            var serializerFactory = container.Resolve<SerializerFactory>();
            if (serializerFactory?.GetType() != typeof(SerializerFactory)) {
                return false;
            }

            // the default provider gives no references; resolving it to ask would load Roslyn
            return container.Has<ContainerInitializer.DefaultMetadataReferenceProviderMarker>();
        }

        /// <summary>
        /// Whether every assembly of a stored record binds, in the given context, to the code it was compiled
        /// against: the same MVID, or else the same content identity.  The path modules are pinned by the key.
        /// </summary>
        private static bool Matches(
            EPCompiledDependencies record,
            AssemblyLoadContext context,
            IdentityMemoFile memo)
        {
            foreach (var dependency in record.Assemblies) {
                Assembly bound;
                try {
                    var name = new AssemblyName(dependency.Name);
                    if (dependency.Version != null && Version.TryParse(dependency.Version, out var version)) {
                        name.Version = version;
                    }

                    bound = context.LoadFromAssemblyName(name);
                }
                catch (Exception) {
                    return false;
                }

                if (bound == null) {
                    return false;
                }

                if (bound.ManifestModule.ModuleVersionId == dependency.Mvid) {
                    continue;
                }

                var identity = memo.Identity(bound);
                if (identity == null || identity != dependency.ContentIdentity) {
                    return false;
                }
            }

            return true;
        }
    }
} // end of namespace
