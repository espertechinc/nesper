using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

using com.espertech.esper.common.@internal.util.identity;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

using NUnit.Framework;

namespace com.espertech.esper.compiler.@internal.util
{
    /// <summary>
    /// The content identity of an assembly image: unchanged by what a rebuild of unchanged source varies, changed by
    /// anything else.
    /// </summary>
    [TestFixture]
    public class TestAssemblyIdentity
    {
        private static readonly TableIndex[] TABLES = {
            TableIndex.Assembly, TableIndex.AssemblyOS, TableIndex.AssemblyProcessor, TableIndex.AssemblyRef,
            TableIndex.AssemblyRefOS, TableIndex.AssemblyRefProcessor, TableIndex.ClassLayout, TableIndex.Constant,
            TableIndex.CustomAttribute, TableIndex.DeclSecurity, TableIndex.Event, TableIndex.EventMap,
            TableIndex.ExportedType, TableIndex.Field, TableIndex.FieldLayout, TableIndex.FieldMarshal,
            TableIndex.FieldRva, TableIndex.File, TableIndex.GenericParam, TableIndex.GenericParamConstraint,
            TableIndex.ImplMap, TableIndex.InterfaceImpl, TableIndex.ManifestResource, TableIndex.MemberRef,
            TableIndex.MethodDef, TableIndex.MethodImpl, TableIndex.MethodSemantics, TableIndex.MethodSpec,
            TableIndex.Module, TableIndex.ModuleRef, TableIndex.NestedClass, TableIndex.Param, TableIndex.Property,
            TableIndex.PropertyMap, TableIndex.StandAloneSig, TableIndex.TypeDef, TableIndex.TypeRef,
            TableIndex.TypeSpec
        };

        private static string Identity(byte[] image)
        {
            return AssemblyContentIdentity.Compute(image);
        }

        private static byte[] Emit(
            string source,
            bool deterministic = true,
            string pdbPath = "one.pdb",
            string sourcePath = "one.cs",
            byte[] resource = null)
        {
            var platform = ((string) AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
                .Split(Path.PathSeparator)
                .Where(_ => Path.GetFileName(_).StartsWith("System.", StringComparison.Ordinal))
                .Select(_ => (MetadataReference) MetadataReference.CreateFromFile(_));
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: sourcePath);
            var compilation = CSharpCompilation.Create(
                "Identified",
                new[] { tree },
                platform,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: deterministic));
            var resources = resource == null
                ? null
                : new[] { new ResourceDescription("data", () => new MemoryStream(resource), true) };
            var image = new MemoryStream();
            var pdb = new MemoryStream();
            var result = compilation.Emit(
                image,
                pdb,
                manifestResources: resources,
                options: new EmitOptions(
                    debugInformationFormat: DebugInformationFormat.PortablePdb,
                    pdbFilePath: pdbPath));
            Assert.That(result.Success, Is.True, () => string.Join("\n", result.Diagnostics));
            return image.ToArray();
        }

        [Test]
        public void IdentityIgnoresRebuildVariation()
        {
            const string source =
                "using System.Reflection;\n" +
                "[assembly: AssemblyInformationalVersion(\"1.2.3+COMMIT\")]\n" +
                "public class Unchanged\n" +
                "{\n" +
                "    public static string Name() { return \"name\"; }\n" +
                "}\n";

            var one = source.Replace("COMMIT", "0123456789abcdef");
            var reference = Emit(one);
            var variants = new Dictionary<string, byte[]> {
                { "MVID and timestamp", Emit(one, deterministic: false) },
                { "PDB path", Emit(one, pdbPath: @"C:\another\and\much\longer\folder\two.pdb") },
                { "line endings (document checksum)", Emit(one.Replace("\n", "\r\n")) },
                { "commit stamp", Emit(source.Replace("COMMIT", "fedcba9876543210ffff")) },
                { "PE checksum", WithChecksum(reference, 0x12345678) }
            };

            foreach (var variant in variants) {
                Assert.That(variant.Value, Is.Not.EqualTo(reference), $"{variant.Key}: the images do not differ");
                Assert.That(Identity(variant.Value), Is.EqualTo(Identity(reference)), variant.Key);
            }

            // the version before the commit stamp still counts
            Assert.That(Identity(Emit(one.Replace("1.2.3", "1.2.4"))), Is.Not.EqualTo(Identity(reference)));
        }

        private static byte[] WithChecksum(
            byte[] image,
            int checksum)
        {
            var result = (byte[]) image.Clone();
            using var reader = new PEReader(new MemoryStream(image));
            BitConverter.GetBytes(checksum).CopyTo(result, reader.PEHeaders.PEHeaderStartOffset + 64);
            return result;
        }

        [Test]
        public void IdentityChangesWithEveryMetadataTable()
        {
            var reference = SupportMetadataImages.Build();
            using (var reader = new PEReader(new MemoryStream(reference))) {
                var metadata = reader.GetMetadataReader();
                Assert.That(TABLES.Distinct().Count(), Is.EqualTo(38));
                Assert.That(
                    TABLES.Except(SupportMetadataImages.PROCESSOR_AND_OS_TABLES)
                        .Where(_ => metadata.GetTableRowCount(_) == 0),
                    Is.Empty,
                    "tables the image has no row in");
            }

            var expected = Identity(reference);
            Assert.That(Identity(SupportMetadataImages.Build()), Is.EqualTo(expected));
            Assert.That(
                Identity(SupportMetadataImages.Build(mvid: Guid.NewGuid())),
                Is.EqualTo(expected),
                "the MVID alone changes the identity");

            var referenceWithAll = SupportMetadataImages.Build(processorAndOsTables: true);
            var expectedWithAll = Identity(referenceWithAll);

            Assert.Multiple(
                () => {
                    foreach (var table in TABLES) {
                        // the processor and OS tables are compared between two images that both hold them
                        var all = SupportMetadataImages.PROCESSOR_AND_OS_TABLES.Contains(table);
                        var variant = SupportMetadataImages.Build(table);
                        Assert.That(
                            variant,
                            Is.Not.EqualTo(all ? referenceWithAll : reference),
                            $"{table}: the variant does not differ");
                        Assert.That(
                            Identity(variant),
                            Is.Not.EqualTo(all ? expectedWithAll : expected),
                            table.ToString());
                    }
                });
        }

