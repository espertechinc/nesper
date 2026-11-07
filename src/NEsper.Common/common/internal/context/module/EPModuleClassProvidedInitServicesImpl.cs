///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.epl.classprovided.core;
using com.espertech.esper.compat;

namespace com.espertech.esper.common.@internal.context.module
{
    public class EPModuleClassProvidedInitServicesImpl : EPModuleClassProvidedInitServices
    {
        public ClassProvidedCollector ClassProvidedCollector { get; }

        public ModuleLoadContext LoadContext { get; }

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
            LoadContext = loadContext;
        }

        public CompiledAssembly ResolveCompiledAssembly(string assemblyName)
        {
            return LoadContext.Get(assemblyName) ??
                   throw new IllegalStateException(
                       "Load context " + LoadContext.Name + " does not hold assembly '" + assemblyName + "'");
        }
    }
} // end of namespace
