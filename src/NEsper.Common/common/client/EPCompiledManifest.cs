///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;

using com.espertech.esper.compat.io;

namespace com.espertech.esper.common.client
{
    /// <summary>
    /// Manifest is part of the <seealso cref="EPCompiled" /> and provides information for the runtime that
    /// allows it to use the byte code.
    /// </summary>
    public class EPCompiledManifest
    {
        private readonly string _compilerVersion;
        private readonly string _moduleProviderClassName;
        private readonly string _queryProviderClassName;
        private readonly bool _targetHA;

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="compilerVersion">compiler version</param>
        /// <param name="moduleProviderClassName">class name of the class providing the module, or null for fire-and-forget query</param>
        /// <param name="queryProviderClassName">class name of the class providing the fire-and-forget query, or null when this is a module</param>
        /// <param name="targetHa">indicates whether the compiler targets high-availability</param>
        public EPCompiledManifest(
            string compilerVersion,
            string moduleProviderClassName,
            string queryProviderClassName,
            bool targetHa)
        {
            _compilerVersion = compilerVersion;
            _moduleProviderClassName = moduleProviderClassName;
            _queryProviderClassName = queryProviderClassName;
            _targetHA = targetHa;
        }

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="compilerVersion">compiler version</param>
        /// <param name="moduleProviderClassName">class name of the class providing the module, or null for fire-and-forget query</param>
        /// <param name="queryProviderClassName">class name of the class providing the fire-and-forget query, or null when this is a module</param>
        /// <param name="targetHa">indicates whether the compiler targets high-availability</param>
        /// <param name="dependencies">what the module was compiled against, or null when not recorded</param>
        public EPCompiledManifest(
            string compilerVersion,
            string moduleProviderClassName,
            string queryProviderClassName,
            bool targetHa,
            EPCompiledDependencies dependencies)
            : this(compilerVersion, moduleProviderClassName, queryProviderClassName, targetHa)
        {
            Dependencies = dependencies;
        }

        /// <summary>
        /// Returns the compiler version.
        /// </summary>
        /// <returns>compiler version</returns>
        public string CompilerVersion => _compilerVersion;

        /// <summary>
        /// Returns the class name of the class providing the module, or null for fire-and-forget query
        /// </summary>
        /// <returns>class name</returns>
        public string ModuleProviderClassName => _moduleProviderClassName;

        /// <summary>
        /// Returns the class name of the class providing the fire-and-forget query, or null when this is a module
        /// </summary>
        /// <returns>class name</returns>
        public string QueryProviderClassName => _queryProviderClassName;

        /// <summary>
        /// Returns true if the compiler targets high-availability.
        /// </summary>
        public bool IsTargetHA => _targetHA;

        /// <summary>
        /// Returns the dependency record: what the module was compiled against.  Null for a fire-and-forget query and
        /// for a module read from a file written before the record existed; such a module is deployed without a
        /// dependency check.  The record is a NEsper addition; Java Esper has no counterpart.
        /// </summary>
        public EPCompiledDependencies Dependencies { get; }

        /// <summary>
        /// Write the manifest to output.
        /// </summary>
        /// <param name="output">output</param>
        /// <throws>IOException when an IO exception occurs</throws>
        public void Write(DataOutput output)
        {
            output.WriteUTF(_compilerVersion);
            WriteNullableString(_moduleProviderClassName, output);
            WriteNullableString(_queryProviderClassName, output);
            output.WriteBoolean(_targetHA);
        }

        /// <summary>
        /// Read the manifest from input.
        /// </summary>
        /// <param name="input">input</param>
        /// <returns>manifest</returns>
        /// <throws>IOException when an IO exception occurs</throws>
        public static EPCompiledManifest Read(DataInput input)
        {
            var compilerVersion = input.ReadUTF();
            var moduleClassName = ReadNullableString(input);
            var queryClassName = ReadNullableString(input);
            var targetHa = input.ReadBoolean();
            return new EPCompiledManifest(compilerVersion, moduleClassName, queryClassName, targetHa);
        }

        private void WriteNullableString(
            string value,
            DataOutput output)
        {
            if (value == null) {
                output.WriteBoolean(false);
                return;
            }

            output.WriteBoolean(true);
            output.WriteUTF(value);
        }

        private static string ReadNullableString(DataInput input)
        {
            var hasValue = input.ReadBoolean();
            if (!hasValue) {
                return null;
            }

            return input.ReadUTF();
        }
    }
} // end of namespace