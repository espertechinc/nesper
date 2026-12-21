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
using System.IO;
using System.Linq;
using System.Security.Cryptography;

using com.espertech.esper.compat.io;

namespace com.espertech.esper.common.client
{
    /// <summary>
    /// The dependency record of a compiled module: what it was compiled against.  It names every application assembly
    /// the module's output binds to or was shaped by, NEsper's own build, and every path module it was compiled
    /// against, each with an identity of its content.  Deploying a module whose record no longer matches what the
    /// runtime binds is refused, so that a module compiled against other code is never deployed.  This is a NEsper
    /// addition; Java Esper has no counterpart.
    /// </summary>
    public sealed class EPCompiledDependencies
    {
        private const int ENCODING_VERSION = 1;

        private string _recordHash;

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="assemblies">the assemblies</param>
        /// <param name="pathModules">the path modules</param>
        public EPCompiledDependencies(
            IList<EPCompiledAssemblyDependency> assemblies,
            IList<EPCompiledPathDependency> pathModules)
        {
            Assemblies = new ReadOnlyCollection<EPCompiledAssemblyDependency>(
                (assemblies ?? Array.Empty<EPCompiledAssemblyDependency>()).ToList());
            PathModules = new ReadOnlyCollection<EPCompiledPathDependency>(
                (pathModules ?? Array.Empty<EPCompiledPathDependency>()).ToList());
        }

        /// <summary>
        /// Returns the assemblies the module was compiled against.
        /// </summary>
        public IList<EPCompiledAssemblyDependency> Assemblies { get; }

        /// <summary>
        /// Returns the path modules the module was compiled against.
        /// </summary>
        public IList<EPCompiledPathDependency> PathModules { get; }

        /// <summary>
        /// Returns the SHA-256 of the record's canonical encoding, as lower-case hex.
        /// </summary>
        public string RecordHash {
            get {
                if (_recordHash == null) {
                    using var stream = new MemoryStream();
                    using (var output = new BinaryDataOutput(stream)) {
                        Write(output);
                    }

                    using var sha = SHA256.Create();
                    _recordHash = Convert.ToHexString(sha.ComputeHash(stream.ToArray())).ToLowerInvariant();
                }

                return _recordHash;
            }
        }

        /// <summary>
        /// Writes the record in its canonical encoding.
        /// </summary>
        /// <param name="output">output</param>
        public void Write(DataOutput output)
        {
            output.WriteInt(ENCODING_VERSION);
            output.WriteInt(Assemblies.Count);
            foreach (var assembly in Assemblies) {
                output.WriteUTF(assembly.Name);
                WriteNullable(assembly.Version, output);
                output.WriteUTF(assembly.Mvid.ToString("N"));
                WriteNullable(assembly.ContentIdentity, output);
                output.WriteInt((int) assembly.Kind);
            }

            output.WriteInt(PathModules.Count);
            foreach (var module in PathModules) {
                WriteNullable(module.ModuleName, output);
                output.WriteUTF(module.Identity);
                output.WriteInt(module.AssemblyNames.Count);
                foreach (var name in module.AssemblyNames) {
                    output.WriteUTF(name);
                }
            }
        }

        /// <summary>
        /// Reads a record written by <see cref="Write"/>.
        /// </summary>
        /// <param name="input">input</param>
        /// <returns>record</returns>
        /// <throws>IOException when the record cannot be read</throws>
        public static EPCompiledDependencies Read(DataInput input)
        {
            var version = input.ReadInt();
            if (version != ENCODING_VERSION) {
                throw new IOException("Unsupported dependency record encoding version " + version);
            }

            var assemblyCount = ReadCount(input);
            var assemblies = new List<EPCompiledAssemblyDependency>(assemblyCount);
            for (var i = 0; i < assemblyCount; i++) {
                var name = input.ReadUTF();
                var assemblyVersion = ReadNullable(input);
                var mvid = Guid.ParseExact(input.ReadUTF(), "N");
                var identity = ReadNullable(input);
                var kind = input.ReadInt();
                if (!Enum.IsDefined(typeof(EPCompiledAssemblyDependencyKind), kind)) {
                    throw new IOException("Unknown assembly dependency kind " + kind);
                }

                assemblies.Add(
                    new EPCompiledAssemblyDependency(
                        name,
                        assemblyVersion,
                        mvid,
                        identity,
                        (EPCompiledAssemblyDependencyKind) kind));
            }

            var moduleCount = ReadCount(input);
            var modules = new List<EPCompiledPathDependency>(moduleCount);
            for (var i = 0; i < moduleCount; i++) {
                var moduleName = ReadNullable(input);
                var identity = input.ReadUTF();
                var nameCount = ReadCount(input);
                var names = new List<string>(nameCount);
                for (var j = 0; j < nameCount; j++) {
                    names.Add(input.ReadUTF());
                }

                modules.Add(new EPCompiledPathDependency(moduleName, identity, names));
            }

            return new EPCompiledDependencies(assemblies, modules);
        }

        private static int ReadCount(DataInput input)
        {
            var count = input.ReadInt();
            if (count < 0) {
                throw new IOException("Corrupt dependency record: negative count " + count);
            }

            return count;
        }

        private static void WriteNullable(
            string value,
            DataOutput output)
        {
            output.WriteBoolean(value != null);
            if (value != null) {
                output.WriteUTF(value);
            }
        }

        private static string ReadNullable(DataInput input)
        {
            return input.ReadBoolean() ? input.ReadUTF() : null;
        }
    }
} // end of namespace
