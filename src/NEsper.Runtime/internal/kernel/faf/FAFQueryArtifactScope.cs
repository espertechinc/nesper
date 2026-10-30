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
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.artifact;

namespace com.espertech.esper.runtime.@internal.kernel.faf
{
    /// <summary>
    /// The artifacts of one fire-and-forget query, held in a repository of the query's own so that its assemblies
    /// load into a load context that is unloaded with the query, rather than into the default one.  A query that is
    /// executed once is released after execution; a prepared query is released when closed, or when it is collected.
    /// </summary>
    public class FAFQueryArtifactScope : IDisposable
    {
        private IArtifactRepository _artifactRepository;
        private readonly IList<ICompileArtifact> _artifacts;

        public FAFQueryArtifactScope(
            EPCompiled compiled,
            IArtifactRepositoryManager artifactRepositoryManager)
        {
            _artifactRepository = artifactRepositoryManager.CreateArtifactRepository("faf-" + Guid.NewGuid());
            _artifacts = compiled.Artifacts.Select(source => _artifactRepository.Deploy(source)).ToList();
            Compiled = new EPCompiled(_artifactRepository, _artifacts, compiled.Manifest);
        }

        /// <summary>
        /// The query, with its artifacts in the query's own repository.
        /// </summary>
        public EPCompiled Compiled { get; }

        /// <summary>
        /// Loads the assemblies that have not been loaded yet; once the scope is disposed no more can be loaded.
        /// </summary>
        public void MaterializeAll()
        {
            foreach (var artifact in _artifacts.OfType<IRuntimeArtifact>()) {
                _ = artifact.Assembly;
            }
        }

        public void Dispose()
        {
            Release();
            GC.SuppressFinalize(this);
        }

        ~FAFQueryArtifactScope()
        {
            Release();
        }

        private void Release()
        {
            Interlocked.Exchange(ref _artifactRepository, null)?.Dispose();
        }
    }
} // end of namespace
