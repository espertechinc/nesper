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
using com.espertech.esper.common.@internal.compile.compiler;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.compat;

namespace com.espertech.esper.runtime.@internal.kernel.service
{
    /// <summary>
    /// The load contexts of a runtime's deployments, by deployment id.  A deployment's context is created when it is
    /// deployed (or recovered, or rolled out) and disposed when it is undeployed, when deploying it fails, or when the
    /// runtime is destroyed.
    /// </summary>
    public class DeploymentLoadContexts : IDisposable
    {
        private readonly IDictionary<string, ModuleLoadContext> _contexts = new Dictionary<string, ModuleLoadContext>();

        /// <summary>
        /// Binds a reference that no deployment holds.
        /// </summary>
        private readonly AssemblyResolver _fallback;

        /// <summary>
        /// The compiled module of each deployment, held while it is deployed.  Compiles against the runtime path
        /// reference its assemblies (<see cref="CompiledAssemblies"/>).
        /// </summary>
        private readonly IDictionary<string, EPCompiled> _compileds = new Dictionary<string, EPCompiled>();

        /// <summary>
        /// The identity of each deployment's compiled output, computed the first time a dependency check or a compile
        /// asks for it, and dropped with the deployment's context.
        /// </summary>
        private readonly IDictionary<string, string> _identities = new Dictionary<string, string>();

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="fallback">binds a reference that neither a deployment's own context, its dependencies nor the
        /// default context can bind; may be null</param>
        public DeploymentLoadContexts(AssemblyResolver fallback)
        {
            _fallback = fallback;
        }

        /// <summary>
        /// Creates the load context of a deployment.
        /// </summary>
        /// <param name="deploymentId">deployment id</param>
        /// <param name="compiled">the deployment's compiled module</param>
        /// <returns>load context</returns>
        public ModuleLoadContext Create(
            string deploymentId,
            EPCompiled compiled)
        {
            var context = new ModuleLoadContext(deploymentId, compiled.CompiledAssemblies, _fallback);
            lock (_contexts) {
                if (_contexts.ContainsKey(deploymentId)) {
                    context.Dispose();
                    throw new IllegalStateException("Deployment '" + deploymentId + "' already has a load context");
                }

                _contexts[deploymentId] = context;
                _compileds[deploymentId] = compiled;
            }

            return context;
        }

        /// <summary>
        /// Returns the load context of a deployment.
        /// </summary>
        /// <param name="deploymentId">deployment id</param>
        /// <returns>load context</returns>
        public ModuleLoadContext Get(string deploymentId)
        {
            lock (_contexts) {
                if (!_contexts.TryGetValue(deploymentId, out var context)) {
                    throw new IllegalStateException("Deployment '" + deploymentId + "' has no load context");
                }

                return context;
            }
        }

        /// <summary>
        /// Makes the contexts of a deployment's dependencies parents of its own context, so that references to their
        /// assemblies bind to the copies they have loaded.
        /// </summary>
        /// <param name="deploymentId">deployment id</param>
        /// <param name="deploymentIdDependencies">the deployment ids it depends on</param>
        public void AddDependencies(
            string deploymentId,
            IEnumerable<string> deploymentIdDependencies)
        {
            lock (_contexts) {
                if (!_contexts.TryGetValue(deploymentId, out var context)) {
                    return;
                }

                foreach (var dependency in deploymentIdDependencies) {
                    if (_contexts.TryGetValue(dependency, out var parent)) {
                        context.AddParent(parent);
                    }
                }
            }
        }

        /// <summary>
        /// Binds a reference to an assembly of a deployment, for an owner (a fire-and-forget query) that does not know
        /// which deployments it depends on.  A copy that is already loaded is preferred; a reference that no
        /// deployment holds goes to the fallback.
        /// </summary>
        /// <param name="assemblyName">assembly name</param>
        /// <returns>assembly, or null if it cannot be bound</returns>
        public Assembly Resolve(AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (name == null) {
                return null;
            }

            List<ModuleLoadContext> candidates;
            lock (_contexts) {
                candidates = _contexts.Values.Where(_ => _.Contains(name)).ToList();
            }

            var context = candidates.FirstOrDefault(_ => _.IsLoaded(name)) ?? candidates.FirstOrDefault();
            return context?.Load(name) ?? _fallback?.Invoke(assemblyName);
        }

