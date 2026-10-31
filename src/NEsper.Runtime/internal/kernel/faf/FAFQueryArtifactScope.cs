///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Threading;

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.context.module;
using com.espertech.esper.runtime.@internal.kernel.service;

namespace com.espertech.esper.runtime.@internal.kernel.faf
{
    /// <summary>
    /// The load context of one fire-and-forget query, so that its assemblies load into a context that is unloaded with
    /// the query, rather than into the default one.  A query that is executed once is released after execution; a
    /// prepared query is released when closed, or when it is collected.  The query does not know which deployments it
    /// depends on, so references to their assemblies bind through the runtime's deployment load contexts.
    /// </summary>
    public class FAFQueryArtifactScope : IDisposable
    {
        private ModuleLoadContext _loadContext;

        public FAFQueryArtifactScope(
            EPCompiled compiled,
            DeploymentLoadContexts deploymentLoadContexts)
        {
            Compiled = compiled;
            _loadContext = new ModuleLoadContext(
                "faf-" + Guid.NewGuid(),
                compiled.CompiledAssemblies,
                deploymentLoadContexts.Resolve);
        }

        /// <summary>
        /// The query.
        /// </summary>
        public EPCompiled Compiled { get; }

        /// <summary>
        /// The query's load context.
        /// </summary>
        public ModuleLoadContext LoadContext => _loadContext;

        /// <summary>
        /// Loads the assemblies that have not been loaded yet; once the scope is disposed no more can be loaded.
        /// </summary>
        public void MaterializeAll()
        {
            _loadContext?.LoadAll();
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
            Interlocked.Exchange(ref _loadContext, null)?.Dispose();
        }
    }
} // end of namespace