        private const string DATA_SOURCE =
            "public class Data\n" +
            "{\n" +
            "    public const int LIMIT = LIMIT_VALUE;\n" +
            "    public static readonly byte[] Bytes = new byte[] { BYTES };\n" +
            "    public static int Number() { return 1000000; }\n" +
            "    public static string Text() { return \"first-literal\"; }\n" +
            "}\n";

        [Test]
        public void IdentityChangesWithFieldInitialData()
        {
            var bytes = Enumerable.Range(0, 20000).Select(_ => (byte) (_ * 7)).ToArray();
            var source = DATA_SOURCE
                .Replace("LIMIT_VALUE", "10")
                .Replace("BYTES", string.Join(",", bytes));
            var resource = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            var reference = Emit(source, resource: resource);
            var expected = Identity(reference);

            int arrayOffset;
            int bodyOffset;
            int resourceOffset;
            using (var reader = new PEReader(new MemoryStream(reference))) {
                var metadata = reader.GetMetadataReader();
                var field = metadata.FieldDefinitions
                    .Select(metadata.GetFieldDefinition)
                    .Single(_ => (_.Attributes & FieldAttributes.HasFieldRVA) != 0);
                arrayOffset = OffsetOf(reader, field.GetRelativeVirtualAddress());

                var number = metadata.MethodDefinitions
                    .Select(metadata.GetMethodDefinition)
                    .Single(_ => metadata.GetString(_.Name) == "Number");
                bodyOffset = OffsetOf(reader, number.RelativeVirtualAddress);
                resourceOffset = OffsetOf(reader, reader.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress);
            }

            // ldc.i4 1000000
            var constantInBody = IndexOf(reference, new byte[] { 0x20, 0x40, 0x42, 0x0F, 0x00 }, bodyOffset) + 1;
            Assert.That(constantInBody, Is.LessThan(bodyOffset + 32));
            var literal = IndexOf(reference, Encoding.Unicode.GetBytes("first-literal"), 0);
            Assert.That(reference[arrayOffset + bytes.Length - 1], Is.EqualTo(bytes[bytes.Length - 1]));

            var variants = new Dictionary<string, byte[]> {
                { "last byte of the array", Flipped(reference, arrayOffset + bytes.Length - 1) },
                {
                    "const value",
                    Emit(
                        DATA_SOURCE.Replace("LIMIT_VALUE", "11").Replace("BYTES", string.Join(",", bytes)),
                        resource: resource)
                },
                { "method body", Flipped(reference, constantInBody) },
                { "string literal", Flipped(reference, literal) },
                { "resource", Flipped(reference, resourceOffset + 4 + resource.Length - 1) }
            };

            Assert.Multiple(
                () => {
                    foreach (var variant in variants) {
                        Assert.That(variant.Value, Is.Not.EqualTo(reference), variant.Key);
                        Assert.That(Identity(variant.Value), Is.Not.EqualTo(expected), variant.Key);
                    }
                });
        }

        private static int OffsetOf(
            PEReader reader,
            int relativeVirtualAddress)
        {
            var section = reader.PEHeaders.SectionHeaders[
                reader.PEHeaders.GetContainingSectionIndex(relativeVirtualAddress)];
            return relativeVirtualAddress - section.VirtualAddress + section.PointerToRawData;
        }

        private static int IndexOf(
            byte[] image,
            byte[] pattern,
            int start)
        {
            for (var i = start; i <= image.Length - pattern.Length; i++) {
                if (image.Skip(i).Take(pattern.Length).SequenceEqual(pattern)) {
                    return i;
                }
            }

            Assert.Fail("the bytes to change are not in the image");
            return -1;
        }

        private static byte[] Flipped(
            byte[] image,
            int offset)
        {
            var result = (byte[]) image.Clone();
            result[offset] ^= 0x01;
            return result;
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public void ImageWithNonStandardTablesHasUniqueIdentity(bool editAndContinue)
        {
            byte[] Make(Guid mvid)
            {
                return editAndContinue
                    ? SupportMetadataImages.Build(mvid: mvid, encodingLog: true)
                    : SupportMetadataImages.WithPointerTable(SupportMetadataImages.Build(mvid: mvid));
            }

            var one = Make(SupportMetadataImages.DEFAULT_MVID);
            var two = Make(new Guid("99999999-8888-7777-6666-555555555555"));
            var standard = SupportMetadataImages.Build();

            using (var reader = new PEReader(new MemoryStream(one))) {
                var table = editAndContinue ? TableIndex.EncLog : TableIndex.FieldPtr;
                Assert.That(reader.GetMetadataReader().GetTableRowCount(table), Is.GreaterThan(0));
            }

            Assert.That(Identity(two), Is.Not.EqualTo(Identity(one)));
            Assert.That(Identity(one), Is.Not.EqualTo(Identity(standard)));
            Assert.That(Identity(two), Is.Not.EqualTo(Identity(standard)));
        }
    }
}
