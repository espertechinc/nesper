///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using com.espertech.esper.common.client;

namespace com.espertech.esper.compiler.client.option
{
	/// <summary>
	/// Provides the environment to <seealso cref="InlinedClassInspectionOption" />.
	/// </summary>
	public class InlinedClassInspectionContext
	{
		/// <summary>
		/// Ctor.
		/// </summary>
		/// <param name="compiledAssembly">the assembly the inlined classes compiled into</param>
		public InlinedClassInspectionContext(CompiledAssembly compiledAssembly)
		{
			CompiledAssembly = compiledAssembly;
		}

		/// <summary>
		/// Returns the assembly the inlined classes compiled into: its name, image and exported type names.
		/// </summary>
		public CompiledAssembly CompiledAssembly { get; }
	}
} // end of namespace
