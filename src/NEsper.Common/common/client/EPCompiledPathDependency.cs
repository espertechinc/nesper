///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace com.espertech.esper.common.client
{
    /// <summary>
    /// One path module that a compiled module was compiled against, as named in the module's dependency record
    /// (<see cref="EPCompiledDependencies"/>).  This is a NEsper addition; Java Esper has no counterpart.
    /// </summary>
    public sealed class EPCompiledPathDependency
    {
        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="moduleName">the path module's name, or null for an unnamed module</param>
        /// <param name="identity">the identity of the path module's compiled output</param>
        /// <param name="assemblyNames">the names of the path module's generated assemblies</param>
        public EPCompiledPathDependency(
            string moduleName,
            string identity,
            IList<string> assemblyNames)
        {
            ModuleName = moduleName;
            Identity = identity ?? throw new ArgumentNullException(nameof(identity));
            AssemblyNames = new ReadOnlyCollection<string>((assemblyNames ?? Array.Empty<string>()).ToList());
        }

        /// <summary>
        /// Returns the path module's name, or null for an unnamed module.
        /// </summary>
        public string ModuleName { get; }

        /// <summary>
        /// Returns the identity of the path module's compiled output: a hash over its generated assemblies, each name
        /// and image, in name order.
        /// </summary>
        public string Identity { get; }

        /// <summary>
        /// Returns the names of the path module's generated assemblies, in name order.
        /// </summary>
        public IList<string> AssemblyNames { get; }

        /// <summary>
        /// Returns the name to show for the path module: its module name, or the first generated assembly name for an
        /// unnamed module.
        /// </summary>
        public string DisplayName => ModuleName ??
                                     "(unnamed module) " + (AssemblyNames.Count > 0 ? AssemblyNames[0] : "");

        /// <inheritdoc />
        public override string ToString()
        {
            return DisplayName;
        }
    }
} // end of namespace
