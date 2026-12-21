///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace com.espertech.esper.common.@internal.util.identity
{
    /// <summary>
    /// Computes the content identity of a .NET assembly image: a SHA-256 over everything in the image that code
    /// can bind to or observe, and over nothing that a rebuild of unchanged source varies.
    /// <para>
    /// Hashed: the CLI header's flags and entry point, the PE machine, the metadata version, and for each of
    /// the 38 metadata tables of ECMA-335 Partition II section 22, in table-number order, its row count and every
    /// column of every row. A heap reference is hashed as the content it points to, a table or coded index as
    /// its (table, row) value, and an RVA as the content it points to: a method body, a field's initial data or
    /// an embedded resource. The whole <c>#US</c> heap is hashed too.
    /// </para>
    /// <para>
    /// Left out: the module MVID, the PE header (timestamp, checksum), the debug directory, the strong-name
    /// signature, the Win32 resources, and the <c>+&lt;suffix&gt;</c> of the
    /// <c>AssemblyInformationalVersionAttribute</c> value (the version before it is hashed).
    /// </para>
    /// <para>
    /// An image that holds any other metadata table (pointer or edit-and-continue tables, an uncompressed
    /// <c>#-</c> table stream), or that cannot be read as above, gets <c>raw:</c> followed by the SHA-256 of the
    /// whole file: an identity no other image shares, and never equal to a normalized one.
    /// </para>
    /// </summary>
    public static class AssemblyContentIdentity
    {
        /// <summary>The prefix of an identity taken over the whole file.</summary>
        public const string RAW_PREFIX = "raw:";

        private enum Col
        {
            U2,
            U4,
            Str,
            Guid,
            Blob,
            Table,
            Coded,
            MethodRva,
            FieldRva,
            ResourceOffset,
            Mvid
        }

        private struct Column
        {
            public readonly Col Kind;
            public readonly TableIndex Target;
            public readonly Coded Coding;

            public Column(
                Col kind,
                TableIndex target = default,
                Coded coding = null)
            {
                Kind = kind;
                Target = target;
                Coding = coding;
            }
        }

        private sealed class Coded
        {
            public readonly int TagBits;
            public readonly TableIndex[] Tables;

            public Coded(
                int tagBits,
                params TableIndex[] tables)
            {
                TagBits = tagBits;
                Tables = tables;
            }
        }

        private static readonly Coded TYPE_DEF_OR_REF = new Coded(
            2, TableIndex.TypeDef, TableIndex.TypeRef, TableIndex.TypeSpec);

        private static readonly Coded HAS_CONSTANT = new Coded(
            2, TableIndex.Field, TableIndex.Param, TableIndex.Property);

        private static readonly Coded HAS_CUSTOM_ATTRIBUTE = new Coded(
            5,
            TableIndex.MethodDef, TableIndex.Field, TableIndex.TypeRef, TableIndex.TypeDef, TableIndex.Param,
            TableIndex.InterfaceImpl, TableIndex.MemberRef, TableIndex.Module, TableIndex.DeclSecurity,
            TableIndex.Property, TableIndex.Event, TableIndex.StandAloneSig, TableIndex.ModuleRef,
            TableIndex.TypeSpec, TableIndex.Assembly, TableIndex.AssemblyRef, TableIndex.File,
            TableIndex.ExportedType, TableIndex.ManifestResource, TableIndex.GenericParam,
            TableIndex.GenericParamConstraint, TableIndex.MethodSpec);

        private static readonly Coded HAS_FIELD_MARSHAL = new Coded(1, TableIndex.Field, TableIndex.Param);

        private static readonly Coded HAS_DECL_SECURITY = new Coded(
            2, TableIndex.TypeDef, TableIndex.MethodDef, TableIndex.Assembly);

        private static readonly Coded MEMBER_REF_PARENT = new Coded(
            3, TableIndex.TypeDef, TableIndex.TypeRef, TableIndex.ModuleRef, TableIndex.MethodDef,
            TableIndex.TypeSpec);

        private static readonly Coded HAS_SEMANTICS = new Coded(1, TableIndex.Event, TableIndex.Property);

        private static readonly Coded METHOD_DEF_OR_REF = new Coded(1, TableIndex.MethodDef, TableIndex.MemberRef);

        private static readonly Coded MEMBER_FORWARDED = new Coded(1, TableIndex.Field, TableIndex.MethodDef);

        private static readonly Coded IMPLEMENTATION = new Coded(
            2, TableIndex.File, TableIndex.AssemblyRef, TableIndex.ExportedType);

        private static readonly Coded CUSTOM_ATTRIBUTE_TYPE = new Coded(
            3, TableIndex.MethodDef, TableIndex.MemberRef);

        private static readonly Coded RESOLUTION_SCOPE = new Coded(
            2, TableIndex.Module, TableIndex.ModuleRef, TableIndex.AssemblyRef, TableIndex.TypeRef);

        private static readonly Coded TYPE_OR_METHOD_DEF = new Coded(1, TableIndex.TypeDef, TableIndex.MethodDef);

        private static Column C(Col kind) => new Column(kind);

        private static Column T(TableIndex target) => new Column(Col.Table, target);

        private static Column K(Coded coding) => new Column(Col.Coded, coding: coding);

        /// <summary>
        /// The columns of each table of Partition II section 22, in table-number order. A table that is not here
        /// makes the image's identity raw.
        /// </summary>
        private static readonly SortedDictionary<TableIndex, Column[]> SCHEMA =
            new SortedDictionary<TableIndex, Column[]> {
                { TableIndex.Module, new[] { C(Col.U2), C(Col.Str), C(Col.Mvid), C(Col.Guid), C(Col.Guid) } },
                { TableIndex.TypeRef, new[] { K(RESOLUTION_SCOPE), C(Col.Str), C(Col.Str) } },
                {
                    TableIndex.TypeDef,
                    new[] {
                        C(Col.U4), C(Col.Str), C(Col.Str), K(TYPE_DEF_OR_REF), T(TableIndex.Field),
                        T(TableIndex.MethodDef)
                    }
                },
                { TableIndex.Field, new[] { C(Col.U2), C(Col.Str), C(Col.Blob) } },
                {
                    TableIndex.MethodDef,
                    new[] { C(Col.MethodRva), C(Col.U2), C(Col.U2), C(Col.Str), C(Col.Blob), T(TableIndex.Param) }
                },
                { TableIndex.Param, new[] { C(Col.U2), C(Col.U2), C(Col.Str) } },
                { TableIndex.InterfaceImpl, new[] { T(TableIndex.TypeDef), K(TYPE_DEF_OR_REF) } },
                { TableIndex.MemberRef, new[] { K(MEMBER_REF_PARENT), C(Col.Str), C(Col.Blob) } },
                { TableIndex.Constant, new[] { C(Col.U2), K(HAS_CONSTANT), C(Col.Blob) } },
                { TableIndex.CustomAttribute, new[] { K(HAS_CUSTOM_ATTRIBUTE), K(CUSTOM_ATTRIBUTE_TYPE), C(Col.Blob) } },
                { TableIndex.FieldMarshal, new[] { K(HAS_FIELD_MARSHAL), C(Col.Blob) } },
                { TableIndex.DeclSecurity, new[] { C(Col.U2), K(HAS_DECL_SECURITY), C(Col.Blob) } },
                { TableIndex.ClassLayout, new[] { C(Col.U2), C(Col.U4), T(TableIndex.TypeDef) } },
                { TableIndex.FieldLayout, new[] { C(Col.U4), T(TableIndex.Field) } },
                { TableIndex.StandAloneSig, new[] { C(Col.Blob) } },
                { TableIndex.EventMap, new[] { T(TableIndex.TypeDef), T(TableIndex.Event) } },
                { TableIndex.Event, new[] { C(Col.U2), C(Col.Str), K(TYPE_DEF_OR_REF) } },
                { TableIndex.PropertyMap, new[] { T(TableIndex.TypeDef), T(TableIndex.Property) } },
                { TableIndex.Property, new[] { C(Col.U2), C(Col.Str), C(Col.Blob) } },
                { TableIndex.MethodSemantics, new[] { C(Col.U2), T(TableIndex.MethodDef), K(HAS_SEMANTICS) } },
                {
                    TableIndex.MethodImpl,
                    new[] { T(TableIndex.TypeDef), K(METHOD_DEF_OR_REF), K(METHOD_DEF_OR_REF) }
                },
                { TableIndex.ModuleRef, new[] { C(Col.Str) } },
                { TableIndex.TypeSpec, new[] { C(Col.Blob) } },
                {
                    TableIndex.ImplMap,
                    new[] { C(Col.U2), K(MEMBER_FORWARDED), C(Col.Str), T(TableIndex.ModuleRef) }
                },
                { TableIndex.FieldRva, new[] { C(Col.FieldRva), T(TableIndex.Field) } },
                {
                    TableIndex.Assembly,
                    new[] {
                        C(Col.U4), C(Col.U2), C(Col.U2), C(Col.U2), C(Col.U2), C(Col.U4), C(Col.Blob), C(Col.Str),
                        C(Col.Str)
                    }
                },
                { TableIndex.AssemblyProcessor, new[] { C(Col.U4) } },
                { TableIndex.AssemblyOS, new[] { C(Col.U4), C(Col.U4), C(Col.U4) } },
                {
                    TableIndex.AssemblyRef,
                    new[] {
                        C(Col.U2), C(Col.U2), C(Col.U2), C(Col.U2), C(Col.U4), C(Col.Blob), C(Col.Str), C(Col.Str),
                        C(Col.Blob)
                    }
                },
                { TableIndex.AssemblyRefProcessor, new[] { C(Col.U4), T(TableIndex.AssemblyRef) } },
                {
                    TableIndex.AssemblyRefOS,
                    new[] { C(Col.U4), C(Col.U4), C(Col.U4), T(TableIndex.AssemblyRef) }
                },
                { TableIndex.File, new[] { C(Col.U4), C(Col.Str), C(Col.Blob) } },
                {
                    TableIndex.ExportedType,
                    new[] { C(Col.U4), C(Col.U4), C(Col.Str), C(Col.Str), K(IMPLEMENTATION) }
                },
                {
                    TableIndex.ManifestResource,
                    new[] { C(Col.ResourceOffset), C(Col.U4), C(Col.Str), K(IMPLEMENTATION) }
                },
                { TableIndex.NestedClass, new[] { T(TableIndex.TypeDef), T(TableIndex.TypeDef) } },
                {
                    TableIndex.GenericParam,
                    new[] { C(Col.U2), C(Col.U2), K(TYPE_OR_METHOD_DEF), C(Col.Str) }
                },
                { TableIndex.MethodSpec, new[] { K(METHOD_DEF_OR_REF), C(Col.Blob) } },
                { TableIndex.GenericParamConstraint, new[] { T(TableIndex.GenericParam), K(TYPE_DEF_OR_REF) } }
            };

        private const string INFORMATIONAL_VERSION_NAMESPACE = "System.Reflection";
        private const string INFORMATIONAL_VERSION_NAME = "AssemblyInformationalVersionAttribute";

        /// <summary>Returns the content identity of an assembly image.</summary>
        /// <param name="image">the bytes of the PE file</param>
        /// <returns>a lower-case hexadecimal SHA-256, or <c>raw:</c> and the SHA-256 of the whole file</returns>
        public static string Compute(byte[] image)
        {
            if (image == null) {
                throw new ArgumentNullException(nameof(image));
            }

            string normalized;
            try {
                normalized = ComputeNormalized(image);
            }
            catch (Exception ex) when (
                ex is BadImageFormatException ||
                ex is InvalidOperationException ||
                ex is ArgumentException ||
                ex is IndexOutOfRangeException ||
                ex is IOException) {
                normalized = null;
            }

            return normalized ?? RAW_PREFIX + Hex(SHA256.HashData(image));
        }

        /// <summary>Returns the module MVID written in an image, or null when it cannot be read.</summary>
        public static Guid? ReadMvid(byte[] image)
        {
            try {
                using (var peReader = new PEReader(new MemoryStream(image, false))) {
                    if (!peReader.HasMetadata) {
                        return null;
                    }

                    var reader = peReader.GetMetadataReader();
                    return reader.GetGuid(reader.GetModuleDefinition().Mvid);
                }
            }
            catch (Exception ex) when (
                ex is BadImageFormatException ||
                ex is InvalidOperationException ||
                ex is ArgumentException ||
                ex is IndexOutOfRangeException) {
                return null;
            }
        }

        // Returns null when the image holds anything outside the normalized form.
        private static string ComputeNormalized(byte[] image)
        {
            using (var peReader = new PEReader(new MemoryStream(image, false))) {
                if (!peReader.HasMetadata) {
                    return null;
                }

                var headers = peReader.PEHeaders;
                var reader = peReader.GetMetadataReader();
                var context = new Context(image, peReader, reader);
                if (!context.ReadTableStreamHeader()) {
                    return null;
                }

                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)) {
                    var writer = new HashWriter(hash);
                    writer.Tag('H');
                    writer.U4((uint) headers.CoffHeader.Machine);
                    writer.U4((uint) headers.CorHeader.Flags);
                    writer.U4((uint) headers.CorHeader.EntryPointTokenOrRelativeVirtualAddress);
                    writer.Bytes(Encoding.UTF8.GetBytes(reader.MetadataVersion));

                    foreach (var entry in SCHEMA) {
                        context.HashTable(writer, entry.Key, entry.Value);
                    }

                    writer.Tag('U');
                    writer.Bytes(context.Heap(HeapIndex.UserString));

                    return Hex(hash.GetHashAndReset());
                }
            }
        }

        private static string Hex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) {
                builder.Append(b.ToString("x2"));
            }

            return builder.ToString();
        }

        private sealed class HashWriter
        {
            private readonly IncrementalHash _hash;
            private readonly byte[] _scratch = new byte[4];

            public HashWriter(IncrementalHash hash)
            {
                _hash = hash;
            }

            public void Tag(char tag)
            {
                _scratch[0] = (byte) tag;
                _hash.AppendData(_scratch, 0, 1);
            }

            public void U4(uint value)
            {
                _scratch[0] = (byte) value;
                _scratch[1] = (byte) (value >> 8);
                _scratch[2] = (byte) (value >> 16);
                _scratch[3] = (byte) (value >> 24);
                _hash.AppendData(_scratch, 0, 4);
            }

            public void Bytes(byte[] bytes)
            {
                Bytes(bytes, 0, bytes.Length);
            }

            public void Bytes(
                byte[] bytes,
                int offset,
                int count)
            {
                U4((uint) count);
                _hash.AppendData(bytes, offset, count);
            }
        }

        private sealed class Context
        {
            private readonly byte[] _image;
            private readonly PEReader _peReader;
            private readonly MetadataReader _reader;
            private readonly int _metadataStart;
            private bool _wideStrings;
            private bool _wideGuids;
            private bool _wideBlobs;
            private HashSet<int> _informationalVersionRows;

            public Context(
                byte[] image,
                PEReader peReader,
                MetadataReader reader)
            {
                _image = image;
                _peReader = peReader;
                _reader = reader;
                _metadataStart = peReader.PEHeaders.MetadataStartOffset;
            }

            /// <summary>
            /// Reads the metadata root and the table stream header. Returns false when the image holds an
            /// uncompressed table stream or any table outside the schema.
            /// </summary>
            public bool ReadTableStreamHeader()
            {
                var root = _metadataStart;
                if (ReadU4(root) != 0x424A5342) {
                    throw new BadImageFormatException("no metadata signature");
                }

                var versionLength = (int) ReadU4(root + 12);
                var position = root + 16 + versionLength + 2;
                var streams = ReadU2(position);
                position += 2;
                int? tableStream = null;
                for (var i = 0; i < streams; i++) {
                    var offset = (int) ReadU4(position);
                    var nameStart = position + 8;
                    var nameEnd = nameStart;
                    while (At(nameEnd) != 0) {
                        nameEnd++;
                    }

                    var name = Encoding.ASCII.GetString(_image, nameStart, nameEnd - nameStart);
                    position = nameStart + ((nameEnd - nameStart + 1 + 3) & ~3);
                    if (name == "#-") {
                        return false;
                    }

                    if (name == "#~") {
                        tableStream = root + offset;
                    }
                }

                if (tableStream == null) {
                    throw new BadImageFormatException("no table stream");
                }

                var heapSizes = At(tableStream.Value + 6);
                _wideStrings = (heapSizes & 0x01) != 0;
                _wideGuids = (heapSizes & 0x02) != 0;
                _wideBlobs = (heapSizes & 0x04) != 0;
                var valid = ReadU4(tableStream.Value + 8) | ((ulong) ReadU4(tableStream.Value + 12) << 32);
                for (var table = 0; table < 64; table++) {
                    if ((valid & (1UL << table)) != 0 && !SCHEMA.ContainsKey((TableIndex) table)) {
                        return false;
                    }
                }

                return true;
            }

            public void HashTable(
                HashWriter writer,
                TableIndex table,
                Column[] columns)
            {
                var rows = _reader.GetTableRowCount(table);
                writer.Tag('T');
                writer.U4((uint) table);
                writer.U4((uint) rows);
                if (rows == 0) {
                    return;
                }

                var sizes = new int[columns.Length];
                var rowSize = 0;
                for (var i = 0; i < columns.Length; i++) {
                    sizes[i] = SizeOf(columns[i]);
                    rowSize += sizes[i];
                }

                if (rowSize != _reader.GetTableRowSize(table)) {
                    throw new BadImageFormatException("unexpected row size of table " + table);
                }

                var position = _metadataStart + _reader.GetTableMetadataOffset(table);
                for (var row = 1; row <= rows; row++) {
                    for (var i = 0; i < columns.Length; i++) {
                        var value = sizes[i] == 2 ? (uint) ReadU2(position) : ReadU4(position);
                        position += sizes[i];
                        HashColumn(writer, table, row, i, columns[i], value);
                    }
                }
            }

            private int SizeOf(Column column)
            {
                switch (column.Kind) {
                    case Col.U2:
                        return 2;

                    case Col.U4:
                    case Col.MethodRva:
                    case Col.FieldRva:
                    case Col.ResourceOffset:
                        return 4;

                    case Col.Str:
                        return _wideStrings ? 4 : 2;

                    case Col.Guid:
                    case Col.Mvid:
                        return _wideGuids ? 4 : 2;

                    case Col.Blob:
                        return _wideBlobs ? 4 : 2;

                    case Col.Table:
                        return _reader.GetTableRowCount(column.Target) > 0xFFFF ? 4 : 2;

                    case Col.Coded: {
                        var max = 0;
                        foreach (var table in column.Coding.Tables) {
                            max = Math.Max(max, _reader.GetTableRowCount(table));
                        }

                        return max < (1 << (16 - column.Coding.TagBits)) ? 2 : 4;
                    }

                    default:
                        throw new InvalidOperationException("unknown column kind " + column.Kind);
                }
            }

            private void HashColumn(
                HashWriter writer,
                TableIndex table,
                int row,
                int index,
                Column column,
                uint value)
            {
                switch (column.Kind) {
                    case Col.U2:
                    case Col.U4:
                    case Col.Table:
                    case Col.Coded:
                        writer.U4(value);
                        return;

                    case Col.Mvid:
                        writer.Tag('M');
                        return;

                    case Col.Str:
                        writer.Tag('S');
                        HashString(writer, value);
                        return;

                    case Col.Guid:
                        writer.Tag('G');
                        if (value == 0) {
                            writer.U4(0);
                        }
                        else {
                            writer.Bytes(_image, HeapStart(HeapIndex.Guid) + (int) (value - 1) * 16, 16);
                        }

                        return;

                    case Col.Blob:
                        writer.Tag('B');
                        if (table == TableIndex.CustomAttribute && IsInformationalVersion(row)) {
                            HashInformationalVersion(writer, value);
                        }
                        else {
                            HashBlob(writer, value);
                        }

                        return;

                    case Col.MethodRva:
                        writer.Tag('R');
                        HashMethodBody(writer, value);
                        return;

                    case Col.FieldRva:
                        writer.Tag('F');
                        HashFieldData(writer, row, value);
                        return;

                    case Col.ResourceOffset:
                        writer.Tag('E');
                        HashResource(writer, row, value);
                        return;

                    default:
                        throw new InvalidOperationException("unknown column kind " + column.Kind);
                }
            }

            private void HashString(
                HashWriter writer,
                uint offset)
            {
                var heap = HeapStart(HeapIndex.String);
                var start = heap + (int) offset;
                CheckInHeap(HeapIndex.String, (int) offset);
                var end = start;
                while (At(end) != 0) {
                    end++;
                }

                writer.Bytes(_image, start, end - start);
            }

            private void HashBlob(
                HashWriter writer,
                uint offset)
            {
                var (start, length) = Blob(offset);
                writer.Bytes(_image, start, length);
            }

            private (int start, int length) Blob(uint offset)
            {
                CheckInHeap(HeapIndex.Blob, (int) offset);
                var position = HeapStart(HeapIndex.Blob) + (int) offset;
                var length = ReadCompressed(ref position);
                Check(position, length);
                return (position, length);
            }

            // The value of AssemblyInformationalVersionAttribute without its "+<suffix>".
            private void HashInformationalVersion(
                HashWriter writer,
                uint offset)
            {
                var (start, length) = Blob(offset);
                var end = start + length;
                if (length < 3 || At(start) != 1 || At(start + 1) != 0 || At(start + 2) == 0xFF) {
                    writer.Bytes(_image, start, length);
                    return;
                }

                var position = start + 2;
                var textLength = ReadCompressed(ref position);
                if (position + textLength > end) {
                    writer.Bytes(_image, start, length);
                    return;
                }

                var kept = textLength;
                for (var i = 0; i < textLength; i++) {
                    if (At(position + i) == (byte) '+') {
                        kept = i;
                        break;
                    }
                }

                writer.Tag('I');
                writer.Bytes(_image, position, kept);
                writer.Bytes(_image, position + textLength, end - position - textLength);
            }

            private bool IsInformationalVersion(int row)
            {
                if (_informationalVersionRows == null) {
                    _informationalVersionRows = new HashSet<int>();
                    foreach (var handle in _reader.CustomAttributes) {
                        var attribute = _reader.GetCustomAttribute(handle);
                        if (IsInformationalVersionConstructor(attribute.Constructor)) {
                            _informationalVersionRows.Add(MetadataTokens.GetRowNumber(handle));
                        }
                    }
                }

                return _informationalVersionRows.Contains(row);
            }

            private bool IsInformationalVersionConstructor(EntityHandle constructor)
            {
                EntityHandle type;
                if (constructor.Kind == HandleKind.MemberReference) {
                    type = _reader.GetMemberReference((MemberReferenceHandle) constructor).Parent;
                }
                else if (constructor.Kind == HandleKind.MethodDefinition) {
                    type = _reader.GetMethodDefinition((MethodDefinitionHandle) constructor).GetDeclaringType();
                }
                else {
                    return false;
                }

                if (type.Kind == HandleKind.TypeReference) {
                    var reference = _reader.GetTypeReference((TypeReferenceHandle) type);
                    return _reader.StringComparer.Equals(reference.Name, INFORMATIONAL_VERSION_NAME) &&
                           _reader.StringComparer.Equals(reference.Namespace, INFORMATIONAL_VERSION_NAMESPACE);
                }

                if (type.Kind == HandleKind.TypeDefinition) {
                    var definition = _reader.GetTypeDefinition((TypeDefinitionHandle) type);
                    return _reader.StringComparer.Equals(definition.Name, INFORMATIONAL_VERSION_NAME) &&
                           _reader.StringComparer.Equals(definition.Namespace, INFORMATIONAL_VERSION_NAMESPACE);
                }

                return false;
            }

            private void HashMethodBody(
                HashWriter writer,
                uint rva)
            {
                if (rva == 0) {
                    writer.U4(0);
                    return;
                }

                var body = _peReader.GetMethodBody((int) rva);
                writer.Bytes(_image, FileOffset((int) rva, out _), body.Size);
            }

            private void HashFieldData(
                HashWriter writer,
                int row,
                uint rva)
            {
                if (rva == 0) {
                    writer.U4(0);
                    return;
                }

                var offset = FileOffset((int) rva, out var sectionEnd);
                var fieldColumn = _reader.GetTableRowSize(TableIndex.FieldRva) - 4;
                var rowStart = _metadataStart + _reader.GetTableMetadataOffset(TableIndex.FieldRva) +
                               (row - 1) * _reader.GetTableRowSize(TableIndex.FieldRva);
                var fieldRow = fieldColumn == 2 ? ReadU2(rowStart + 4) : (int) ReadU4(rowStart + 4);
                var size = FieldDataSize(fieldRow);
                var available = sectionEnd - offset;
                if (size < 0 || size > available) {
                    // unknown size: everything to the end of the section, which can only make more images differ
                    size = available;
                }

                writer.Bytes(_image, offset, size);
            }

            // The size of a field's initial data from its type, or -1 when it cannot be determined.
            private int FieldDataSize(int fieldRow)
            {
                if (fieldRow < 1 || fieldRow > _reader.GetTableRowCount(TableIndex.Field)) {
                    return -1;
                }

                var field = _reader.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(fieldRow));
                var signature = _reader.GetBlobReader(field.Signature);
                if (signature.ReadByte() != 0x06) {
                    return -1;
                }

                while (true) {
                    var element = signature.ReadByte();
                    switch (element) {
                        case 0x1F: // CMOD_REQD
                        case 0x20: // CMOD_OPT
                            signature.ReadCompressedInteger();
                            continue;

                        case 0x02: // BOOLEAN
                        case 0x04: // I1
                        case 0x05: // U1
                            return 1;

                        case 0x03: // CHAR
                        case 0x06: // I2
                        case 0x07: // U2
                            return 2;

                        case 0x08: // I4
                        case 0x09: // U4
                        case 0x0C: // R4
                            return 4;

                        case 0x0A: // I8
                        case 0x0B: // U8
                        case 0x0D: // R8
                            return 8;

                        case 0x11: { // VALUETYPE
                            var handle = signature.ReadTypeHandle();
                            if (handle.Kind != HandleKind.TypeDefinition) {
                                return -1;
                            }

                            var layout = _reader.GetTypeDefinition((TypeDefinitionHandle) handle).GetLayout();
                            return layout.Size > 0 ? layout.Size : -1;
                        }

                        default:
                            return -1;
                    }
                }
            }

            private void HashResource(
                HashWriter writer,
                int row,
                uint offset)
            {
                var resource = _reader.GetManifestResource(MetadataTokens.ManifestResourceHandle(row));
                if (!resource.Implementation.IsNil) {
                    writer.U4(offset);
                    return;
                }

                var directory = _peReader.PEHeaders.CorHeader.ResourcesDirectory;
                if (directory.Size < 4 || offset > (uint) directory.Size - 4) {
                    throw new BadImageFormatException("resource offset outside the resources directory");
                }

                var start = FileOffset(directory.RelativeVirtualAddress + (int) offset, out _);
                var length = (int) ReadU4(start);
                Check(start + 4, length);
                writer.Bytes(_image, start + 4, length);
            }

            public byte[] Heap(HeapIndex heap)
            {
                var size = _reader.GetHeapSize(heap);
                var result = new byte[size];
                if (size > 0) {
                    var start = HeapStart(heap);
                    Check(start, size);
                    Array.Copy(_image, start, result, 0, size);
                }

                return result;
            }

            private int HeapStart(HeapIndex heap)
            {
                return _metadataStart + _reader.GetHeapMetadataOffset(heap);
            }

            private void CheckInHeap(
                HeapIndex heap,
                int offset)
            {
                if (offset < 0 || offset >= Math.Max(1, _reader.GetHeapSize(heap))) {
                    throw new BadImageFormatException("heap reference outside its heap");
                }
            }

            private int FileOffset(
                int rva,
                out int sectionEnd)
            {
                var headers = _peReader.PEHeaders;
                var index = headers.GetContainingSectionIndex(rva);
                if (index < 0) {
                    throw new BadImageFormatException("RVA outside every section");
                }

                var section = headers.SectionHeaders[index];
                var offset = rva - section.VirtualAddress + section.PointerToRawData;
                sectionEnd = Math.Min(_image.Length, section.PointerToRawData + section.SizeOfRawData);
                if (offset < 0 || offset >= sectionEnd) {
                    throw new BadImageFormatException("RVA outside the section's data");
                }

                return offset;
            }

            private int ReadCompressed(ref int position)
            {
                var first = At(position);
                if ((first & 0x80) == 0) {
                    position += 1;
                    return first;
                }

                if ((first & 0xC0) == 0x80) {
                    var value = ((first & 0x3F) << 8) | At(position + 1);
                    position += 2;
                    return value;
                }

                if ((first & 0xE0) == 0xC0) {
                    var value = ((first & 0x1F) << 24) | (At(position + 1) << 16) | (At(position + 2) << 8) |
                                At(position + 3);
                    position += 4;
                    return value;
                }

                throw new BadImageFormatException("invalid compressed integer");
            }

            private void Check(
                int start,
                int length)
            {
                if (start < 0 || length < 0 || start > _image.Length - length) {
                    throw new BadImageFormatException("data outside the image");
                }
            }

            private byte At(int position)
            {
                Check(position, 1);
                return _image[position];
            }

            private int ReadU2(int position)
            {
                Check(position, 2);
                return _image[position] | (_image[position + 1] << 8);
            }

            private uint ReadU4(int position)
            {
                Check(position, 4);
                return (uint) (_image[position] | (_image[position + 1] << 8) | (_image[position + 2] << 16) |
                               (_image[position + 3] << 24));
            }
        }
    }
}
