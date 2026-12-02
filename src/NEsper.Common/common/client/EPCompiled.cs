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

namespace com.espertech.esper.common.client
{
    /// <summary>
    ///     The assemblies of a compiled EPL module or EPL fire-and-forget query.  This is a value: it holds the
    ///     assembly images, not loaded assemblies.  A runtime loads them into a load context of its own when it
    ///     deploys the module or executes the query.
    /// </summary>
    public class EPCompiled
    {
        /// <summary>
        ///     Ctor.
        /// </summary>
        /// <param name="compiledAssemblies">the compiled assemblies</param>
        /// <param name="manifest">the manifest</param>
        public EPCompiled(
            IEnumerable<CompiledAssembly> compiledAssemblies,
            EPCompiledManifest manifest)
        {
            CompiledAssemblies = (compiledAssemblies ?? throw new ArgumentNullException(nameof(compiledAssemblies)))
                .ToList();
            Manifest = manifest;
        }

        /// <summary>
        ///     Returns the compiled assemblies (name, image and type names), without loading them.
        /// </summary>
        public IReadOnlyList<CompiledAssembly> CompiledAssemblies { get; }

        /// <summary>
        ///     Returns a manifest object
        /// </summary>
        /// <returns>manifest</returns>
        public EPCompiledManifest Manifest { get; }
    }
} // end of namespace