        /// <summary>
        /// Returns a snapshot of the load contexts of all deployments, for compiles against the runtime path: a
        /// compile binds references to deployed assemblies through these instead of loading its own copies.
        /// </summary>
        public IReadOnlyList<ModuleLoadContext> LoadContexts {
            get {
                lock (_contexts) {
                    return _contexts.Values.ToList();
                }
            }
        }

        /// <summary>
        /// Returns a snapshot of the compiled assemblies of all deployments, for compiles against the runtime path.
        /// </summary>
        public IReadOnlyList<CompiledAssembly> CompiledAssemblies {
            get {
                lock (_contexts) {
                    return _compileds.Values.SelectMany(_ => _.CompiledAssemblies).ToList();
                }
            }
        }

        /// <summary>
        /// Returns a snapshot of the compiled assemblies of each deployment, by deployment id, for compiles against
        /// the runtime path: a compile records the deployments it uses in its dependency record.
        /// </summary>
        public IReadOnlyDictionary<string, IReadOnlyList<CompiledAssembly>> DeploymentAssemblies {
            get {
                lock (_contexts) {
                    return _compileds.ToDictionary(
                        _ => _.Key,
                        _ => (IReadOnlyList<CompiledAssembly>) _.Value.CompiledAssemblies.ToList());
                }
            }
        }

        /// <summary>
        /// Returns the identity of the compiled output of the deployment whose context holds the named assembly, or
        /// null when no deployment holds it.  The identity is computed once per deployment.
        /// </summary>
        /// <param name="assemblyName">the simple name of one of the deployment's compiled assemblies</param>
        /// <returns>identity, or null</returns>
        public string FindDeploymentIdentity(string assemblyName)
        {
            return FindDeployment(assemblyName)?.Value;
        }

        /// <summary>
        /// Returns the deployment whose context holds the named assembly, as its deployment id and the identity of its
        /// compiled output, or null when no deployment holds it.  The identity is computed once per deployment.
        /// </summary>
        /// <param name="assemblyName">the simple name of one of the deployment's compiled assemblies</param>
        /// <returns>deployment id and identity, or null</returns>
        public KeyValuePair<string, string>? FindDeployment(string assemblyName)
        {
            string deploymentId;
            EPCompiled compiled;
            lock (_contexts) {
                var found = _contexts.FirstOrDefault(_ => _.Value.Contains(assemblyName));
                if (found.Key == null || !_compileds.TryGetValue(found.Key, out compiled)) {
                    return null;
                }

                deploymentId = found.Key;
                if (_identities.TryGetValue(deploymentId, out var known)) {
                    return new KeyValuePair<string, string>(deploymentId, known);
                }
            }

            var identity = CompileDependencyCollector.PathUnitIdentity(compiled.CompiledAssemblies);
            lock (_contexts) {
                if (_compileds.TryGetValue(deploymentId, out var current) && current == compiled) {
                    _identities[deploymentId] = identity;
                }
            }

            return new KeyValuePair<string, string>(deploymentId, identity);
        }

        /// <summary>
        /// Removes and unloads the load context of a deployment, if it has one.
        /// </summary>
        /// <param name="deploymentId">deployment id</param>
        public void Remove(string deploymentId)
        {
            ModuleLoadContext context;
            lock (_contexts) {
                if (!_contexts.TryGetValue(deploymentId, out context)) {
                    return;
                }

                _contexts.Remove(deploymentId);
                _compileds.Remove(deploymentId);
                _identities.Remove(deploymentId);
            }

            context.Dispose();
        }

        /// <summary>
        /// Unloads the load contexts of all deployments.
        /// </summary>
        public void Dispose()
        {
            List<ModuleLoadContext> contexts;
            lock (_contexts) {
                contexts = _contexts.Values.ToList();
                _contexts.Clear();
                _compileds.Clear();
                _identities.Clear();
            }

            foreach (var context in contexts) {
                context.Dispose();
            }
        }
    }
} // end of namespace
