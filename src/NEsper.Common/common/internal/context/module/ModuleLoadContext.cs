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
using System.Runtime.Loader;

using com.espertech.esper.common.client;
using com.espertech.esper.compat;

namespace com.espertech.esper.common.@internal.context.module
{
    /// <summary>
    /// The load context of one owner (a deployment, a fire-and-forget query, a compile or a path-cache entry): a
    /// collectible assembly load context
    /// holding the owner's compiled assemblies, which are loaded on first use.  A reference from one of them to an
    /// assembly the owner does not hold binds to the parents (the owners it depends on), then to the default context.
    /// Disposing unloads the context; the owner disposes it once its assemblies are no longer used.
    /// </summary>
    public sealed class ModuleLoadContext : IDisposable
    {
        /// <summary>
        /// Prefix of the name of every module load context.
        /// </summary>
        public const string NAME_PREFIX = "module-load-context-";

        private readonly IDictionary<string, CompiledAssembly> _assemblies;
        private readonly IDictionary<string, CompiledAssembly> _typeToAssembly;
        private readonly IDictionary<string, Assembly> _loaded;
        private readonly List<ModuleLoadContext> _parents;
        private LoadContext _loadContext;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="name">the owner's name, used to name the load context</param>
        /// <param name="assemblies">the owner's compiled assemblies</param>
        /// <param name="fallback">optional resolver for references that neither this context, its parents nor the
        /// default context can bind</param>
        public ModuleLoadContext(
            string name,
            IEnumerable<CompiledAssembly> assemblies,
            AssemblyResolver fallback = null)
        {
            _assemblies = new Dictionary<string, CompiledAssembly>();
            _typeToAssembly = new Dictionary<string, CompiledAssembly>();
            foreach (var assembly in assemblies) {
                _assemblies[assembly.Name] = assembly;
                foreach (var typeName in assembly.TypeNames) {
                    _typeToAssembly.TryAdd(typeName, assembly);
                }
            }

            Name = NAME_PREFIX + name;
            _loaded = new Dictionary<string, Assembly>();
            _parents = new List<ModuleLoadContext>();
            _loadContext = new LoadContext(Name, this);
            if (fallback != null) {
                _loadContext.Resolving += (_, assemblyName) => fallback.Invoke(assemblyName);
            }
        }

        /// <summary>
        /// Returns the name of the load context.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Returns the assembly load context, or null once disposed.
        /// </summary>
        public AssemblyLoadContext AssemblyLoadContext => _loadContext;

        /// <summary>
        /// Adds a context that references from this one may bind to.  Parents are added before the owner's types are
        /// used: a reference that has already failed to bind is not retried.
        /// </summary>
        /// <param name="parent">the context of an owner this one depends on</param>
        public void AddParent(ModuleLoadContext parent)
        {
            lock (_parents) {
                if (parent != this && !_parents.Contains(parent)) {
                    _parents.Add(parent);
                }
            }
        }

        /// <summary>
        /// Adds compiled assemblies to the ones this context holds, for an owner that produces them as it goes (a
        /// compile).  An assembly already held under the same name is kept.
        /// </summary>
        /// <param name="assemblies">compiled assemblies</param>
        public void AddAll(IEnumerable<CompiledAssembly> assemblies)
        {
            lock (_loaded) {
                if (_loadContext == null) {
                    throw new IllegalStateException("Load context " + Name + " has been unloaded");
                }

                foreach (var assembly in assemblies) {
                    if (_assemblies.ContainsKey(assembly.Name)) {
                        continue;
                    }

                    _assemblies[assembly.Name] = assembly;
                    foreach (var typeName in assembly.TypeNames) {
                        _typeToAssembly.TryAdd(typeName, assembly);
                    }
                }
            }
        }

        /// <summary>
        /// Adds a compiled assembly to the ones this context holds.
        /// </summary>
        /// <param name="assembly">compiled assembly</param>
        public void Add(CompiledAssembly assembly)
        {
            AddAll(new[] { assembly });
        }

        /// <summary>
        /// Returns true if this context holds the named assembly.
        /// </summary>
        /// <param name="assemblyName">the simple assembly name</param>
        /// <returns>true if held</returns>
        public bool Contains(string assemblyName)
        {
            lock (_loaded) {
                return _assemblies.ContainsKey(assemblyName);
            }
        }

        /// <summary>
        /// Returns true if the named assembly has been loaded into this context.
        /// </summary>
        /// <param name="assemblyName">the simple assembly name</param>
        /// <returns>true if loaded</returns>
        public bool IsLoaded(string assemblyName)
        {
            lock (_loaded) {
                return _loaded.ContainsKey(assemblyName);
            }
        }

        /// <summary>
        /// Returns the named compiled assembly, or null if this context does not hold it.
        /// </summary>
        /// <param name="assemblyName">the simple assembly name</param>
        /// <returns>compiled assembly</returns>
        public CompiledAssembly Get(string assemblyName)
        {
            lock (_loaded) {
                return _assemblies.TryGetValue(assemblyName, out var compiled) ? compiled : null;
            }
        }

