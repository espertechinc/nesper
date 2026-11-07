///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Collections.Generic;

using com.espertech.esper.common.client;

namespace com.espertech.esper.common.@internal.compile.compiler
{
    public class CompilerAbstractionArtifactCollectionImpl : CompilerAbstractionArtifactCollection
    {
        private readonly Dictionary<string, CompiledAssembly> _artifacts = new Dictionary<string, CompiledAssembly>();

        /// <summary>
        /// Returns a snapshot of the assemblies.  Statements compile concurrently on the compiler thread pool,
        /// so all changes go through <see cref="Add(CompiledAssembly)"/> and <see cref="Remove"/>.
        /// </summary>
        public ICollection<CompiledAssembly> Artifacts {
            get {
                lock (_artifacts) {
                    return new List<CompiledAssembly>(_artifacts.Values);
                }
            }
        }

        public void Add(IEnumerable<CompiledAssembly> artifacts)
        {
            lock (_artifacts) {
                foreach (var artifact in artifacts) {
                    AddUnlocked(artifact);
                }
            }
        }

        public void Add(CompiledAssembly artifact)
        {
            lock (_artifacts) {
                AddUnlocked(artifact);
            }
        }

        public void Remove(CompiledAssembly artifact)
        {
            if (artifact == null) {
                return;
            }

            lock (_artifacts) {
                _artifacts.Remove(artifact.Name);
            }
        }

        private void AddUnlocked(CompiledAssembly artifact)
        {
            if (artifact != null) {
                _artifacts.TryAdd(artifact.Name, artifact);
            }
        }
    }
} // end of namespace
