///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System.Runtime.CompilerServices;

using com.espertech.esper.common.client;

using Microsoft.CodeAnalysis;

namespace com.espertech.esper.common.@internal.compile.compiler
{
    /// <summary>
    /// The Roslyn metadata reference of each compiled assembly, created once per assembly on first use so that an
    /// assembly referenced by many compiles (a path module, say) is not re-read each time.  The table holds the
    /// assemblies weakly: an entry goes away with its assembly.
    /// </summary>
    internal static class CompiledAssemblyMetadataReferences
    {
        private static readonly ConditionalWeakTable<CompiledAssembly, MetadataReference> References =
            new ConditionalWeakTable<CompiledAssembly, MetadataReference>();

        /// <summary>
        /// Returns the metadata reference for compiling against the assembly.
        /// </summary>
        /// <param name="assembly">compiled assembly</param>
        /// <returns>metadata reference</returns>
        internal static MetadataReference Get(CompiledAssembly assembly)
        {
            return References.GetValue(assembly, _ => MetadataReference.CreateFromImage(_.Image));
        }
    }
} // end of namespace
