///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.@internal.epl.classprovided.core;

namespace com.espertech.esper.common.@internal.context.module
{
    public class EPModuleClassProvidedInitServicesImpl : EPModuleClassProvidedInitServices
    {
        private readonly ModuleLoadContext _loadContext;

        public ClassProvidedCollector ClassProvidedCollector { get; }

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="classProvidedCollector">collector</param>
        /// <param name="loadContext">the load context that holds the module's assemblies: a deployment's, or the
        /// compile's or path-cache entry's when a path module is initialized at compile time</param>
        public EPModuleClassProvidedInitServicesImpl(
            ClassProvidedCollector classProvidedCollector,
            ModuleLoadContext loadContext)
        {
            ClassProvidedCollector = classProvidedCollector;
            _loadContext = loadContext;
        }

        public IRuntimeArtifact ResolveArtifact(string artifactName)
        {
            var compiled = _loadContext.Get(artifactName);
            return compiled == null ? null : new DefaultArtifact(compiled, _loadContext);
        }
    }
} // end of namespace
