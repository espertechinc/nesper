///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Linq;
using System.Reflection;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.common.@internal.util.identity;
using com.espertech.esper.runtime.client;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// Refuses to deploy a compiled module whose dependency record no longer matches what the deployment binds: an
    /// assembly that cannot be bound or binds to other code than the module was compiled against, or a path module
    /// that is no longer deployed as it was.  It runs once the deployment's load context exists and before any of the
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
        /// <param name="deploymentLoadContexts">the runtime's deployments' load contexts</param>
        /// <throws>EPDeployException when a dependency does not match</throws>
        public static void Check(
            int rolloutItemNumber,
            EPCompiled compiled,
            ModuleLoadContext loadContext,
            DeploymentLoadContexts deploymentLoadContexts)
        {
            var record = compiled.Manifest?.Dependencies;
            if (record == null) {
                return;
            }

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

            foreach (var pathModule in record.PathModules) {
                var first = pathModule.AssemblyNames.FirstOrDefault();
                var identity = first == null ? null : deploymentLoadContexts.FindDeploymentIdentity(first);
                if (identity == null) {
                    throw new EPDeployException(
                        "Failed to deploy: the module was compiled against path module '" + pathModule.DisplayName +
                        "', which is not deployed as it was compiled (it was undeployed or recompiled); recompile " +
                        "the module against the current path",
                        rolloutItemNumber);
                }

                if (identity != pathModule.Identity) {
                    throw new EPDeployException(
                        "Failed to deploy: path module '" + pathModule.DisplayName +
                        "' differs from the build the module was compiled against; recompile the module against " +
                        "the current path",
                        rolloutItemNumber);
                }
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
