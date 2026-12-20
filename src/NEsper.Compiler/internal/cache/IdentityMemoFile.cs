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
using System.Linq;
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
        private readonly Dictionary<string, string> _lines;

        private IdentityMemoFile(string directory)
        {
            _file = Path.Combine(directory, FILE_NAME);
            _lines = Load(_file);
        }

        /// <summary>
        /// Returns the memo of a cache directory, read once per process.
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

                return string.Join(
                    SEPARATOR,
                    info.FullName,
                    info.Length.ToString(CultureInfo.InvariantCulture),
                    info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                    assembly.ManifestModule.ModuleVersionId.ToString("N"));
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
                    var fields = line.Split(SEPARATOR);
                    if (fields.Length != 5 || !IsIdentity(fields[4])) {
                        continue;
                    }

                    lines[string.Join(SEPARATOR, fields.Take(4))] = fields[4];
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
            var hex = value.StartsWith("raw:", StringComparison.Ordinal) ? value.Substring(4) : value;
            return hex.Length == 64 && hex.All(Uri.IsHexDigit);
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
