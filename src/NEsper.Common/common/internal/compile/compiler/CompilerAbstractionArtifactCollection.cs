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
    /// <summary>
    /// The assemblies a compile has produced so far, or that it carries along (inlined classes from the path); the
    /// compile's result is built from them.  Assemblies are identified by name.
    /// </summary>
    public interface CompilerAbstractionArtifactCollection
    {
        /// <summary>
        /// Returns the assemblies.
        /// </summary>
        ICollection<CompiledAssembly> Artifacts { get; }

        /// <summary>
        /// Adds assemblies to the collection.  Null entries are ignored.
        /// </summary>
        /// <param name="artifacts">assemblies</param>
        void Add(IEnumerable<CompiledAssembly> artifacts);

        /// <summary>
        /// Adds an assembly to the collection.  A null entry is ignored.
        /// </summary>
        /// <param name="artifact">assembly</param>
        void Add(CompiledAssembly artifact);

        /// <summary>
        /// Removes the assembly of the same name from the collection.
        /// </summary>
        /// <param name="artifact">assembly</param>
        void Remove(CompiledAssembly artifact);
    }
} // end of namespace
