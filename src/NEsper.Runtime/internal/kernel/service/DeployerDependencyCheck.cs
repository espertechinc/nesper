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

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.collection;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.common.@internal.epl.lookupplansubord;
using com.espertech.esper.common.@internal.epl.script.core;
using com.espertech.esper.common.@internal.type;
using com.espertech.esper.common.@internal.util.identity;
using com.espertech.esper.compat;
using com.espertech.esper.compat.collections;
using com.espertech.esper.runtime.client;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Refuses to deploy a compiled module whose dependency record no longer matches what the deployment binds: an
    /// assembly that cannot be bound or binds to other code than the module was compiled against, a path object that is
    /// not deployed, or a path module deployed from a different compile.  It runs once the deployment's load context exists and before any of the
    /// module's generated code runs.  A module without a record (a file written before the record existed) is not
    /// checked.
    /// </summary>
    public static class DeployerDependencyCheck
    {
        /// <summary>
        /// The compiler's own assembly: the module's output never binds it, so it is not checked.
        /// </summary>
        private const string COMPILER_ASSEMBLY_NAME = "NEsper.Compiler";

        /// <summary>
        /// Checks a module's dependency record against what its deployment binds.
        /// </summary>
        /// <param name="rolloutItemNumber">rollout item number, or -1 for a single deploy</param>
        /// <param name="compiled">the compiled module</param>
        /// <param name="loadContext">the deployment's load context</param>
        /// <param name="earlierDeploymentIds">the deployment ids of the rollout items before this one, which supply
        /// path objects to it; empty for a single deploy</param>
        /// <param name="services">the runtime's services</param>
        /// <throws>EPDeployPreconditionException when an object the module uses is not deployed</throws>
        /// <throws>EPDeployException when another dependency does not match</throws>
        public static void Check(
            int rolloutItemNumber,
            EPCompiled compiled,
            ModuleLoadContext loadContext,
            ICollection<string> earlierDeploymentIds,
            EPServicesContext services)
        {
            var record = compiled.Manifest?.Dependencies;
            if (record == null) {
                return;
            }

            // the order matters: a path object that is not deployed at all is a precondition, and only when all are
            // deployed can a path module be deployed from a different compile
            CheckAssemblies(rolloutItemNumber, record, loadContext);
            CheckPathObjects(rolloutItemNumber, record, earlierDeploymentIds, services);
            CheckPathModules(rolloutItemNumber, record, services.DeploymentLoadContexts);
        }

        private static void CheckAssemblies(
            int rolloutItemNumber,
            EPCompiledDependencies record,
            ModuleLoadContext loadContext)
        {
            var assemblyLoadContext = loadContext.AssemblyLoadContext;
            foreach (var dependency in record.Assemblies) {
                if (dependency.Kind == EPCompiledAssemblyDependencyKind.NEsper &&
                    dependency.Name == COMPILER_ASSEMBLY_NAME) {
                    continue;
                }

                Assembly bound;
                try {
                    bound = assemblyLoadContext.LoadFromAssemblyName(ToAssemblyName(dependency));
                }
                catch (Exception) {
                    bound = null;
                }

                if (bound == null) {
                    throw new EPDeployException(
                        "Failed to deploy: the module was compiled against assembly '" + dependency.Name +
                        "' version " + dependency.Version + ", which cannot be loaded now; recompile the module " +
                        "against the assemblies the runtime loads",
                        rolloutItemNumber);
                }

                if (bound.ManifestModule.ModuleVersionId == dependency.Mvid) {
                    continue;
                }

                var identity = AssemblyIdentities.Of(bound);
                if (identity != null && identity == dependency.ContentIdentity) {
                    continue;
                }

                throw new EPDeployException(
                    "Failed to deploy: assembly '" + dependency.Name + "' version " + bound.GetName().Version +
                    " differs from the build the module was compiled against (version " + dependency.Version +
                    ", content identity " + (dependency.ContentIdentity ?? "none") + "; now " +
                    (identity ?? "none") + "); recompile the module against the assemblies the runtime loads",
                    rolloutItemNumber);
            }
        }

        /// <summary>
        /// Refuses a module that uses an object that is neither deployed nor supplied by an earlier item of the same
        /// rollout, with the exception that resolving the module's dependencies would raise.
        /// </summary>
        private static void CheckPathObjects(
            int rolloutItemNumber,
            EPCompiledDependencies record,
            ICollection<string> earlierDeploymentIds,
            EPServicesContext services)
        {
            foreach (var pathObject in record.PathObjects) {
                if (IsDeployed(pathObject, services)) {
                    continue;
                }

                if (earlierDeploymentIds.Count > 0) {
                    // The record ties this object to no path module (such as an index compiled into a compiler path), so
                    // it cannot tell whether an earlier item brings it.  Resolving the item's dependencies, once the
                    // earlier items' objects are in the path, refuses it when none did.
                    if (pathObject.SupplierIdentities.Count == 0) {
                        continue;
                    }

                    if (IsSuppliedByEarlierItem(
                            pathObject, record, earlierDeploymentIds, services.DeploymentLoadContexts)) {
                        continue;
                    }
                }

                var objectType = GetObjectType(pathObject.Kind);
                if (pathObject.Kind == EPCompiledPathObjectKind.PreconfiguredEventType ||
                    pathObject.Kind == EPCompiledPathObjectKind.PreconfiguredVariable) {
                    throw DeployerHelperResolver.MakePreconditionExceptionPreconfigured(
                        rolloutItemNumber,
                        objectType,
                        pathObject.Name);
                }

                throw DeployerHelperResolver.MakePreconditionExceptionPath(
                    rolloutItemNumber,
                    objectType,
                    new NameAndModule(pathObject.Name, pathObject.ModuleName));
            }
        }

        /// <summary>
        /// Refuses a module when a path module it was compiled against is not deployed as it was compiled.  The objects
        /// the module uses are deployed, so they come from a different compile.
        /// </summary>
        private static void CheckPathModules(
            int rolloutItemNumber,
            EPCompiledDependencies record,
            DeploymentLoadContexts deploymentLoadContexts)
        {
            foreach (var pathModule in record.PathModules) {
                var first = pathModule.AssemblyNames.FirstOrDefault();
                var identity = first == null ? null : deploymentLoadContexts.FindDeploymentIdentity(first);
                if (identity != pathModule.Identity) {
                    throw new EPDeployException(
                        "Failed to deploy: the module was compiled against a different compile of a module on its " +
                        "path than the one deployed: path module '" + pathModule.DisplayName + "' is not deployed " +
                        "as it was compiled; deploy the compile the module was compiled against, or recompile the " +
                        "module against the current path",
                        rolloutItemNumber);
                }
            }
        }

        private static bool IsSuppliedByEarlierItem(
            EPCompiledPathObjectDependency pathObject,
            EPCompiledDependencies record,
            ICollection<string> earlierDeploymentIds,
            DeploymentLoadContexts deploymentLoadContexts)
        {
            foreach (var pathModule in record.PathModules) {
                if (pathModule.AssemblyNames.Count == 0 ||
                    !pathObject.SupplierIdentities.Contains(pathModule.Identity)) {
                    continue;
                }

                var deployment = deploymentLoadContexts.FindDeployment(pathModule.AssemblyNames[0]);
                if (deployment != null &&
                    deployment.Value.Value == pathModule.Identity &&
                    earlierDeploymentIds.Contains(deployment.Value.Key)) {
                    return true;
                }
            }

            return false;
        }

        private static bool IsDeployed(
            EPCompiledPathObjectDependency pathObject,
            EPServicesContext services)
        {
            var name = pathObject.Name;
            var moduleName = pathObject.ModuleName;
            switch (pathObject.Kind) {
                case EPCompiledPathObjectKind.PreconfiguredEventType:
                    return services.EventTypeRepositoryBus.GetTypeByName(name) != null;

                case EPCompiledPathObjectKind.PreconfiguredVariable:
                    return services.ConfigSnapshot.Common.Variables.Get(name) != null;

                case EPCompiledPathObjectKind.NamedWindow:
                    return services.NamedWindowPathRegistry.GetDeploymentId(name, moduleName) != null;

                case EPCompiledPathObjectKind.Table:
                    return services.TablePathRegistry.GetDeploymentId(name, moduleName) != null;

                case EPCompiledPathObjectKind.EventType:
                    return services.EventTypePathRegistry.GetDeploymentId(name, moduleName) != null;

                case EPCompiledPathObjectKind.Variable:
                    return services.VariablePathRegistry.GetDeploymentId(name, moduleName) != null;

                case EPCompiledPathObjectKind.Context:
                    return services.ContextPathRegistry.GetDeploymentId(name, moduleName) != null;

                case EPCompiledPathObjectKind.DeclaredExpression:
                    return services.ExprDeclaredPathRegistry.GetDeploymentId(name, moduleName) != null;

                case EPCompiledPathObjectKind.Script:
                    return services.ScriptPathRegistry.GetDeploymentId(
                        new NameAndParamNum(name, pathObject.ParameterCount),
                        moduleName) != null;

                case EPCompiledPathObjectKind.Index:
                    return GetIndexMetadata(pathObject, services)?.GetIndexDeploymentId(name) != null;

                case EPCompiledPathObjectKind.Class:
                    return services.ClassProvidedPathRegistry.GetDeploymentId(name, moduleName) != null;

                default:
                    throw new IllegalStateException("Unrecognized path object kind " + pathObject.Kind);
            }
        }

        /// <summary>
        /// Returns the index metadata of an index's named window or table, or null when that is not deployed.
        /// </summary>
        private static EventTableIndexMetadata GetIndexMetadata(
            EPCompiledPathObjectDependency index,
            EPServicesContext services)
        {
            return index.InfraKind == EPCompiledPathObjectKind.NamedWindow
                ? services.NamedWindowPathRegistry.GetWithModule(index.InfraName, index.InfraModuleName)?.IndexMetadata
                : services.TablePathRegistry.GetWithModule(index.InfraName, index.InfraModuleName)?.IndexMetadata;
        }

        private static PathRegistryObjectType GetObjectType(EPCompiledPathObjectKind kind)
        {
            switch (kind) {
                case EPCompiledPathObjectKind.PreconfiguredEventType:
                case EPCompiledPathObjectKind.EventType:
                    return PathRegistryObjectType.EVENTTYPE;

                case EPCompiledPathObjectKind.PreconfiguredVariable:
                case EPCompiledPathObjectKind.Variable:
                    return PathRegistryObjectType.VARIABLE;

                case EPCompiledPathObjectKind.NamedWindow:
                    return PathRegistryObjectType.NAMEDWINDOW;

                case EPCompiledPathObjectKind.Table:
                    return PathRegistryObjectType.TABLE;

                case EPCompiledPathObjectKind.Context:
                    return PathRegistryObjectType.CONTEXT;

                case EPCompiledPathObjectKind.DeclaredExpression:
                    return PathRegistryObjectType.EXPRDECL;

                case EPCompiledPathObjectKind.Script:
                    return PathRegistryObjectType.SCRIPT;

                case EPCompiledPathObjectKind.Index:
                    return PathRegistryObjectType.INDEX;

                case EPCompiledPathObjectKind.Class:
                    return PathRegistryObjectType.CLASSPROVIDED;

                default:
                    throw new IllegalStateException("Unrecognized path object kind " + kind);
            }
        }

        private static AssemblyName ToAssemblyName(EPCompiledAssemblyDependency dependency)
        {
            var name = new AssemblyName(dependency.Name);
            if (dependency.Version != null && Version.TryParse(dependency.Version, out var version)) {
                name.Version = version;
            }

            return name;
        }
    }
} // end of namespace
