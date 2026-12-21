///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

using com.espertech.esper.common.client;
using com.espertech.esper.common.client.configuration;
using com.espertech.esper.common.client.configuration.compiler;
using com.espertech.esper.common.client.soda;
using com.espertech.esper.common.@internal.compile.compiler;
using com.espertech.esper.compat.collections;
using com.espertech.esper.compiler.client;
using com.espertech.esper.compiler.@internal.util;

namespace com.espertech.esper.compiler.@internal.cache
{
    /// <summary>
    /// The key of a compile cache entry: a SHA-256 over a tagged, length-prefixed encoding of everything a compile's
    /// output depends on other than the assemblies it binds (which the entry's dependency record covers): the input,
    /// NEsper's build, the framework, the data-only configuration and the path modules given to the compile.
    /// </summary>
    internal static class CompileCacheKey
    {
        private const int MAX_DEPTH = 64;

        private static readonly Assembly COMMON_ASSEMBLY = typeof(Configuration).Assembly;
        private static readonly Assembly COMPAT_ASSEMBLY = typeof(LinkedHashMap<,>).Assembly;

        private static readonly string[] NESPER_ASSEMBLIES = {
            "NEsper.Compiler", "NEsper.Common", "NEsper.Compat"
        };

        /// <summary>
        /// Returns the key of a compile of EPL text, or null when the compile cannot be keyed (and so bypasses the
        /// cache).
        /// </summary>
        public static string Of(
            string epl,
            CompilerArguments arguments,
            Func<IList<string>> build)
        {
            return Compute("epl", encoder => encoder.Write(epl), arguments, build);
        }

        /// <summary>
        /// Returns the key of a compile of a module object, or null when the compile cannot be keyed.
        /// </summary>
        public static string Of(
            common.client.module.Module module,
            CompilerArguments arguments,
            Func<IList<string>> build)
        {
            return Compute("module", encoder => encoder.WriteValue(module), arguments, build);
        }

        /// <summary>
        /// Returns NEsper's own build as the key encodes it: the identity of NEsper.Compiler, NEsper.Common and
        /// NEsper.Compat, in that order (or the MVID of one that has no identity).
        /// </summary>
        public static IList<string> NEsperBuild(IdentityMemoFile memo)
        {
            var build = new List<string>(NESPER_ASSEMBLIES.Length);
            foreach (var name in NESPER_ASSEMBLIES) {
                var assembly = FindNEsperAssembly(name);
                var identity = memo.Identity(assembly);
                build.Add(identity ?? "mvid:" + IdentityMemoFile.Hex(assembly.ManifestModule.ModuleVersionId));
            }

            return build;
        }

        /// <param name="build">gives NEsper's build (<see cref="NEsperBuild" />); it is asked for last, so that it
        /// can be worked out while the input and configuration are encoded</param>
        private static string Compute(
            string kind,
            Action<Encoder> input,
            CompilerArguments arguments,
            Func<IList<string>> build)
        {
            try {
                var encoder = new Encoder();
                encoder.Write("NEsper-CompileCacheKey-2");
                encoder.Write(kind);
                input.Invoke(encoder);

                encoder.Write(RuntimeInformation.FrameworkDescription);

                var configuration = arguments.Configuration;
                encoder.WriteValue(configuration.Common);
                encoder.WriteValue(configuration.Compiler);

                var path = arguments.Path;
                encoder.Write(path.Compileds.Count);
                foreach (var compiled in path.Compileds) {
                    encoder.Write(CompileDependencyCollector.PathUnitIdentity(compiled.CompiledAssemblies));
                }

                encoder.Write(path.CompilerPathables.Count);
                foreach (var pathable in path.CompilerPathables) {
                    var identities = PathableIdentities(pathable);
                    if (identities == null) {
                        return null;
                    }

                    encoder.Write(identities.Count);
                    foreach (var identity in identities) {
                        encoder.Write(identity);
                    }
                }

                encoder.Write(CompilerVersion.COMPILER_VERSION);
                var nesper = build.Invoke();
                for (var i = 0; i < NESPER_ASSEMBLIES.Length; i++) {
                    encoder.Write(NESPER_ASSEMBLIES[i]);
                    encoder.Write(nesper[i]);
                }

                return encoder.Hash();
            }
            catch (Exception) {
                // a configuration the encoder cannot express, or any other failure, bypasses the cache
                return null;
            }
        }

        private static Assembly FindNEsperAssembly(string name)
        {
            if (name == "NEsper.Compiler") {
                return typeof(CompileCacheKey).Assembly;
            }

            return name == "NEsper.Common" ? COMMON_ASSEMBLY : COMPAT_ASSEMBLY;
        }

