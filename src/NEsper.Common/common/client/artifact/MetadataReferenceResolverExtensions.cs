///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Reflection;
using System.Runtime.CompilerServices;

using com.espertech.esper.container;

using Microsoft.CodeAnalysis;

namespace com.espertech.esper.common.client.artifact
{
    public static class MetadataReferenceResolverExtensions
    {
        /// <summary>
        /// The reference of each loaded assembly, kept for the life of the assembly.  The table holds the assemblies
        /// weakly and a reference does not refer to its assembly, so nothing is kept alive by it.
        /// </summary>
        private static readonly ConditionalWeakTable<Assembly, MetadataReference> References =
            new ConditionalWeakTable<Assembly, MetadataReference>();

        /// <summary>
        /// Gets a metadata reference from an assembly.  There is one reference per assembly: the first read of the
        /// assembly's file that gives the loaded assembly is kept for the life of the assembly, and every later call
        /// returns that same object, also when the file has been replaced or removed since.  The reference is
        /// immutable and safe to share between threads and compilations.
        /// <para>
        /// A read that fails, or that gives anything other than the loaded assembly (the file is damaged, or is
        /// another build), is not remembered: the next call reads the file again.
        /// </para>
        /// <para>
        /// Use <see cref="MetadataReference.CreateFromFile(string, MetadataReferenceProperties, DocumentationProvider)"/>
        /// for a fresh read.  For compiles to do so, register a resolver that calls it with
        /// <see cref="RegisterMetadataReferenceResolver"/> before the default services are added to the container; the
        /// container of a new configuration already has a resolver, and registering another has no effect there.
        /// </para>
        /// </summary>
        /// <param name="assembly">the loaded assembly</param>
        /// <returns>the metadata reference for the assembly, or null if the assembly has no location</returns>
        public static MetadataReference GetMetadataReference(Assembly assembly)
        {
            if (string.IsNullOrEmpty(assembly.Location)) {
                return null;
            }

            if (References.TryGetValue(assembly, out var existing)) {
                return existing;
            }

            var reference = MetadataReference.CreateFromFile(assembly.Location);

            // threads that get here together all return the reference that was stored first
            return IsLoadedAssembly(reference, assembly)
                ? References.GetValue(assembly, _ => reference)
                : reference;
        }

        /// <summary>
        /// Returns true if the reference was read from the same build of the assembly as the one that is loaded.
        /// Creating a reference does not fail for a file that is empty, cut short or another assembly.
        /// </summary>
        private static bool IsLoadedAssembly(
            PortableExecutableReference reference,
            Assembly assembly)
        {
            try {
                return reference.GetMetadata() is AssemblyMetadata metadata &&
                       metadata.GetModules()[0].GetModuleVersionId() == assembly.ManifestModule.ModuleVersionId;
            }
            catch (Exception) {
                // Mostly BadImageFormatException, but a damaged file can give others.  The compile reports the file.
                return false;
            }
        }

        public static bool RegisterMetadataReferenceResolver(
            this IContainer container,
            MetadataReferenceResolver resolver)
        {
            container.CheckContainer();

            lock (container) {
                if (container.DoesNotHave<MetadataReferenceResolver>()) {
                    container.Register(resolver, Lifespan.Singleton);
                    return true;
                }
            }

            return false;
        }
    }
}