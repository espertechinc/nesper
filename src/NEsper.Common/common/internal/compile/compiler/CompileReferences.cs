///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;
using System.Linq;

using com.espertech.esper.common.client;

using Microsoft.CodeAnalysis;

namespace com.espertech.esper.common.@internal.compile.compiler
{
    /// <summary>
    /// The compiled assemblies one compile may reference: those of its path (the path's compiled modules and the
    /// deployments behind a runtime path) and those the compile itself has produced so far.  Roslyn sees these and
    /// the core assemblies, nothing else, so the result of a compile does not depend on which other compiles happen
    /// to still be in memory.  Statements compile concurrently, so this is thread-safe.
    /// </summary>
    public class CompileReferences
    {
        private readonly IDictionary<string, CompiledAssembly> _assemblies = new Dictionary<string, CompiledAssembly>();

        /// <summary>
        /// Adds assemblies; an assembly already present by name is kept.
        /// </summary>
        /// <param name="assemblies">assemblies</param>
        public void AddAll(IEnumerable<CompiledAssembly> assemblies)
        {
            lock (_assemblies) {
                foreach (var assembly in assemblies) {
                    if (!_assemblies.ContainsKey(assembly.Name)) {
                        _assemblies[assembly.Name] = assembly;
                    }
                }
            }
        }

        /// <summary>
        /// Adds an assembly; an assembly already present by name is kept.
        /// </summary>
        /// <param name="assembly">assembly</param>
        public void Add(CompiledAssembly assembly)
        {
            AddAll(new[] { assembly });
        }

        /// <summary>
        /// Returns a snapshot of the metadata references of the assemblies.
        /// </summary>
        public IList<MetadataReference> MetadataReferences {
            get {
                List<CompiledAssembly> assemblies;
                lock (_assemblies) {
                    assemblies = _assemblies.Values.ToList();
                }

                return assemblies.Select(CompiledAssemblyMetadataReferences.Get).ToList();
            }
        }
    }
} // end of namespace