        /// <summary>
        /// Returns the identities of a runtime path's deployments, or null when the path holds something the key
        /// cannot see: the runtime's own configured event types and variables come from the runtime's configuration,
        /// which is not the compile's.
        /// </summary>
        private static IList<string> PathableIdentities(EPCompilerPathable pathable)
        {
            if (!(pathable is common.@internal.epl.util.EPCompilerPathableImpl impl)) {
                return null;
            }

            if (impl.EventTypePreconfigured != null && impl.EventTypePreconfigured.AllTypes.Count > 0) {
                return null;
            }

            if (impl.VariablePreconfigured != null && impl.VariablePreconfigured.Metadata.Count > 0) {
                return null;
            }

            var identities = impl.DeploymentAssemblies.Values
                .Select(CompileDependencyCollector.PathUnitIdentity)
                .OrderBy(_ => _, StringComparer.Ordinal)
                .ToList();
            var deployed = impl.DeploymentAssemblies.Values.Sum(_ => _.Count);
            if (deployed != impl.CompiledAssemblies.Count) {
                // assemblies on the path that no deployment accounts for
                return null;
            }

            return identities;
        }

        /// <summary>
        /// A value the encoder does not know how to express; the compile bypasses the cache.
        /// </summary>
        internal sealed class UnencodableException : Exception
        {
            public UnencodableException(string message) : base(message)
            {
            }
        }

        /// <summary>
        /// The canonical encoding: every value tagged with its kind and every variable-length part length-prefixed,
        /// so no two different values share an encoding.
        /// </summary>
        internal sealed class Encoder
        {
            private const byte NULL = 0;
            private const byte BOOL = 1;
            private const byte CHAR = 2;
            private const byte STRING = 3;
            private const byte INTEGER = 4;
            private const byte FLOAT = 5;
            private const byte DECIMAL = 6;
            private const byte ENUM = 7;
            private const byte TYPE = 8;
            private const byte STATEMENT_MODEL = 9;
            private const byte PAIR = 10;
            private const byte SET = 11;
            private const byte SEQUENCE = 12;
            private const byte OBJECT = 13;
            private const byte MEMBER = 14;
            private const byte END = 15;

            private static readonly ConcurrentDictionary<Type, EncodedMember[]> MEMBERS =
                new ConcurrentDictionary<Type, EncodedMember[]>();

            private readonly MemoryStream _stream = new MemoryStream();
            private readonly HashSet<object> _inProgress = new HashSet<object>(ReferenceEqualityComparer.Instance);
            private int _depth;

            public void Write(string value)
            {
                if (value == null) {
                    _stream.WriteByte(NULL);
                    return;
                }

                _stream.WriteByte(STRING);
                var bytes = Encoding.UTF8.GetBytes(value);
                Write(bytes.Length);
                _stream.Write(bytes, 0, bytes.Length);
            }

            public void Write(int value)
            {
                _stream.Write(BitConverter.GetBytes(value), 0, 4);
            }

            private void WriteRaw(byte[] bytes)
            {
                Write(bytes.Length);
                _stream.Write(bytes, 0, bytes.Length);
            }

            public string Hash()
            {
                var digest = SHA256.HashData(_stream.GetBuffer().AsSpan(0, (int) _stream.Length));
                return Convert.ToHexString(digest).ToLowerInvariant();
            }

            public void WriteValue(object value)
            {
                if (value == null) {
                    _stream.WriteByte(NULL);
                    return;
                }

                if (++_depth > MAX_DEPTH) {
                    throw new UnencodableException("configuration nested too deeply");
                }

                try {
                    WriteNonNull(value);
                }
                finally {
                    _depth--;
                }
            }

            private void WriteNonNull(object value)
            {
                switch (value) {
                    case string text:
                        Write(text);
                        return;

                    case bool flag:
                        _stream.WriteByte(BOOL);
                        _stream.WriteByte(flag ? (byte) 1 : (byte) 0);
                        return;

                    case char character:
                        _stream.WriteByte(CHAR);
                        Write(character);
                        return;

                    case sbyte _:
                    case byte _:
                    case short _:
                    case ushort _:
                    case int _:
                    case uint _:
                    case long _:
                    case ulong _:
                        _stream.WriteByte(INTEGER);
                        Write(value.GetType().Name);
                        Write(Convert.ToString(value, CultureInfo.InvariantCulture));
                        return;

                    case float single:
                        _stream.WriteByte(FLOAT);
                        Write("Single");
                        Write(BitConverter.SingleToInt32Bits(single));
                        return;

                    case double real:
                        _stream.WriteByte(FLOAT);
                        Write("Double");
                        _stream.Write(BitConverter.GetBytes(BitConverter.DoubleToInt64Bits(real)), 0, 8);
                        return;

                    case decimal number:
                        _stream.WriteByte(DECIMAL);
                        foreach (var part in decimal.GetBits(number)) {
                            Write(part);
                        }

                        return;

                    case Enum enumValue:
                        _stream.WriteByte(ENUM);
                        Write(enumValue.GetType().AssemblyQualifiedName);
                        Write(
                            Convert.ToString(
                                Convert.ChangeType(enumValue, Enum.GetUnderlyingType(enumValue.GetType())),
                                CultureInfo.InvariantCulture));
                        return;

                    case Type type:
                        if (type.AssemblyQualifiedName == null) {
                            throw new UnencodableException("open generic type " + type);
                        }

                        _stream.WriteByte(TYPE);
                        Write(type.AssemblyQualifiedName);
                        return;

                    case EPStatementObjectModel model:
                        _stream.WriteByte(STATEMENT_MODEL);
                        Write(model.ToEPL());
                        return;

                    case DictionaryEntry entry:
                        _stream.WriteByte(PAIR);
                        WriteValue(entry.Key);
                        WriteValue(entry.Value);
                        return;
                }

                var valueType = value.GetType();
                if (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)) {
                    _stream.WriteByte(PAIR);
                    WriteValue(valueType.GetProperty("Key").GetValue(value));
                    WriteValue(valueType.GetProperty("Value").GetValue(value));
                    return;
                }

