///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.Threading;

using Microsoft.CodeAnalysis;

namespace com.espertech.esper.common.client
{
    /// <summary>
    ///     An assembly produced by the compiler: its name, image and exported type names.  This is an immutable value;
    ///     it is never loaded itself.  Loading an image into a load context is the concern of whoever owns that
    ///     context (a deployment, a fire-and-forget query or a compile).
    /// </summary>
    public sealed class CompiledAssembly
    {
        /// <summary>
        ///     Prefix of the name of every assembly the compiler produces; a 32-digit hex id follows it.
        /// </summary>
        public const string NAME_PREFIX = "NEsper_";

        private readonly HashSet<string> _typeNames;
        private readonly Lazy<MetadataReference> _metadataReference;

        /// <summary>
        ///     Returns a new, unique name for an assembly the compiler produces.
        /// </summary>
        /// <returns>assembly name</returns>
        public static string NewName()
        {
            return NAME_PREFIX + Guid.NewGuid().ToString("N");
        }

        /// <summary>
        ///     Returns true if the name has the form of a name the compiler gives the assemblies it produces.
        /// </summary>
        /// <param name="assemblyName">simple assembly name</param>
        /// <returns>true for a compiled assembly's name</returns>
        public static bool IsCompiledAssemblyName(string assemblyName)
        {
            if (assemblyName == null ||
                !assemblyName.StartsWith(NAME_PREFIX, StringComparison.Ordinal) ||
                assemblyName.Length != NAME_PREFIX.Length + 32) {
                return false;
            }

            for (var i = NAME_PREFIX.Length; i < assemblyName.Length; i++) {
                if (!Uri.IsHexDigit(assemblyName[i])) {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        ///     Ctor.
        /// </summary>
        /// <param name="name">the assembly name</param>
        /// <param name="image">the assembly image</param>
        /// <param name="typeNames">the full names of the types the assembly exports</param>
        public CompiledAssembly(
            string name,
            byte[] image,
            IEnumerable<string> typeNames)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Image = image ?? throw new ArgumentNullException(nameof(image));
            _typeNames = new HashSet<string>(typeNames ?? throw new ArgumentNullException(nameof(typeNames)));
            _metadataReference = new Lazy<MetadataReference>(
                () => MetadataReference.CreateFromImage(Image),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>
        ///     Returns the assembly name.
        /// </summary>
        public string Name { get; }

        /// <summary>
        ///     Returns the assembly image.
        /// </summary>
        public byte[] Image { get; }

        /// <summary>
        ///     Returns the full names of the types the assembly exports.
        /// </summary>
        public IReadOnlyCollection<string> TypeNames => _typeNames;

        /// <summary>
        ///     Returns the metadata reference for compiling against this assembly; created on first use.
        /// </summary>
        public MetadataReference MetadataReference => _metadataReference.Value;

        /// <summary>
        ///     Returns true if the assembly exports the given type.
        /// </summary>
        /// <param name="typeName">full type name</param>
        /// <returns>true if exported</returns>
        public bool Contains(string typeName)
        {
            return _typeNames.Contains(typeName);
        }
    }
} // end of namespace
