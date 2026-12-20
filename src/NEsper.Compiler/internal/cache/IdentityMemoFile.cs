///////////////////////////////////////////////////////////////////////////////////////
// Copyright (C) 2006-2024 Esper Team. All rights reserved.                           /
// http://esper.codehaus.org                                                          /
// ---------------------------------------------------------------------------------- /
// The software in this package is published under the terms of the GPL license       /
// a copy of which has been included with this distribution in the license.txt file.  /
///////////////////////////////////////////////////////////////////////////////////////

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

using com.espertech.esper.common.@internal.util.identity;
using com.espertech.esper.compat.logging;

namespace com.espertech.esper.compiler.@internal.cache
{
    /// <summary>
    /// Remembers, in a file of the cache directory, the content identity of each assembly file it has seen, keyed by
    /// the file's path, length, last-write time and MVID.  Identifying a large assembly such as NEsper.Common costs
    /// tens of milliseconds, which a fresh process that is served from the cache cannot afford every time.  A changed
    /// file changes its length, last-write time or MVID, so a stale line is never used; a damaged or missing memo
    /// only costs a recompute.
    /// </summary>
    internal sealed class IdentityMemoFile
    {
        private const string FILE_NAME = "identities";
        private const char SEPARATOR = '\t';

        private static readonly ILog Log = LogManager.GetLogger(typeof(IdentityMemoFile));

        private static readonly ConcurrentDictionary<string, IdentityMemoFile> MEMOS =
            new ConcurrentDictionary<string, IdentityMemoFile>(StringComparer.Ordinal);

        private readonly string _file;
        private readonly object _lock = new object();
        private Dictionary<string, string> _lines;

        private IdentityMemoFile(string directory)
        {
            _file = Path.Combine(directory, FILE_NAME);
        }

        /// <summary>
        /// Returns the memo of a cache directory.  Its file is read once per process, when it is first asked for an
        /// identity.
        /// </summary>
        public static IdentityMemoFile For(string directory)
        {
            return MEMOS.GetOrAdd(Path.GetFullPath(directory), _ => new IdentityMemoFile(_));
        }

        /// <summary>
        /// Returns the content identity of a loaded assembly, or null when it has none (no file, or a file replaced
        /// after the load).
        /// </summary>
        public string Identity(Assembly assembly)
        {
            var key = KeyOf(assembly);
            if (key == null) {
                return AssemblyIdentities.Of(assembly);
            }

            lock (_lock) {
                _lines ??= Load(_file);
                if (_lines.TryGetValue(key, out var known)) {
                    return known;
                }
            }

            var identity = AssemblyIdentities.Of(assembly);
            if (identity == null) {
                return null;
            }

            lock (_lock) {
                if (_lines.ContainsKey(key)) {
                    return identity;
                }

                _lines[key] = identity;
                Save();
            }

            return identity;
        }

        private static string KeyOf(Assembly assembly)
        {
            try {
                if (assembly.IsDynamic) {
                    return null;
                }

                var location = assembly.Location;
                if (string.IsNullOrEmpty(location)) {
                    return null;
                }

                var info = new FileInfo(location);
                if (!info.Exists) {
                    return null;
                }

                return info.FullName + SEPARATOR +
                       info.Length.ToString(CultureInfo.InvariantCulture) + SEPARATOR +
                       info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + SEPARATOR +
                       Hex(assembly.ManifestModule.ModuleVersionId);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                       ex is NotSupportedException || ex is ArgumentException) {
                return null;
            }
        }

        private static Dictionary<string, string> Load(string file)
        {
            var lines = new Dictionary<string, string>(StringComparer.Ordinal);
            try {
                using var stream = new FileStream(
                    file,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string line;
                while ((line = reader.ReadLine()) != null) {
                    // path, length, last-write ticks and MVID, then the identity
                    var last = line.LastIndexOf(SEPARATOR);
                    if (last < 0 || CountSeparators(line) != 4) {
                        continue;
                    }

                    var identity = line.Substring(last + 1);
                    if (IsIdentity(identity)) {
                        lines[line.Substring(0, last)] = identity;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                // no memo yet, or one that cannot be read: identities are computed again
            }

            return lines;
        }

        /// <summary>
        /// A line cut short by damage must not yield a shortened identity, so only complete identities are taken.
        /// </summary>
        private static bool IsIdentity(string value)
        {
            var start = value.StartsWith("raw:", StringComparison.Ordinal) ? 4 : 0;
            if (value.Length - start != 64) {
                return false;
            }

            for (var i = start; i < value.Length; i++) {
                if (!Uri.IsHexDigit(value[i])) {
                    return false;
                }
            }

            return true;
        }

        private static int CountSeparators(string line)
        {
            var count = 0;
            foreach (var character in line) {
                if (character == SEPARATOR) {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// The MVID as 32 lower-case hex digits, as <c>Guid.ToString("N")</c> writes it.  Formatting a Guid is
        /// costly the first time in a process, and this runs on every compile served from the cache.
        /// </summary>
        internal static string Hex(Guid guid)
        {
            Span<byte> bytes = stackalloc byte[16];
            guid.TryWriteBytes(bytes);
            // Guid.ToString writes its first three fields most significant byte first
            Span<byte> ordered = stackalloc byte[16];
            ordered[0] = bytes[3];
            ordered[1] = bytes[2];
            ordered[2] = bytes[1];
            ordered[3] = bytes[0];
            ordered[4] = bytes[5];
            ordered[5] = bytes[4];
            ordered[6] = bytes[7];
            ordered[7] = bytes[6];
            bytes.Slice(8).CopyTo(ordered.Slice(8));
            return Convert.ToHexString(ordered).ToLowerInvariant();
        }

        private void Save()
        {
            var directory = Path.GetDirectoryName(_file);
            var temporary = Path.Combine(directory, ".tmp-" + Guid.NewGuid().ToString("N"));
            try {
                Directory.CreateDirectory(directory);
                var text = new StringBuilder();
                foreach (var entry in _lines) {
                    text.Append(entry.Key).Append(SEPARATOR).Append(entry.Value).Append('\n');
                }

                File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(false));
                File.Move(temporary, _file, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                Log.Debug("Compile cache: could not write the identity memo in '" + directory + "': " + ex.Message);
                TryDelete(temporary);
            }
        }

        private static void TryDelete(string file)
        {
            try {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                // best effort
            }
        }
    }
} // end of namespace
