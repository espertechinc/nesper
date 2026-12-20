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
using System.Linq;
using System.Security.Cryptography;

using com.espertech.esper.common.client;
using com.espertech.esper.compat.logging;
using com.espertech.esper.compiler.client.util;

namespace com.espertech.esper.compiler.@internal.cache
{
    /// <summary>
    /// The files of the compile cache: <c>&lt;directory&gt;/&lt;key&gt;/&lt;record hash&gt;.epc</c>.  An entry is the
    /// bytes <see cref="EPCompiledIOUtil.Write(EPCompiled, Stream)" /> writes, followed by a SHA-256 of those bytes,
    /// so damage that a structural read would not notice is still caught; the entry stays a readable compiled
    /// module file.  Entries are written to a temporary file and moved into place without overwriting, so a reader
    /// never sees a partly written entry.
    /// </summary>
    internal sealed class CompileCacheStore
    {
        public const int MAX_ENTRIES_PER_KEY = 8;

        private const string ENTRY_EXTENSION = ".epc";
        private const string TEMPORARY_PREFIX = ".tmp-";
        private const int FOOTER_LENGTH = 32;

        private static readonly ILog Log = LogManager.GetLogger(typeof(CompileCacheStore));

        private readonly string _directory;

        public CompileCacheStore(string directory)
        {
            _directory = directory;
        }

        /// <summary>
        /// Returns the entries stored under a key, newest first.  A key with no entries gives an empty list.
        /// </summary>
        public IList<string> Entries(string key)
        {
            try {
                var keyDirectory = Path.Combine(_directory, key);
                if (!Directory.Exists(keyDirectory)) {
                    return Array.Empty<string>();
                }

                var entries = new List<string>();
                foreach (var file in Directory.GetFiles(keyDirectory, "*" + ENTRY_EXTENSION)) {
                    if (!Path.GetFileName(file).StartsWith(TEMPORARY_PREFIX, StringComparison.Ordinal)) {
                        entries.Add(file);
                    }
                }

                if (entries.Count > 1) {
                    var used = new Dictionary<string, DateTime>(StringComparer.Ordinal);
                    foreach (var entry in entries) {
                        used[entry] = File.GetLastWriteTimeUtc(entry);
                    }

                    // newest first
                    entries.Sort((left, right) => used[right].CompareTo(used[left]));
                }

                return entries;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                Log.Warn("Compile cache: could not list the entries under '" + _directory + "': " + ex.Message);
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// Reads an entry.  Returns null when the entry is gone, cannot be opened, or is damaged; a damaged entry is
        /// logged as a warning that names its file, and deleted.
        /// </summary>
        public EPCompiled Read(string entry)
        {
            byte[] bytes;
            try {
                using var stream = new FileStream(
                    entry,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                bytes = new byte[stream.Length];
                var read = 0;
                while (read < bytes.Length) {
                    var count = stream.Read(bytes, read, bytes.Length - read);
                    if (count == 0) {
                        break;
                    }

                    read += count;
                }

                if (read != bytes.Length) {
                    bytes = bytes.Take(read).ToArray();
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException ||
                                       ex is UnauthorizedAccessException) {
                // removed after it was listed, or pending removal: a miss
                return null;
            }
            catch (IOException ex) {
                Log.Debug("Compile cache: could not read entry '" + entry + "': " + ex.Message);
                return null;
            }

            EPCompiled compiled = null;
            if (HasValidFooter(bytes)) {
                try {
                    using var content = new MemoryStream(bytes, 0, bytes.Length - FOOTER_LENGTH, false);
                    compiled = EPCompiledIOUtil.Read(content);
                }
                catch (Exception) {
                    compiled = null;
                }
            }

            if (compiled?.Manifest?.Dependencies == null) {
                Log.Warn("Compile cache: entry '" + entry + "' is damaged; it is ignored and compiled afresh");
                TryDelete(entry);
                return null;
            }

            return compiled;
        }

        /// <summary>
        /// Marks an entry as just used, so it is the last to be removed when the key has too many entries.
        /// </summary>
        public void Touch(string entry)
        {
            try {
                File.SetLastWriteTimeUtc(entry, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                Log.Debug("Compile cache: could not mark entry '" + entry + "' as used: " + ex.Message);
            }
        }

        /// <summary>
        /// Stores a compile under its key and its dependency record's hash.  A failure is logged and skipped.
        /// </summary>
        public void Store(
            string key,
            EPCompiled compiled)
        {
            var keyDirectory = Path.Combine(_directory, key);
            var temporary = Path.Combine(keyDirectory, TEMPORARY_PREFIX + Guid.NewGuid().ToString("N"));
            try {
                var entry = Path.Combine(keyDirectory, compiled.Manifest.Dependencies.RecordHash + ENTRY_EXTENSION);
                if (File.Exists(entry)) {
                    return;
                }

                byte[] bytes;
                using (var content = new MemoryStream()) {
                    EPCompiledIOUtil.Write(compiled, content);
                    using var sha = SHA256.Create();
                    var footer = sha.ComputeHash(content.GetBuffer(), 0, (int) content.Length);
                    content.Write(footer, 0, footer.Length);
                    bytes = content.ToArray();
                }

                Directory.CreateDirectory(keyDirectory);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                try {
                    File.Move(temporary, entry, false);
                }
                catch (IOException) when (File.Exists(entry)) {
                    // another compile stored the same record first
                    TryDelete(temporary);
                    return;
                }

                Trim(keyDirectory);
            }
            catch (Exception ex) {
                // a failure to store never fails a compile that succeeded
                Log.Warn("Compile cache: could not store a compile under '" + keyDirectory + "': " + ex.Message);
                TryDelete(temporary);
            }
        }

        /// <summary>
        /// Keeps at most <see cref="MAX_ENTRIES_PER_KEY" /> entries under a key, removing the least recently used.
        /// </summary>
        private static void Trim(string keyDirectory)
        {
            var entries = new DirectoryInfo(keyDirectory)
                .GetFiles("*" + ENTRY_EXTENSION)
                .OrderByDescending(_ => _.LastWriteTimeUtc)
                .ToList();
            foreach (var stale in entries.Skip(MAX_ENTRIES_PER_KEY)) {
                TryDelete(stale.FullName);
            }
        }

        private static bool HasValidFooter(byte[] bytes)
        {
            if (bytes.Length <= FOOTER_LENGTH) {
                return false;
            }

            Span<byte> expected = stackalloc byte[FOOTER_LENGTH];
            SHA256.HashData(bytes.AsSpan(0, bytes.Length - FOOTER_LENGTH), expected);
            return expected.SequenceEqual(bytes.AsSpan(bytes.Length - FOOTER_LENGTH));
        }

        private static void TryDelete(string file)
        {
            try {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                Log.Debug("Compile cache: could not delete '" + file + "': " + ex.Message);
            }
        }
    }
} // end of namespace
