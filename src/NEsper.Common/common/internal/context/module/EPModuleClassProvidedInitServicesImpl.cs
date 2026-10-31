///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

using com.espertech.esper.common.client.artifact;
using com.espertech.esper.common.@internal.epl.classprovided.core;

namespace com.espertech.esper.common.@internal.context.module
{
    public class EPModuleClassProvidedInitServicesImpl : EPModuleClassProvidedInitServices
    {
        private readonly Func<string, IRuntimeArtifact> _resolveArtifact;

        public ClassProvidedCollector ClassProvidedCollector { get; }

        public EPModuleClassProvidedInitServicesImpl(
            ClassProvidedCollector classProvidedCollector,
            IArtifactRepository artifactRepository)
        {
            ClassProvidedCollector = classProvidedCollector;
            _resolveArtifact = artifactRepository.Resolve;
        }

        public EPModuleClassProvidedInitServicesImpl(
            ClassProvidedCollector classProvidedCollector,
            ModuleLoadContext loadContext)
        {
            ClassProvidedCollector = classProvidedCollector;
            _resolveArtifact = artifactName => {
                var compiled = loadContext.Get(artifactName);
                if (compiled == null) {
                    return null;
                }

                return new DefaultArtifact(compiled) {
                    AssemblySupplier = () => loadContext.Load(compiled)
                };
            };
        }

        public IRuntimeArtifact ResolveArtifact(string artifactName)
        {
            return _resolveArtifact.Invoke(artifactName);
        }
    }
} // end of namespace
