///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;

namespace com.espertech.esper.common.@internal.util.identity
{
    /// <summary>
    /// The content identities of loaded assemblies, each computed at most once per process and remembered by the
    /// assembly's module version id (MVID).
    /// </summary>
    public static class AssemblyIdentities
    {
        private static readonly ConcurrentDictionary<Guid, Lazy<string>> IDENTITIES =
            new ConcurrentDictionary<Guid, Lazy<string>>();

        /// <summary>
        /// Returns the content identity of a loaded assembly, read from the image at its location, or null when it
        /// has none: a dynamic assembly, one with no location (loaded from bytes, or in a single-file application),
        /// one whose file cannot be read, or one whose file was replaced after the load (its MVID differs from the
        /// loaded module's).
        /// </summary>
        public static string Of(Assembly assembly)
        {
            if (assembly == null) {
                throw new ArgumentNullException(nameof(assembly));
            }

            if (assembly.IsDynamic) {
                return null;
            }

            var mvid = assembly.ManifestModule.ModuleVersionId;
            return IDENTITIES.GetOrAdd(mvid, _ => new Lazy<string>(() => Compute(assembly, mvid))).Value;
        }

        private static string Compute(
            Assembly assembly,
            Guid mvid)
        {
            string location;
            try {
                location = assembly.Location;
            }
            catch (NotSupportedException) {
                return null;
            }

            if (string.IsNullOrEmpty(location)) {
                return null;
            }

            byte[] image;
            try {
                image = File.ReadAllBytes(location);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                return null;
            }

            if (AssemblyContentIdentity.ReadMvid(image) != mvid) {
                return null;
            }

            return AssemblyContentIdentity.Compute(image);
        }
    }
}
