///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.compile.compiler;
using com.espertech.esper.common.@internal.compile.stage3;
using com.espertech.esper.common.@internal.util.identity;
using com.espertech.esper.compat;
using com.espertech.esper.compat.collections;
using com.espertech.esper.compat.logging;

namespace com.espertech.esper.compiler.@internal.util
{
    /// <summary>
    /// Builds a compiled module's dependency record: every application assembly its output binds to or was shaped by,
    /// NEsper's own build, and every path module and path object it uses.  Each assembly is the one that the load context the compile
    /// resolves types from binds by name, which is what the generated code will bind.  The compile's own generated
    /// assemblies, and those of path modules, are never assembly entries.
    /// </summary>
    public static class CompileDependencyRecorder
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(CompileDependencyRecorder));

        private static readonly string[] NESPER_ASSEMBLY_NAMES = {
            "NEsper.Common", "NEsper.Compat", "NEsper.Compiler"
        };

        private static readonly Lazy<string> SHARED_FRAMEWORK_ROOT = new Lazy<string>(FindSharedFrameworkRoot);

        /// <summary>
        /// Builds the record of a compile.
        /// </summary>
        /// <param name="services">the compile's services</param>
        /// <param name="artifacts">the compile's own compiled assemblies</param>
        /// <returns>record, or null when the compile collected nothing (a fire-and-forget query)</returns>
        public static EPCompiledDependencies Record(
            ModuleCompileTimeServices services,
            ICollection<CompiledAssembly> artifacts)
        {
            var collector = services.DependencyCollector;
            if (collector == null) {
                return null;
            }

            var context = AssemblyLoadContext.CurrentContextualReflectionContext ?? AssemblyLoadContext.Default;

            // the assemblies the compile met: those its images reference, and those of the types it resolved
            var referenced = new Dictionary<string, AssemblyName>();
            foreach (var artifact in artifacts) {
                foreach (var reference in ReadAssemblyReferences(artifact.Image)) {
                    referenced.TryAdd(reference.Name, reference);
                }
            }

            var met = new Dictionary<string, Assembly>();
            var walked = new HashSet<Type>();
            foreach (var type in collector.Types) {
                Walk(type, walked, met);
            }

            foreach (var eventType in UsedEventTypes(services)) {
                Walk(eventType.UnderlyingType, walked, met);
                foreach (var descriptor in eventType.PropertyDescriptors) {
                    Walk(descriptor.PropertyType, walked, met);
                }
            }

            foreach (var nesper in new[] {
                         typeof(EPCompiled).Assembly, typeof(TypeResolver).Assembly, typeof(CompileDependencyRecorder).Assembly
                     }) {
                met[nesper.GetName().Name] = nesper;
            }

            var names = new SortedSet<string>(StringComparer.Ordinal);
            names.UnionWith(referenced.Keys);
            names.UnionWith(met.Keys);
            names.RemoveWhere(CompiledAssembly.IsCompiledAssemblyName);

            var assemblies = new List<EPCompiledAssemblyDependency>();
            foreach (var name in names) {
                met.TryGetValue(name, out var metAssembly);
                var bound = Bind(context, name, referenced.TryGetValue(name, out var reference) ? reference : null);
                Assembly recorded;
                if (bound == null) {
                    recorded = metAssembly ?? FindLoaded(name);
                    if (recorded == null) {
                        Log.Warn(
                            "Assembly '" + name + "' that the compiled module references cannot be bound and is not " +
                            "recorded in its dependency record");
                        continue;
                    }

                    Log.Warn(
                        "Assembly '" + recorded.FullName + "' cannot be bound by name from the compile's load " +
                        "context; it is recorded as the compile met it, and deploying the module needs it bindable");
                }
                else {
                    recorded = bound;
                    if (metAssembly != null && metAssembly != bound &&
                        metAssembly.ManifestModule.ModuleVersionId != bound.ManifestModule.ModuleVersionId) {
                        Log.Warn(
                            "The compile met assembly '" + metAssembly.FullName + "' (" + Describe(metAssembly) +
                            ") but its name binds to another copy (" + Describe(bound) + "); the bound copy is " +
                            "recorded");
                    }
                }

                var isNEsper = NESPER_ASSEMBLY_NAMES.Contains(name);
                if (!isNEsper && IsSharedFramework(recorded)) {
                    continue;
                }

                assemblies.Add(
                    new EPCompiledAssemblyDependency(
                        name,
                        recorded.GetName().Version?.ToString(),
                        recorded.ManifestModule.ModuleVersionId,
                        AssemblyIdentities.Of(recorded),
                        isNEsper ? EPCompiledAssemblyDependencyKind.NEsper : EPCompiledAssemblyDependencyKind.Application));
            }

            var used = (collector.UsedPathObjects?.Invoke() ??
                        Enumerable.Empty<Pair<string, EPCompiledPathObjectDependency>>()).ToList();
            return new EPCompiledDependencies(
                assemblies,
                PathModules(collector, used, referenced.Keys),
                PathObjects(collector, used));
        }

        /// <summary>
        /// Returns the used objects, each with the identity of every path unit that may supply it.  Path units can
        /// share a deployment id, and then all of them are named.
        /// </summary>
        private static IList<EPCompiledPathObjectDependency> PathObjects(
            CompileDependencyCollector collector,
            IEnumerable<Pair<string, EPCompiledPathObjectDependency>> used)
        {
            return used
                .Select(
                    pair => new EPCompiledPathObjectDependency(
                        pair.Second.Kind,
                        pair.Second.Name,
                        pair.Second.ModuleName,
                        pair.Second.ParameterCount,
                        pair.Second.InfraKind,
                        pair.Second.InfraName,
                        pair.Second.InfraModuleName,
                        collector.GetPathUnits(pair.First)
                            .Where(_ => _.Assemblies.Count > 0)
                            .Select(_ => _.Identity)
                            .Distinct()
                            .ToList()))
                .ToList();
        }

        private static IList<EPCompiledPathDependency> PathModules(
            CompileDependencyCollector collector,
            IEnumerable<Pair<string, EPCompiledPathObjectDependency>> used,
            ICollection<string> referencedNames)
        {
            var units = new List<CompileDependencyCollector.PathUnit>();
            foreach (var pair in used) {
                foreach (var unit in collector.GetPathUnits(pair.First)) {
                    unit.ModuleName ??= pair.Second.ModuleName;
                    if (!units.Contains(unit)) {
                        units.Add(unit);
                    }
                }
            }

            foreach (var unit in collector.AllPathUnits) {
                if (!units.Contains(unit) && unit.Assemblies.Any(_ => referencedNames.Contains(_.Name))) {
                    units.Add(unit);
                }
            }

            return units
                .Where(_ => _.Assemblies.Count > 0)
                .Select(_ => new EPCompiledPathDependency(_.ModuleName, _.Identity, _.Assemblies.Select(a => a.Name).ToList()))
                .GroupBy(_ => _.Identity)
                .Select(_ => _.First())
                .OrderBy(_ => _.Identity, StringComparer.Ordinal)
                .ToList();
        }

        private static IEnumerable<EventType> UsedEventTypes(ModuleCompileTimeServices services)
        {
            var dependencies = services.ModuleDependencies;
            var result = new List<EventType>();
            foreach (var name in dependencies.PublicEventTypes.ToList()) {
                var type = services.EventTypeRepositoryPreconfigured.GetTypeByName(name);
                if (type != null) {
                    result.Add(type);
                }
            }

            foreach (var item in dependencies.PathEventTypes.ToList()) {
                var type = services.EventTypeCompileTimeResolver.Path.GetWithModule(item.Name, item.ModuleName);
                if (type != null) {
                    result.Add(type);
                }
            }

            result.AddRange(services.EventTypeCompileTimeRegistry.NewTypesAdded);
            return result;
        }

        /// <summary>
        /// Walks a type to the root: the type, its element and generic argument types, its base types and interfaces.
        /// The assembly of each, except generated ones, is met.  The walk goes on through a generated type, so that an
        /// application base type of an inlined class is met.
        /// </summary>
        private static void Walk(
            Type type,
            ISet<Type> walked,
            IDictionary<string, Assembly> met)
        {
            while (type != null && (type.HasElementType)) {
                type = type.GetElementType();
            }

            if (type == null || type.IsGenericParameter || !walked.Add(type)) {
                return;
            }

            if (type.IsGenericType && !type.IsGenericTypeDefinition) {
                foreach (var argument in type.GetGenericArguments()) {
                    Walk(argument, walked, met);
                }

                Walk(type.GetGenericTypeDefinition(), walked, met);
                return;
            }

            var assembly = type.Assembly;
            if (IsSharedFramework(assembly)) {
                return;
            }

            var name = assembly.GetName().Name;
            if (name != null && !CompiledAssembly.IsCompiledAssemblyName(name)) {
                met.TryAdd(name, assembly);
            }

            Walk(type.BaseType, walked, met);
            foreach (var implemented in type.GetInterfaces()) {
                Walk(implemented, walked, met);
            }
        }

        private static Assembly Bind(
            AssemblyLoadContext context,
            string name,
            AssemblyName reference)
        {
            try {
                return context.LoadFromAssemblyName(reference ?? new AssemblyName(name));
            }
            catch (Exception) {
                if (reference == null) {
                    return null;
                }
            }

            try {
                return context.LoadFromAssemblyName(new AssemblyName(name));
            }
            catch (Exception) {
                return null;
            }
        }

        private static Assembly FindLoaded(string name)
        {
            return AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(_ => _.GetName().Name == name);
        }

        private static string Describe(Assembly assembly)
        {
            return "MVID " + assembly.ManifestModule.ModuleVersionId + ", load context " +
                   AssemblyLoadContext.GetLoadContext(assembly)?.Name;
        }

        private static IEnumerable<AssemblyName> ReadAssemblyReferences(byte[] image)
        {
            var result = new List<AssemblyName>();
            using var peReader = new PEReader(new MemoryStream(image, false));
            if (!peReader.HasMetadata) {
                return result;
            }

            var reader = peReader.GetMetadataReader();
            foreach (var handle in reader.AssemblyReferences) {
                var reference = reader.GetAssemblyReference(handle);
                var name = new AssemblyName(reader.GetString(reference.Name)) {
                    Version = reference.Version
                };
                result.Add(name);
            }

            return result;
        }

        /// <summary>
        /// Returns true for an assembly of the shared framework that the target framework pins.  When the application
        /// does not run on a shared framework (a self-contained or single-file publish), nothing is framework.
        /// </summary>
        private static bool IsSharedFramework(Assembly assembly)
        {
            var root = SHARED_FRAMEWORK_ROOT.Value;
            if (root == null || assembly.IsDynamic) {
                return false;
            }

            string location;
            try {
                location = assembly.Location;
            }
            catch (NotSupportedException) {
                return false;
            }

            return !string.IsNullOrEmpty(location) && location.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        private static string FindSharedFrameworkRoot()
        {
            try {
                var location = typeof(object).Assembly.Location;
                if (string.IsNullOrEmpty(location)) {
                    return null;
                }

                var versionDirectory = new FileInfo(location).Directory;
                var frameworkDirectory = versionDirectory?.Parent;
                var sharedDirectory = frameworkDirectory?.Parent;
                if (frameworkDirectory?.Name != "Microsoft.NETCore.App" || sharedDirectory?.Name != "shared") {
                    return null;
                }

                return sharedDirectory.FullName.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            }
            catch (Exception) {
                return null;
            }
        }
    }
} // end of namespace