        /// <summary>
        /// Returns the named assembly, loading it into this context the first time; null if this context does not
        /// hold it.
        /// </summary>
        /// <param name="assemblyName">the simple assembly name</param>
        /// <returns>assembly</returns>
        public Assembly Load(string assemblyName)
        {
            var compiled = Get(assemblyName);
            return compiled == null ? null : Load(compiled);
        }

        /// <summary>
        /// Returns the assembly for one of this context's compiled assemblies, loading it the first time.
        /// </summary>
        /// <param name="compiled">the compiled assembly</param>
        /// <returns>assembly</returns>
        public Assembly Load(CompiledAssembly compiled)
        {
            lock (_loaded) {
                if (_loaded.TryGetValue(compiled.Name, out var assembly)) {
                    return assembly;
                }

                var loadContext = _loadContext ?? throw new IllegalStateException(
                    "Load context " + Name + " has been unloaded");
                using (loadContext.EnterContextualReflection()) {
                    using var stream = new MemoryStream(compiled.Image);
                    assembly = loadContext.LoadFromStream(stream);
                }

                _loaded[compiled.Name] = assembly;
                return assembly;
            }
        }

        /// <summary>
        /// Loads every assembly that has not been loaded yet.  Once the context is disposed no more can be loaded.
        /// </summary>
        public void LoadAll()
        {
            List<CompiledAssembly> assemblies;
            lock (_loaded) {
                assemblies = _assemblies.Values.ToList();
            }

            foreach (var compiled in assemblies) {
                Load(compiled);
            }
        }

        /// <summary>
        /// Returns a type exported by one of this context's assemblies (loading the assembly), or null if none
        /// exports it.  Parents are not consulted.
        /// </summary>
        /// <param name="typeName">full type name</param>
        /// <returns>type</returns>
        public Type FindType(string typeName)
        {
            CompiledAssembly compiled;
            lock (_loaded) {
                if (!_typeToAssembly.TryGetValue(typeName, out compiled)) {
                    return null;
                }
            }

            return Load(compiled).GetType(typeName, false, false);
        }

        /// <summary>
        /// Unloads the context.  Its assemblies are released too, so that a reference to this object that outlives the
        /// owner (for example a type resolver captured by a cache) does not keep the unloaded context alive.
        /// </summary>
        public void Dispose()
        {
            LoadContext loadContext;
            lock (_loaded) {
                loadContext = _loadContext;
                _loadContext = null;
                _loaded.Clear();
                _assemblies.Clear();
                _typeToAssembly.Clear();
            }

            lock (_parents) {
                _parents.Clear();
            }

            loadContext?.Unload();
        }

        /// <summary>
        /// Binds a reference made from this context: one of its own assemblies, else one held by a parent (or by a
        /// parent's parents), else null.
        /// </summary>
        private Assembly Bind(string assemblyName)
        {
            var own = Load(assemblyName);
            if (own != null) {
                return own;
            }

            List<ModuleLoadContext> parents;
            lock (_parents) {
                parents = _parents.ToList();
            }

            foreach (var parent in parents) {
                var assembly = parent.Bind(assemblyName);
                if (assembly != null) {
                    return assembly;
                }
            }

            return null;
        }

        /// <summary>
        /// Returns the copy of an assembly that is loaded in a context other than the default one and other than the
        /// given one, but only when the assembly is also loaded in the default context; null otherwise.  When the same
        /// assembly exists in both the default context and another one (for example a test runner's isolation
        /// context), the default fallback would silently bind the default copy, causing type identity mismatches.
        /// </summary>
        /// <param name="self">the context binding the reference</param>
        /// <param name="assemblyName">the simple assembly name</param>
        /// <returns>the non-default copy, or null to let the default context bind it</returns>
        public static Assembly FindSplitLoadCopy(
            AssemblyLoadContext self,
            string assemblyName)
        {
            var foundInDefault = false;
            Assembly nonDefaultMatch = null;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) {
                if (assembly.GetName().Name != assemblyName) {
                    continue;
                }

                var assemblyLoadContext = AssemblyLoadContext.GetLoadContext(assembly);
                if (assemblyLoadContext == AssemblyLoadContext.Default) {
                    foundInDefault = true;
                }
                else if (assemblyLoadContext != self) {
                    nonDefaultMatch = assembly;
                }
            }

            return foundInDefault ? nonDefaultMatch : null;
        }

        private sealed class LoadContext : AssemblyLoadContext
        {
            private readonly ModuleLoadContext _owner;

            public LoadContext(
                string name,
                ModuleLoadContext owner)
                : base(name, true)
            {
                _owner = owner;
            }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                var name = assemblyName.Name;
                if (name == null) {
                    return null;
                }

                return _owner.Bind(name) ?? FindSplitLoadCopy(this, name);
            }
        }
    }
} // end of namespace
