using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace com.espertech.esper.compiler.@internal.util
{
    /// <summary>
    /// Assembly images written as raw metadata: one row in each table of ECMA-335 Partition II section 22, any one
    /// of which a test can change in a single column.  The images are read, never loaded.
    /// <para>
    /// System.Reflection.Metadata refuses a table stream that holds any of the four processor and OS tables
    /// ("Unknown tables"), so an image has them only when asked for, or when one of them is the changed table.
    /// </para>
    /// </summary>
    internal static class SupportMetadataImages
    {
        public static readonly Guid DEFAULT_MVID = new Guid("11111111-2222-3333-4444-555555555555");

        public static readonly TableIndex[] PROCESSOR_AND_OS_TABLES = {
            TableIndex.AssemblyProcessor, TableIndex.AssemblyOS,
            TableIndex.AssemblyRefProcessor, TableIndex.AssemblyRefOS
        };

        /// <summary>
        /// Builds the image.  When <paramref name="changed"/> names a table, one column of its row has another value;
        /// nothing else differs.
        /// </summary>
        public static byte[] Build(
            TableIndex? changed = null,
            Guid? mvid = null,
            bool encodingLog = false,
            bool processorAndOsTables = false)
        {
            string Name(
                TableIndex table,
                string name) => changed == table ? name + "B" : name + "A";

            int Number(TableIndex table) => changed == table ? 2 : 1;

            var metadata = new MetadataBuilder();
            BlobHandle Blob(params byte[] bytes) => metadata.GetOrAddBlob(bytes);
            StringHandle Text(string text) => metadata.GetOrAddString(text);

            var ilStream = new BlobBuilder();
            var bodies = new MethodBodyStreamEncoder(ilStream);
            var il = new InstructionEncoder(new BlobBuilder());
            il.OpCode(ILOpCode.Ret);
            var body = bodies.AddMethodBody(il);

            var fieldData = new BlobBuilder();
            fieldData.WriteInt32(12345);
            fieldData.WriteInt32(67890);
            var resources = new BlobBuilder();
            resources.WriteInt32(4);
            resources.WriteInt32(42);

            var intFieldSignature = Blob(0x06, 0x08); // FIELD int32
            var voidMethodSignature = Blob(0x00, 0x00, 0x01); // no parameters, returns void
            var oneParameterSignature = Blob(0x00, 0x01, 0x01, 0x08); // (int32) returns void
            var genericMethodSignature = Blob(0x10, 0x01, 0x00, 0x01); // one generic parameter

            metadata.AddModule(
                0,
                Text(Name(TableIndex.Module, "Module")),
                metadata.GetOrAddGuid(mvid ?? DEFAULT_MVID),
                default,
                default);
            metadata.AddAssembly(
                Text("Raw"),
                new System.Version(1, Number(TableIndex.Assembly), 0, 0),
                default,
                default,
                0,
                AssemblyHashAlgorithm.Sha1);
            var assemblyReference = metadata.AddAssemblyReference(
                Text("System.Runtime"),
                new System.Version(8, Number(TableIndex.AssemblyRef), 0, 0),
                default,
                default,
                default,
                default);
            var typeReference = metadata.AddTypeReference(
                assemblyReference, Text("System"), Text(Name(TableIndex.TypeRef, "Referenced")));
            var otherTypeReference = metadata.AddTypeReference(assemblyReference, Text("System"), Text("Other"));
            var moduleReference = metadata.AddModuleReference(Text(Name(TableIndex.ModuleRef, "native")));

            metadata.AddTypeDefinition(
                default, default, Text("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var type = metadata.AddTypeDefinition(
                TypeAttributes.Public | (changed == TableIndex.TypeDef ? TypeAttributes.Sealed : 0),
                Text("Raw"), Text("Holder"), typeReference,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var nested = metadata.AddTypeDefinition(
                TypeAttributes.NestedPublic, default, Text("Inner"), typeReference,
                MetadataTokens.FieldDefinitionHandle(3), MetadataTokens.MethodDefinitionHandle(4));
            var third = metadata.AddTypeDefinition(
                TypeAttributes.Public, Text("Raw"), Text("Third"), typeReference,
                MetadataTokens.FieldDefinitionHandle(3), MetadataTokens.MethodDefinitionHandle(4));

            var field = metadata.AddFieldDefinition(
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.HasFieldRVA |
                (changed == TableIndex.Field ? FieldAttributes.InitOnly : 0),
                Text("Data"),
                intFieldSignature);
            var otherField = metadata.AddFieldDefinition(
                FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.HasFieldRVA,
                Text("OtherData"),
                intFieldSignature);

            var parameter = MetadataTokens.ParameterHandle(1);
            var method = metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.Static,
                changed == TableIndex.MethodDef ? MethodImplAttributes.NoInlining : MethodImplAttributes.IL,
                Text("Run"), oneParameterSignature, body, parameter);
            var second = metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                Text("Second"), voidMethodSignature, body, MetadataTokens.ParameterHandle(2));
            var native = metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.PinvokeImpl,
                MethodImplAttributes.IL, Text("Native"), voidMethodSignature, -1,
                MetadataTokens.ParameterHandle(2));

            metadata.AddParameter(ParameterAttributes.HasFieldMarshal, Text(Name(TableIndex.Param, "value")), 1);
            metadata.AddInterfaceImplementation(
                type, changed == TableIndex.InterfaceImpl ? otherTypeReference : typeReference);
            var member = metadata.AddMemberReference(
                typeReference, Text(Name(TableIndex.MemberRef, ".ctor")), voidMethodSignature);
            metadata.AddConstant(field, Number(TableIndex.Constant));
            metadata.AddCustomAttribute(
                EntityHandle.AssemblyDefinition, member, Blob(1, 0, (byte) Number(TableIndex.CustomAttribute), 0));
            metadata.AddMarshallingDescriptor(parameter, Blob(changed == TableIndex.FieldMarshal ? (byte) 8 : (byte) 7));
            metadata.AddDeclarativeSecurityAttribute(
                type, DeclarativeSecurityAction.Demand, Blob(0x2E, (byte) Number(TableIndex.DeclSecurity)));
            metadata.AddTypeLayout(third, 0, (uint) (8 * Number(TableIndex.ClassLayout)));
            metadata.AddFieldLayout(field, 4 * Number(TableIndex.FieldLayout));
            metadata.AddStandaloneSignature(
                Blob(0x07, 0x01, changed == TableIndex.StandAloneSig ? (byte) 0x0A : (byte) 0x08));

            metadata.AddEventMap(changed == TableIndex.EventMap ? nested : type, MetadataTokens.EventDefinitionHandle(1));
            var eventHandle = metadata.AddEvent(
                EventAttributes.None, Text(Name(TableIndex.Event, "Changed")), typeReference);
            metadata.AddPropertyMap(
                changed == TableIndex.PropertyMap ? nested : type, MetadataTokens.PropertyDefinitionHandle(1));
            metadata.AddProperty(
                PropertyAttributes.None, Text(Name(TableIndex.Property, "Value")), Blob(0x08, 0x00, 0x08));
            metadata.AddMethodSemantics(
                eventHandle,
                changed == TableIndex.MethodSemantics ? MethodSemanticsAttributes.Remover : MethodSemanticsAttributes.Adder,
                method);
            metadata.AddMethodImplementation(type, changed == TableIndex.MethodImpl ? second : method, member);

            metadata.AddTypeSpecification(Blob(0x1D, changed == TableIndex.TypeSpec ? (byte) 0x0A : (byte) 0x08));
            metadata.AddMethodImport(
                native, MethodImportAttributes.None, Text(Name(TableIndex.ImplMap, "entry")), moduleReference);
            metadata.AddFieldRelativeVirtualAddress(changed == TableIndex.FieldRva ? otherField : field, 0);

            var file = metadata.AddAssemblyFile(
                Text("part.bin"), Blob(1, 2, 3, (byte) Number(TableIndex.File)), false);
            metadata.AddExportedType(
                TypeAttributes.Public, Text("Raw"), Text(Name(TableIndex.ExportedType, "Exported")), file, 0);
            metadata.AddManifestResource(
                ManifestResourceAttributes.Public, Text(Name(TableIndex.ManifestResource, "resource")), default, 0);
            metadata.AddNestedType(nested, changed == TableIndex.NestedClass ? third : type);

            var generic = metadata.AddGenericParameter(
                method, GenericParameterAttributes.None, Text(Name(TableIndex.GenericParam, "T")), 0);
            metadata.AddMethodSpecification(
                member, Blob(0x0A, 0x01, changed == TableIndex.MethodSpec ? (byte) 0x0A : (byte) 0x08));
            metadata.AddGenericParameterConstraint(
                generic, changed == TableIndex.GenericParamConstraint ? otherTypeReference : typeReference);

            if (encodingLog) {
                metadata.AddEncLogEntry(type, EditAndContinueOperation.Default);
            }

            var peBuilder = new ManagedPEBuilder(
                new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata, suppressValidation: true),
                ilStream,
                mappedFieldData: fieldData,
                managedResources: resources,
                deterministicIdProvider: content => new BlobContentId(DEFAULT_MVID, 1));
            var image = new BlobBuilder();
            peBuilder.Serialize(image);

            if (processorAndOsTables || (changed != null && PROCESSOR_AND_OS_TABLES.Contains(changed.Value))) {
                return AddUnwritableTables(image.ToArray(), changed);
            }

            return image.ToArray();
        }

        // MetadataBuilder has no way to write the four processor and OS tables, so their rows are put into the
        // serialized table stream.
        private static byte[] AddUnwritableTables(
            byte[] image,
            TableIndex? changed)
        {
            int assemblyReferenceStart;
            int assemblyReferenceEnd;
            using (var reader = new PEReader(new MemoryStream(image))) {
                var metadata = reader.GetMetadataReader();
                assemblyReferenceStart = metadata.GetTableMetadataOffset(TableIndex.AssemblyRef);
                assemblyReferenceEnd = assemblyReferenceStart +
                                       metadata.GetTableRowCount(TableIndex.AssemblyRef) *
                                       metadata.GetTableRowSize(TableIndex.AssemblyRef);
            }

            byte[] Row(
                TableIndex table,
                int columns,
                bool referencesAssembly)
            {
                var row = new MemoryStream();
                var writer = new BinaryWriter(row);
                for (var i = 0; i < columns; i++) {
                    writer.Write(changed == table && i == 0 ? 2 : 1);
                }

                if (referencesAssembly) {
                    writer.Write((ushort) 1);
                }

                return row.ToArray();
            }

            return RewriteTables(
                image,
                null,
                new[] {
                    (TableIndex.AssemblyProcessor, assemblyReferenceStart, Row(TableIndex.AssemblyProcessor, 1, false)),
                    (TableIndex.AssemblyOS, assemblyReferenceStart, Row(TableIndex.AssemblyOS, 3, false)),
                    (TableIndex.AssemblyRefProcessor, assemblyReferenceEnd, Row(TableIndex.AssemblyRefProcessor, 1, true)),
                    (TableIndex.AssemblyRefOS, assemblyReferenceEnd, Row(TableIndex.AssemblyRefOS, 3, true))
                });
        }

        /// <summary>Turns the image into one with an uncompressed table stream that has a field pointer table.</summary>
        public static byte[] WithPointerTable(byte[] image)
        {
            int fieldStart;
            int fields;
            using (var reader = new PEReader(new MemoryStream(image))) {
                var metadata = reader.GetMetadataReader();
                fieldStart = metadata.GetTableMetadataOffset(TableIndex.Field);
                fields = metadata.GetTableRowCount(TableIndex.Field);
            }

            var rows = new MemoryStream();
            var writer = new BinaryWriter(rows);
            for (var i = 1; i <= fields; i++) {
                writer.Write((ushort) i);
            }

            // one row per field: the row count of the pointer table is the number of bytes over the row size
            return RewriteTables(
                image,
                "#-",
                new[] { (TableIndex.FieldPtr, fieldStart, rows.ToArray()) },
                fields);
        }

        /// <summary>
        /// Writes a new metadata root with rows inserted at the given offsets (from the start of the old root), and
        /// places it at the end of the last section.
        /// </summary>
        private static byte[] RewriteTables(
            byte[] image,
            string tableStreamName,
            (TableIndex table, int offset, byte[] row)[] insertions,
            int rowsPerInsertion = 1)
        {
            int metadataStart;
            int metadataSize;
            int corHeader;
            int peHeader;
            SectionHeader last;
            int lastIndex;
            using (var reader = new PEReader(new MemoryStream(image))) {
                metadataStart = reader.PEHeaders.MetadataStartOffset;
                metadataSize = reader.PEHeaders.MetadataSize;
                corHeader = reader.PEHeaders.CorHeaderStartOffset;
                peHeader = reader.PEHeaders.PEHeaderStartOffset;
                lastIndex = reader.PEHeaders.SectionHeaders.Length - 1;
                last = reader.PEHeaders.SectionHeaders[lastIndex];
            }

            var root = image.Skip(metadataStart).Take(metadataSize).ToArray();
            var versionLength = BitConverter.ToInt32(root, 12);
            var position = 16 + versionLength;
            var flags = BitConverter.ToUInt16(root, position);
            var streamCount = BitConverter.ToUInt16(root, position + 2);
            position += 4;

            var streams = new List<(string name, byte[] content, int offset)>();
            for (var i = 0; i < streamCount; i++) {
                var offset = BitConverter.ToInt32(root, position);
                var size = BitConverter.ToInt32(root, position + 4);
                var end = Array.IndexOf(root, (byte) 0, position + 8);
                var name = Encoding.ASCII.GetString(root, position + 8, end - position - 8);
                position += 8 + Align(end - position - 8 + 1);
                streams.Add((name, root.Skip(offset).Take(size).ToArray(), offset));
            }

            for (var i = 0; i < streams.Count; i++) {
                var (name, content, offset) = streams[i];
                if (name != "#~" && name != "#-") {
                    continue;
                }

                // the table stream: 24 bytes of header, one row count per present table, then the rows
                var valid = BitConverter.ToUInt64(content, 8);
                var counts = new SortedDictionary<int, int>();
                var cursor = 24;
                for (var table = 0; table < 64; table++) {
                    if ((valid & (1UL << table)) != 0) {
                        counts[table] = BitConverter.ToInt32(content, cursor);
                        cursor += 4;
                    }
                }

                var data = content.Skip(cursor).ToList();
                var dataStart = offset + cursor;
                // from the back, so that earlier offsets stay right; at one offset the higher table goes in first
                foreach (var insertion in insertions.OrderByDescending(_ => _.offset).ThenByDescending(_ => _.table)) {
                    data.InsertRange(insertion.offset - dataStart, insertion.row);
                    counts[(int) insertion.table] = rowsPerInsertion;
                    valid |= 1UL << (int) insertion.table;
                }

                var rewritten = new MemoryStream();
                var writer = new BinaryWriter(rewritten);
                writer.Write(content, 0, 8);
                writer.Write(valid);
                writer.Write(content, 16, 8);
                foreach (var count in counts.Values) {
                    writer.Write(count);
                }

                writer.Write(data.ToArray());
                while (rewritten.Length % 4 != 0) {
                    writer.Write((byte) 0);
                }

                streams[i] = (tableStreamName ?? name, rewritten.ToArray(), offset);
            }

            var newRoot = new MemoryStream();
            var rootWriter = new BinaryWriter(newRoot);
            rootWriter.Write(root, 0, 16 + versionLength);
            rootWriter.Write(flags);
            rootWriter.Write(streamCount);
            var next = (int) newRoot.Length + streams.Sum(_ => 8 + Align(_.name.Length + 1));
            foreach (var (name, content, _) in streams) {
                rootWriter.Write(next);
                rootWriter.Write(content.Length);
                var padded = new byte[Align(name.Length + 1)];
                Encoding.ASCII.GetBytes(name, 0, name.Length, padded, 0);
                rootWriter.Write(padded);
                next += content.Length;
            }

            foreach (var stream in streams) {
                rootWriter.Write(stream.content);
            }

            var metadata = newRoot.ToArray();
            const int fileAlignment = 512;
            const int sectionAlignment = 0x2000;
            var appendAt = image.Length;
            var rawSize = (appendAt + metadata.Length - last.PointerToRawData + fileAlignment - 1) /
                fileAlignment * fileAlignment;
            var result = new byte[last.PointerToRawData + rawSize];
            Array.Copy(image, result, image.Length);
            Array.Copy(metadata, 0, result, appendAt, metadata.Length);

            void Put(
                int at,
                int value) => Array.Copy(BitConverter.GetBytes(value), 0, result, at, 4);

            var virtualSize = appendAt - last.PointerToRawData + metadata.Length;
            // section headers follow the optional header: 224 bytes for PE32
            var sectionHeader = peHeader + 224 + 40 * lastIndex;
            Put(sectionHeader + 8, virtualSize);
            Put(sectionHeader + 16, rawSize);
            Put(
                peHeader + 56,
                (last.VirtualAddress + virtualSize + sectionAlignment - 1) / sectionAlignment * sectionAlignment);
            Put(corHeader + 8, last.VirtualAddress + appendAt - last.PointerToRawData);
            Put(corHeader + 12, metadata.Length);
            return result;
        }

        private static int Align(int length) => (length + 3) / 4 * 4;
    }
}
