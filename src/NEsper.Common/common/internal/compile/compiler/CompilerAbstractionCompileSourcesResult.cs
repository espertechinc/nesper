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
    public class CompilerAbstractionCompileSourcesResult
    {
        public CompilerAbstractionCompileSourcesResult(
            IDictionary<string, IList<string>> codeToClassNames,
            CompiledAssembly compiledAssembly)
        {
            CodeToClassNames = codeToClassNames;
            CompiledAssembly = compiledAssembly;
        }

        public CompiledAssembly CompiledAssembly { get; }

        public IDictionary<string, IList<string>> CodeToClassNames { get; }
    }
} // end of namespace