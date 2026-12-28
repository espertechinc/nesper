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
    /// One object outside a compiled module that the module uses, as named in the module's dependency record
    /// (<see cref="EPCompiledDependencies"/>): an object of a path module, or a pre-configured event type or variable.
    /// This is a NEsper addition; Java Esper has no counterpart.
    /// </summary>
    public sealed class EPCompiledPathObjectDependency
    {
        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="kind">the kind of object</param>
        /// <param name="name">the object's name</param>
        /// <param name="moduleName">the name of the module that declares the object, or null for an unnamed module or a
        /// pre-configured object</param>
        /// <param name="parameterCount">the number of parameters of a script, zero for any other object</param>
        /// <param name="infraKind">for an index, whether it is on a named window or a table; null for any other
        /// object</param>
        /// <param name="infraName">for an index, the name of its named window or table; null for any other object</param>
        /// <param name="infraModuleName">for an index, the module name of its named window or table, or null</param>
        /// <param name="supplierIdentities">the identities of the path modules that may supply the object</param>
        public EPCompiledPathObjectDependency(
            EPCompiledPathObjectKind kind,
            string name,
            string moduleName,
            int parameterCount,
            EPCompiledPathObjectKind? infraKind,
            string infraName,
            string infraModuleName,
            IList<string> supplierIdentities)
        {
            if (kind == EPCompiledPathObjectKind.Index) {
                if (infraKind != EPCompiledPathObjectKind.NamedWindow && infraKind != EPCompiledPathObjectKind.Table) {
                    throw new ArgumentException("An index is on a named window or a table", nameof(infraKind));
                }

                if (infraName == null) {
                    throw new ArgumentNullException(nameof(infraName));
                }
            }

            Kind = kind;
            Name = name ?? throw new ArgumentNullException(nameof(name));
            ModuleName = moduleName;
            ParameterCount = parameterCount;
            InfraKind = infraKind;
            InfraName = infraName;
            InfraModuleName = infraModuleName;
            SupplierIdentities = new ReadOnlyCollection<string>(
                (supplierIdentities ?? Array.Empty<string>()).ToList());
        }

        /// <summary>
        /// Returns the kind of object.
        /// </summary>
        public EPCompiledPathObjectKind Kind { get; }

        /// <summary>
        /// Returns the object's name.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Returns the name of the module that declares the object, or null for an unnamed module or a pre-configured
        /// object.
        /// </summary>
        public string ModuleName { get; }

        /// <summary>
        /// Returns the number of parameters of a script; zero for any other object.
        /// </summary>
        public int ParameterCount { get; }

        /// <summary>
        /// Returns, for an index, <see cref="EPCompiledPathObjectKind.NamedWindow"/> or
        /// <see cref="EPCompiledPathObjectKind.Table"/>; null for any other object.
        /// </summary>
        public EPCompiledPathObjectKind? InfraKind { get; }

        /// <summary>
        /// Returns, for an index, the name of its named window or table; null for any other object.
        /// </summary>
        public string InfraName { get; }

        /// <summary>
        /// Returns, for an index, the module name of its named window or table, or null.
        /// </summary>
        public string InfraModuleName { get; }

        /// <summary>
        /// Returns the identities (<see cref="EPCompiledPathDependency.Identity"/>) of the record's path modules that
        /// may supply the object.  More than one means the compile could not tell them apart; none means that no path
        /// module is known to supply it, as for a pre-configured object or an index compiled into a compiler path.
        /// </summary>
        public IList<string> SupplierIdentities { get; }

        /// <inheritdoc />
        public override string ToString()
        {
            return Kind + " '" + Name + "'" + (ModuleName == null ? "" : " module '" + ModuleName + "'");
        }
    }
} // end of namespace
