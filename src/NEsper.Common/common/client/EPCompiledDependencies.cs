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
    /// against, each with an identity of its content, and the path objects it uses.  Deploying a module whose record no longer matches what the
    /// runtime binds is refused, so that a module compiled against other code is never deployed.  This is a NEsper
    /// addition; Java Esper has no counterpart.
    /// </summary>
    public sealed class EPCompiledDependencies
    {
        private const int ENCODING_VERSION = 2;

        /// <summary>
        /// The encoding that has no path objects.
        /// </summary>
        private const int ENCODING_VERSION_NO_PATH_OBJECTS = 1;

        private string _recordHash;

        /// <summary>
        /// Ctor, for a record that names no path objects.
        /// </summary>
        /// <param name="assemblies">the assemblies</param>
        /// <param name="pathModules">the path modules</param>
        public EPCompiledDependencies(
            IList<EPCompiledAssemblyDependency> assemblies,
            IList<EPCompiledPathDependency> pathModules)
            : this(assemblies, pathModules, null)
        {
        }

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="assemblies">the assemblies</param>
        /// <param name="pathModules">the path modules</param>
        /// <param name="pathObjects">the path objects, in the order a deployment looks them up</param>
        public EPCompiledDependencies(
            IList<EPCompiledAssemblyDependency> assemblies,
            IList<EPCompiledPathDependency> pathModules,
            IList<EPCompiledPathObjectDependency> pathObjects)
        {
            Assemblies = new ReadOnlyCollection<EPCompiledAssemblyDependency>(
                (assemblies ?? Array.Empty<EPCompiledAssemblyDependency>()).ToList());
            PathModules = new ReadOnlyCollection<EPCompiledPathDependency>(
                (pathModules ?? Array.Empty<EPCompiledPathDependency>()).ToList());
            PathObjects = new ReadOnlyCollection<EPCompiledPathObjectDependency>(
                (pathObjects ?? Array.Empty<EPCompiledPathObjectDependency>()).ToList());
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
        /// Returns the objects of path modules, and the pre-configured event types and variables, that the module uses,
        /// in the order a deployment looks them up; empty for a record written before path objects were recorded.
        /// </summary>
        public IList<EPCompiledPathObjectDependency> PathObjects { get; }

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

            output.WriteInt(PathObjects.Count);
            foreach (var pathObject in PathObjects) {
                output.WriteInt((int) pathObject.Kind);
                output.WriteUTF(pathObject.Name);
                WriteNullable(pathObject.ModuleName, output);
                output.WriteInt(pathObject.ParameterCount);
                output.WriteBoolean(pathObject.InfraKind != null);
                if (pathObject.InfraKind != null) {
                    output.WriteInt((int) pathObject.InfraKind.Value);
                }

                WriteNullable(pathObject.InfraName, output);
                WriteNullable(pathObject.InfraModuleName, output);
                output.WriteInt(pathObject.SupplierIdentities.Count);
                foreach (var identity in pathObject.SupplierIdentities) {
                    output.WriteUTF(identity);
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
            if (version != ENCODING_VERSION && version != ENCODING_VERSION_NO_PATH_OBJECTS) {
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

            if (version == ENCODING_VERSION_NO_PATH_OBJECTS) {
                return new EPCompiledDependencies(assemblies, modules);
            }

            var objectCount = ReadCount(input);
            var objects = new List<EPCompiledPathObjectDependency>(objectCount);
            for (var i = 0; i < objectCount; i++) {
                objects.Add(ReadPathObject(input));
            }

            return new EPCompiledDependencies(assemblies, modules, objects);
        }

        private static EPCompiledPathObjectDependency ReadPathObject(DataInput input)
        {
            var kind = ReadPathObjectKind(input);
            var name = input.ReadUTF();
            var moduleName = ReadNullable(input);
            var parameterCount = input.ReadInt();
            var infraKind = input.ReadBoolean() ? ReadPathObjectKind(input) : (EPCompiledPathObjectKind?) null;
            var infraName = ReadNullable(input);
            var infraModuleName = ReadNullable(input);
            var identityCount = ReadCount(input);
            var identities = new List<string>(identityCount);
            for (var i = 0; i < identityCount; i++) {
                identities.Add(input.ReadUTF());
            }

            try {
                return new EPCompiledPathObjectDependency(
                    kind,
                    name,
                    moduleName,
                    parameterCount,
                    infraKind,
                    infraName,
                    infraModuleName,
                    identities);
            }
            catch (ArgumentException ex) {
                throw new IOException("Corrupt dependency record: " + ex.Message, ex);
            }
        }

        private static EPCompiledPathObjectKind ReadPathObjectKind(DataInput input)
        {
            var kind = input.ReadInt();
            if (!Enum.IsDefined(typeof(EPCompiledPathObjectKind), kind)) {
                throw new IOException("Unknown path object kind " + kind);
            }

            return (EPCompiledPathObjectKind) kind;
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
