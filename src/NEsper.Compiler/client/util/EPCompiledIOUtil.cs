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
using System.Text;

using com.espertech.esper.common.client;
using com.espertech.esper.compat.io;

namespace com.espertech.esper.compiler.client.util
{
	/// <summary>
	/// IO-related utilized for <seealso cref="EPCompiled" />: writes a compiled module or fire-and-forget query to a
	/// file and reads it back.  The file holds the manifest and every compiled assembly (name, exported type names and
	/// image), and, from file format version 2, the manifest's dependency record.  Nothing is loaded when reading: the runtime loads the assemblies when it deploys the module or executes
	/// the query.
	/// </summary>
	public class EPCompiledIOUtil
	{
		/// <summary>
		/// Name of the attribute providing the compiler version.
		/// </summary>
		public const string MANIFEST_COMPILER_VERSION = "Esper-CompilerVersion";

		/// <summary>
		/// Name of the attribute providing the module provider class name.
		/// </summary>
		public const string MANIFEST_MODULEPROVIDERCLASSNAME = "Esper-ModuleProvider";

		/// <summary>
		/// Name of the attribute providing the fire-and-forget query provider class name.
		/// </summary>
		public const string MANIFEST_QUERYPROVIDERCLASSNAME = "Esper-QueryProvider";

		/// <summary>
		/// Name of the attribute providing the flag whether the compiler targets high-availability.
		/// </summary>
		public const string MANIFEST_TARGETHA = "Esper-TargetHA";

		/// <summary>
		/// Identifies a file written by <see cref="Write(EPCompiled, FileInfo)"/>.
		/// </summary>
		private const string FILE_MAGIC = "NEsper-EPCompiled";

		/// <summary>
		/// Version of the file layout written.  Version 2 adds the manifest's dependency record; a version-1 file
		/// (no record) is still read.  A file of any other version is refused.
		/// </summary>
		private const int FILE_FORMAT_VERSION = 2;

		/// <summary>
		/// The first file layout, without a dependency record.
		/// </summary>
		private const int FILE_FORMAT_VERSION_NO_RECORD = 1;

		/// <summary>
		/// Reads a compiled module or fire-and-forget query from a file written by
		/// <see cref="Write(EPCompiled, FileInfo)"/>.
		/// </summary>
		/// <param name="file">the file</param>
		/// <returns>compiled</returns>
		/// <throws>IOException when the read failed or the file is not a compiled module or query</throws>
		public static EPCompiled Read(FileInfo file)
		{
			using var stream = file.OpenRead();
			return Read(stream);
		}

		/// <summary>
		/// Reads a compiled module or fire-and-forget query from a stream holding what
		/// <see cref="Write(EPCompiled, Stream)"/> wrote.  The stream is left open.
		/// </summary>
		/// <param name="stream">the stream</param>
		/// <returns>compiled</returns>
		/// <throws>IOException when the read failed or the stream does not hold a compiled module or query</throws>
		public static EPCompiled Read(Stream stream)
		{
			try {
				using var reader = new BinaryReader(stream, Encoding.UTF8, true);
				var magic = reader.ReadString();
				if (magic != FILE_MAGIC) {
					throw new IOException("Not a compiled module or query: the file does not start with '" + FILE_MAGIC + "'");
				}

				var version = reader.ReadInt32();
				if (version != FILE_FORMAT_VERSION && version != FILE_FORMAT_VERSION_NO_RECORD) {
					throw new IOException(
						"Unsupported compiled module or query file format version " + version +
						", expected version " + FILE_FORMAT_VERSION_NO_RECORD + " or " + FILE_FORMAT_VERSION);
				}

				EPCompiledManifest manifest;
				using (var input = new BinaryDataInput(stream)) {
					manifest = EPCompiledManifest.Read(input);
					if (version == FILE_FORMAT_VERSION && input.ReadBoolean()) {
						manifest = new EPCompiledManifest(
							manifest.CompilerVersion,
							manifest.ModuleProviderClassName,
							manifest.QueryProviderClassName,
							manifest.IsTargetHA,
							EPCompiledDependencies.Read(input));
					}
				}

				var assemblyCount = ReadCount(reader);
				var assemblies = new List<CompiledAssembly>(assemblyCount);
				for (var i = 0; i < assemblyCount; i++) {
					var name = reader.ReadString();
					var typeNameCount = ReadCount(reader);
					var typeNames = new List<string>(typeNameCount);
					for (var j = 0; j < typeNameCount; j++) {
						typeNames.Add(reader.ReadString());
					}

					var imageLength = ReadCount(reader);
					var image = reader.ReadBytes(imageLength);
					if (image.Length != imageLength) {
						throw new EndOfStreamException("Unexpected end of file reading the image of assembly '" + name + "'");
					}

					assemblies.Add(new CompiledAssembly(name, image, typeNames));
				}

				return new EPCompiled(assemblies, manifest);
			}
			catch (FormatException ex) {
				throw new IOException("Corrupt compiled module or query: " + ex.Message, ex);
			}
			catch (EndOfStreamException ex) {
				throw new IOException("Truncated compiled module or query: " + ex.Message, ex);
			}
		}

		/// <summary>
		/// Write the compiled to a file. Overwrites the existing file.
		/// </summary>
		/// <param name="compiled">compiled</param>
		/// <param name="file">the target file</param>
		/// <throws>IOException when the write failed</throws>
		public static void Write(
			EPCompiled compiled,
			FileInfo file)
		{
			using var stream = file.Open(FileMode.Create, FileAccess.Write);
			Write(compiled, stream);
		}

		/// <summary>
		/// Write the compiled to a stream.  The stream is left open.
		/// </summary>
		/// <param name="compiled">compiled</param>
		/// <param name="stream">the target stream</param>
		/// <throws>IOException when the write failed</throws>
		public static void Write(
			EPCompiled compiled,
			Stream stream)
		{
			if (compiled == null) {
				throw new ArgumentNullException(nameof(compiled));
			}

			using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
			writer.Write(FILE_MAGIC);
			writer.Write(FILE_FORMAT_VERSION);
			writer.Flush();

			using (var output = new BinaryDataOutput(stream)) {
				compiled.Manifest.Write(output);
				var dependencies = compiled.Manifest.Dependencies;
				output.WriteBoolean(dependencies != null);
				dependencies?.Write(output);
			}

			writer.Write(compiled.CompiledAssemblies.Count);
			foreach (var assembly in compiled.CompiledAssemblies) {
				writer.Write(assembly.Name);
				writer.Write(assembly.TypeNames.Count);
				foreach (var typeName in assembly.TypeNames) {
					writer.Write(typeName);
				}

				writer.Write(assembly.Image.Length);
				writer.Write(assembly.Image);
			}

			writer.Flush();
		}

		private static int ReadCount(BinaryReader reader)
		{
			var count = reader.ReadInt32();
			if (count < 0) {
				throw new IOException("Corrupt compiled module or query: negative count " + count);
			}

			return count;
		}
	}
} // end of namespace
