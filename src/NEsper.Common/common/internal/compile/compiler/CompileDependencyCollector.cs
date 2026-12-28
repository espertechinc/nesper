///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

using com.espertech.esper.common.client;
using com.espertech.esper.compat.collections;

namespace com.espertech.esper.common.@internal.compile.compiler
{
    /// <summary>
    /// Collects, during one compile, what the compiled module's dependency record is built from: the types the compile
    /// resolved (imported, plug-in and event classes, classes whose static fields it read), the path units it was
    /// given, and a way to tell which path units the module uses.
    /// </summary>
    public class CompileDependencyCollector
    {
        private readonly ConcurrentDictionary<Type, bool> _types = new ConcurrentDictionary<Type, bool>();
        private readonly IDictionary<string, List<PathUnit>> _pathUnits = new Dictionary<string, List<PathUnit>>();
        private readonly List<PathUnit> _allPathUnits = new List<PathUnit>();

        /// <summary>
        /// Returns the path objects and pre-configured objects the module uses, in the order a deployment looks them up,
        /// each with the deployment id its path registry tags it with (null when it has none) and without supplier
        /// identities; set by the compiler once the path registries are built.
        /// </summary>
        public Func<IEnumerable<Pair<string, EPCompiledPathObjectDependency>>> UsedPathObjects { get; set; }

        /// <summary>
        /// Records a type the compile resolved.
        /// </summary>
        /// <param name="type">type, ignored when null</param>
        public void AddType(Type type)
        {
            if (type != null) {
                _types.TryAdd(type, true);
            }
        }

        /// <summary>
        /// Returns the types recorded so far.
        /// </summary>
        public ICollection<Type> Types => _types.Keys.ToList();

        /// <summary>
        /// Records a path unit given to the compile, under the deployment id its path objects are tagged with.
        /// </summary>
        /// <param name="deploymentId">deployment id</param>
        /// <param name="moduleName">module name, or null when unknown or unnamed</param>
        /// <param name="assemblies">the unit's compiled assemblies</param>
        public void AddPathUnit(
            string deploymentId,
            string moduleName,
            IEnumerable<CompiledAssembly> assemblies)
        {
            var unit = new PathUnit(moduleName, assemblies);
            lock (_pathUnits) {
                if (!_pathUnits.TryGetValue(deploymentId, out var units)) {
                    units = new List<PathUnit>();
                    _pathUnits[deploymentId] = units;
                }

                units.Add(unit);
                _allPathUnits.Add(unit);
            }
        }

        /// <summary>
        /// Returns the path units recorded under a deployment id; empty when none.
        /// </summary>
        /// <param name="deploymentId">deployment id</param>
        /// <returns>units</returns>
        public IList<PathUnit> GetPathUnits(string deploymentId)
        {
            lock (_pathUnits) {
                return deploymentId != null && _pathUnits.TryGetValue(deploymentId, out var units)
                    ? units.ToList()
                    : new List<PathUnit>();
            }
        }

        /// <summary>
        /// Returns every path unit given to the compile, in path order.
        /// </summary>
        public IList<PathUnit> AllPathUnits {
            get {
                lock (_pathUnits) {
                    return _allPathUnits.ToList();
                }
            }
        }

        /// <summary>
        /// Returns the identity of a path unit's compiled output: the SHA-256, as lower-case hex, over its compiled
        /// assemblies in name order, each name and image.
        /// </summary>
        /// <param name="assemblies">compiled assemblies</param>
        /// <returns>identity</returns>
        public static string PathUnitIdentity(IEnumerable<CompiledAssembly> assemblies)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var assembly in assemblies.OrderBy(_ => _.Name, StringComparer.Ordinal)) {
                var name = Encoding.UTF8.GetBytes(assembly.Name);
                sha.AppendData(BitConverter.GetBytes(name.Length));
                sha.AppendData(name);
                sha.AppendData(BitConverter.GetBytes(assembly.Image.Length));
                sha.AppendData(assembly.Image);
            }

            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        /// <summary>
        /// A path unit given to a compile: a compiled module of the compiler path, or a deployment of a runtime path.
        /// </summary>
        public sealed class PathUnit
        {
            private readonly Lazy<string> _identity;

            internal PathUnit(
                string moduleName,
                IEnumerable<CompiledAssembly> assemblies)
            {
                ModuleName = moduleName;
                Assemblies = assemblies.OrderBy(_ => _.Name, StringComparer.Ordinal).ToList();
                _identity = new Lazy<string>(() => PathUnitIdentity(Assemblies));
            }

            /// <summary>
            /// Returns the module name, or null when unknown or unnamed.
            /// </summary>
            public string ModuleName { get; set; }

            /// <summary>
            /// Returns the compiled assemblies, in name order.
            /// </summary>
            public IList<CompiledAssembly> Assemblies { get; }

            /// <summary>
            /// Returns the identity of the unit's compiled output.
            /// </summary>
            public string Identity => _identity.Value;
        }
    }
} // end of namespace
