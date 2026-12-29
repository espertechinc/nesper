///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

namespace com.espertech.esper.common.client
{
    /// <summary>
    /// What kind of object an <see cref="EPCompiledPathObjectDependency"/> names.  This is a NEsper addition; Java
    /// Esper has no counterpart.
    /// </summary>
    public enum EPCompiledPathObjectKind
    {
        /// <summary>
        /// An event type that the compiler's configuration pre-configures.
        /// </summary>
        PreconfiguredEventType,

        /// <summary>
        /// A variable that the compiler's configuration pre-configures.
        /// </summary>
        PreconfiguredVariable,

        /// <summary>
        /// A named window.
        /// </summary>
        NamedWindow,

        /// <summary>
        /// A table.
        /// </summary>
        Table,

        /// <summary>
        /// An event type.
        /// </summary>
        EventType,

        /// <summary>
        /// A variable.
        /// </summary>
        Variable,

        /// <summary>
        /// A context.
        /// </summary>
        Context,

        /// <summary>
        /// A declared expression.
        /// </summary>
        DeclaredExpression,

        /// <summary>
        /// A script.
        /// </summary>
        Script,

        /// <summary>
        /// An index of a named window or table.
        /// </summary>
        Index,

        /// <summary>
        /// An inlined class.
        /// </summary>
        Class
    }
} // end of namespace
