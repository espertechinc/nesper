///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using com.espertech.esper.common.client;
using com.espertech.esper.common.@internal.epl.classprovided.core;

namespace com.espertech.esper.common.@internal.context.module
{
    public interface EPModuleClassProvidedInitServices
    {
        /// <summary>
        /// Returns the load context that holds the module's assemblies.
        /// </summary>
        ModuleLoadContext LoadContext { get; }

        /// <summary>
        /// Returns the named compiled assembly of the module.
        /// </summary>
        /// <param name="assemblyName">the assembly name</param>
        /// <returns>compiled assembly</returns>
        /// <exception cref="com.espertech.esper.compat.IllegalStateException">the load context does not hold it</exception>
        CompiledAssembly ResolveCompiledAssembly(string assemblyName);

        ClassProvidedCollector ClassProvidedCollector { get; }
    }
} // end of namespace