                if (!_inProgress.Add(value)) {
                    throw new UnencodableException("cycle in the configuration at " + valueType.FullName);
                }

                try {
                    if (value is IEnumerable sequence) {
                        if (IsSet(valueType)) {
                            WriteSet(sequence);
                        }
                        else {
                            WriteSequence(sequence);
                        }

                        return;
                    }

                    if (valueType.Assembly == COMMON_ASSEMBLY || valueType.Assembly == COMPAT_ASSEMBLY) {
                        WriteObject(value, valueType);
                        return;
                    }

                    throw new UnencodableException("value of type " + valueType.FullName);
                }
                finally {
                    _inProgress.Remove(value);
                }
            }

            private static bool IsSet(Type type)
            {
                return type.GetInterfaces()
                    .Any(_ => _.IsGenericType && _.GetGenericTypeDefinition() == typeof(ISet<>));
            }

            private void WriteSequence(IEnumerable sequence)
            {
                _stream.WriteByte(SEQUENCE);
                foreach (var element in sequence) {
                    _stream.WriteByte(MEMBER);
                    WriteValue(element);
                }

                _stream.WriteByte(END);
            }

            /// <summary>
            /// A hash set's order can differ between processes, so its elements are sorted by their encoding.
            /// </summary>
            private void WriteSet(IEnumerable set)
            {
                var encodings = new List<byte[]>();
                foreach (var element in set) {
                    var nested = new Encoder();
                    nested._depth = _depth;
                    foreach (var item in _inProgress) {
                        nested._inProgress.Add(item);
                    }

                    nested.WriteValue(element);
                    encodings.Add(nested._stream.ToArray());
                }

                encodings.Sort(CompareBytes);
                _stream.WriteByte(SET);
                Write(encodings.Count);
                foreach (var encoding in encodings) {
                    WriteRaw(encoding);
                }
            }

            private static int CompareBytes(
                byte[] left,
                byte[] right)
            {
                var length = Math.Min(left.Length, right.Length);
                for (var i = 0; i < length; i++) {
                    var compared = left[i].CompareTo(right[i]);
                    if (compared != 0) {
                        return compared;
                    }
                }

                return left.Length.CompareTo(right.Length);
            }

            private void WriteObject(
                object value,
                Type type)
            {
                _stream.WriteByte(OBJECT);
                Write(type.FullName);

                foreach (var member in MembersOf(type)) {
                    _stream.WriteByte(MEMBER);
                    Write(member.Name);
                    WriteValue(member.Read(value));
                }

                _stream.WriteByte(END);
            }

            /// <summary>
            /// Returns the members an object of a type is encoded by, sorted by name: its public readable instance
            /// properties (except the compile cache settings) and its public instance fields.
            /// </summary>
            private static EncodedMember[] MembersOf(Type type)
            {
                if (MEMBERS.TryGetValue(type, out var known)) {
                    return known;
                }

                var members = new List<EncodedMember>();
                foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)) {
                    if (!property.CanRead || property.GetGetMethod() == null || property.GetIndexParameters().Length > 0) {
                        continue;
                    }

                    if (IsCacheSettings(type, property.Name)) {
                        continue;
                    }

                    members.Add(new EncodedMember("P:" + property.Name, property, null));
                }

                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance)) {
                    members.Add(new EncodedMember("F:" + field.Name, null, field));
                }

                var sorted = members.ToArray();
                Array.Sort(sorted, (left, right) => string.CompareOrdinal(left.Name, right.Name));
                MEMBERS[type] = sorted;
                return sorted;
            }

            private sealed class EncodedMember
            {
                private readonly PropertyInfo _property;
                private readonly FieldInfo _field;

                public EncodedMember(
                    string name,
                    PropertyInfo property,
                    FieldInfo field)
                {
                    Name = name;
                    _property = property;
                    _field = field;
                }

                public string Name { get; }

                public object Read(object value)
                {
                    return _property != null ? _property.GetValue(value) : _field.GetValue(value);
                }
            }

            /// <summary>
            /// The compile cache settings change no output, so they are not part of the key.
            /// </summary>
            private static bool IsCacheSettings(
                Type type,
                string propertyName)
            {
                return typeof(ConfigurationCompiler).IsAssignableFrom(type) &&
                       propertyName == nameof(ConfigurationCompiler.Cache);
            }
        }
    }
} // end of namespace
