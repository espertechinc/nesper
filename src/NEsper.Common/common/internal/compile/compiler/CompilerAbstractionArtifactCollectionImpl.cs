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

using com.espertech.esper.common.client.artifact;
using com.espertech.esper.compat.collections;

namespace com.espertech.esper.common.@internal.compile.compiler
{
    public class CompilerAbstractionArtifactCollectionImpl : CompilerAbstractionArtifactCollection
    {
        private readonly ISet<IArtifact> _artifacts = new HashSet<IArtifact>();

        /// <summary>
        /// Returns a snapshot of the artifacts.  Statements compile concurrently on the compiler thread pool,
        /// so all changes go through <see cref="Add(IArtifact)"/> and <see cref="Remove"/>.
        /// </summary>
        public ICollection<IArtifact> Artifacts {
            get {
                lock (_artifacts) {
                    return new List<IArtifact>(_artifacts);
                }
            }
        }

        public void Add(IEnumerable<IArtifact> artifacts)
        {
            lock (_artifacts) {
                _artifacts.AddAll(artifacts);
            }
        }

        public void Add(IArtifact artifact)
        {
            lock (_artifacts) {
                _artifacts.Add(artifact);
            }
        }

        public void Remove(IArtifact artifact)
        {
            lock (_artifacts) {
                _artifacts.Remove(artifact);
            }
        }
    }
} // end of namespace