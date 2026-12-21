///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

namespace com.espertech.esper.common.client
{
    /// <summary>
    /// What a compiled module's dependency on an assembly is.
    /// </summary>
    public enum EPCompiledAssemblyDependencyKind
    {
        /// <summary>
        /// An assembly of the application: an event class, an imported or plug-in function class, a class whose
        /// constants the module read, or an assembly that one of these derives from.
        /// </summary>
        Application,

        /// <summary>
        /// An assembly of NEsper itself.
        /// </summary>
        NEsper
    }

    /// <summary>
    /// One assembly that a compiled module binds to or was shaped by when it was compiled, as named in the module's
    /// dependency record (<see cref="EPCompiledDependencies"/>).  This is a NEsper addition; Java Esper has no
    /// counterpart.
    /// </summary>
    public sealed class EPCompiledAssemblyDependency
    {
        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="name">simple assembly name</param>
        /// <param name="version">assembly version</param>
        /// <param name="mvid">module version id of the assembly the compile bound</param>
        /// <param name="contentIdentity">content identity of the assembly the compile bound, or null when it has none
        /// (an assembly with no file, for example one loaded from bytes)</param>
        /// <param name="kind">the kind of dependency</param>
        public EPCompiledAssemblyDependency(
            string name,
            string version,
            Guid mvid,
            string contentIdentity,
            EPCompiledAssemblyDependencyKind kind)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Version = version;
            Mvid = mvid;
            ContentIdentity = contentIdentity;
            Kind = kind;
        }

        /// <summary>
        /// Returns the simple assembly name.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Returns the assembly version.
        /// </summary>
        public string Version { get; }

        /// <summary>
        /// Returns the module version id of the assembly the compile bound.
        /// </summary>
        public Guid Mvid { get; }

        /// <summary>
        /// Returns the content identity of the assembly the compile bound: a hash of its code and metadata that a
        /// rebuild of unchanged source does not change.  Null when the assembly has none; it then matches only by
        /// module version id.
        /// </summary>
        public string ContentIdentity { get; }

        /// <summary>
        /// Returns the kind of dependency.
        /// </summary>
        public EPCompiledAssemblyDependencyKind Kind { get; }

        /// <inheritdoc />
        public override string ToString()
        {
            return Name + " " + Version;
        }
    }
} // end of namespace
