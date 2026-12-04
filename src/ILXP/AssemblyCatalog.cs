using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;

namespace ILXP
{
    /// <summary>
    /// One file recorded in a <see cref="AssemblyCatalog"/>. The fields are plain and
    /// public on purpose: the catalog, the command line and the dialog all read and write
    /// them directly, and the TSV writer maps them one-to-one.
    /// </summary>
    internal sealed class CatalogEntry
    {
        /// <summary>Absolute path of the file.</summary>
        public string Path;

        /// <summary>File size in bytes (0 when the file could not be stat'ed).</summary>
        public long Size;

        /// <summary>Last write time truncated to whole seconds, or <see cref="DateTime.MinValue"/>.</summary>
        public DateTime Modified;

        /// <summary>Assembly simple name, or the file name when the file is not managed.</summary>
        public string AssemblyName;

        /// <summary>Assembly version such as <c>1.2.3.4</c>, or an empty string.</summary>
        public string Version;

        /// <summary>Short target framework such as <c>.NET 4.0</c>, or an empty string.</summary>
        public string TargetFramework;

        /// <summary>CLR header version such as <c>v2.0.50727</c>, or an empty string.</summary>
        public string Runtime;

        /// <summary>Assembly culture, or an empty string for the neutral culture.</summary>
        public string Culture;

        /// <summary>Public key token as lowercase hex, or an empty string for unsigned files.</summary>
        public string PublicKeyToken;

        /// <summary>True when Cecil could read the file as a managed assembly.</summary>
        public bool IsManaged;

        /// <summary>True when the assembly carries a public key (a strong name signature).</summary>
        public bool IsSigned;

        /// <summary>Number of type definitions, nested types included.</summary>
        public int TypeCount;

        /// <summary>Number of method definitions, nested types included.</summary>
        public int MethodCount;

        /// <summary>Obfuscation score 0..100, or -1 when it has not been computed.</summary>
        public int ObfuscationScore;

        /// <summary>SHA-256 as lowercase hex, or an empty string until <see cref="AssemblyCatalog.ComputeSha256"/> runs.</summary>
        public string Sha256;

        public override string ToString()
        {
            return (AssemblyName ?? string.Empty) + " " + (Version ?? string.Empty);
        }
    }

    /// <summary>
    /// Persistent index of every .dll/.exe/.winmd file under one or more folders. The file
    /// format is a tab-separated text file with a header line, so it can be inspected with
    /// Notepad, grepped with findstr and diffed between scans - which is the point for a
    /// preservation tool.
    /// <para>
    /// There is no SQLite and no external dependency: the catalog is a
    /// <see cref="List{T}"/> that is written out line by line. Unreadable, native, locked
    /// or truncated files are still indexed with <see cref="CatalogEntry.IsManaged"/> set
    /// to false, so the index records that the file exists even when its metadata cannot
    /// be read.
    /// </para>
    /// </summary>
    internal sealed class AssemblyCatalog
    {
        /// <summary>Default guard for very large trees (a whole drive scan).</summary>
        public const int DefaultMaxFiles = 50000;

        /// <summary>Version marker of the on-disk format; bump when the column order changes.</summary>
        private const string FormatMarker = "#ILXP catalog 1";

        /// <summary>Column names, written as the second line of the file.</summary>
        private const string HeaderLine =
            "Path\tSize\tModified\tAssembly\tVersion\tTarget\tRuntime\tCulture\tPublicKeyToken\tManaged\tSigned\tTypes\tMethods\tObfuscation\tSha256";

        private const string ModifiedFormat = "yyyy-MM-dd HH:mm:ss";

        private readonly string filePath;

        private readonly List<CatalogEntry> entries = new List<CatalogEntry>();

        /// <summary>Creates an empty catalog that saves to <paramref name="filePath"/>.</summary>
        /// <param name="filePath">Absolute or relative path of the TSV file.</param>
        public AssemblyCatalog(string filePath)
        {
            this.filePath = filePath ?? string.Empty;
        }

        /// <summary>Path of the TSV file this catalog is saved to and loaded from.</summary>
        public string FilePath
        {
            get { return filePath; }
        }

        /// <summary>Entries in scan order; never null.</summary>
        public List<CatalogEntry> Entries
        {
            get { return entries; }
        }

        /// <summary>
        /// Set to true by the dialog's Cancel button (or by a caller that wants to stop
        /// early). <see cref="Scan"/> resets it to false when it starts and checks it once
        /// per file.
        /// </summary>
        internal bool CancelRequested { get; set; }

        /// <summary>
        /// Default storage location: <c>%APPDATA%\ILXP\catalog.tsv</c>, or
        /// <c>&lt;exe folder&gt;\catalog.tsv</c> in portable mode.
        /// </summary>
        internal static string DefaultFilePath
        {
            get
            {
                if (PortableMode.Enabled)
                {
                    return Path.Combine(PortableMode.BaseDirectory, "catalog.tsv");
                }

                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrEmpty(appData))
                {
                    appData = Path.GetTempPath();
                }
                return Path.Combine(appData, "ILXP", "catalog.tsv");
            }
        }

        /// <summary>
        /// Reads a catalog file. A missing, locked or corrupt file yields an empty catalog;
        /// individual bad lines are skipped so one damaged row cannot lose the rest.
        /// </summary>
        public static AssemblyCatalog Load(string filePath)
        {
            AssemblyCatalog catalog = new AssemblyCatalog(filePath);
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                return catalog;
            }

            try
            {
                foreach (string line in File.ReadAllLines(filePath, Encoding.UTF8))
                {
                    if (line.Length == 0 || line[0] == '#')
                    {
                        continue;
                    }

                    string[] fields = line.Split('\t');
                    if (fields.Length < 14)
                    {
                        continue;
                    }
                    if (string.Equals(fields[0], "Path", StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // header line
                    }

                    CatalogEntry entry = ParseLine(fields);
                    if (entry != null)
                    {
                        catalog.entries.Add(entry);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to read the assembly catalog '" + filePath + "'.", ex);
            }

            return catalog;
        }

        /// <summary>
        /// Writes the catalog atomically: a <c>.tmp</c> file is written first and then
        /// replaced or moved over the target, so an interrupted save cannot truncate the
        /// previous index.
        /// </summary>
        public void Save()
        {
            if (string.IsNullOrEmpty(FilePath))
            {
                return;
            }

            try
            {
                string directory = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                StringBuilder text = new StringBuilder();
                text.AppendLine(FormatMarker);
                text.AppendLine(HeaderLine);
                foreach (CatalogEntry entry in entries)
                {
                    if (entry == null)
                    {
                        continue;
                    }
                    text.AppendLine(FormatLine(entry));
                }

                string temporary = FilePath + ".tmp";
                File.WriteAllText(temporary, text.ToString(), new UTF8Encoding(false));
                ReplaceFile(temporary, FilePath);
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to save the assembly catalog '" + FilePath + "'.", ex);
            }
        }

        /// <summary>
        /// Indexes every candidate file below <paramref name="folder"/> and appends the
        /// results to <see cref="Entries"/>. Non-recursive scans only look at the folder
        /// itself. Reparse points and <c>bin</c>/<c>obj</c>/<c>.git</c> folders are skipped.
        /// </summary>
        /// <param name="folder">Folder to scan.</param>
        /// <param name="recursive">Walk sub-folders when true.</param>
        /// <param name="maxFiles">Stop after this many candidate files; values &lt;= 0 mean <see cref="DefaultMaxFiles"/>.</param>
        /// <param name="progress">Called every 100 files with (files seen, managed assemblies found); may be null.</param>
        /// <returns>Number of entries added by this scan.</returns>
        public int Scan(string folder, bool recursive, int maxFiles, Action<int, int> progress)
        {
            CancelRequested = false;

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return 0;
            }
            if (maxFiles <= 0)
            {
                maxFiles = DefaultMaxFiles;
            }

            List<string> files = new List<string>();
            CollectFiles(folder, recursive, files, maxFiles);

            int seen = 0;
            int managed = 0;
            int added = 0;

            // A re-scan of the same folder must refresh rows, not duplicate them. The map
            // is built once so the per-file lookup stays O(1).
            Dictionary<string, int> byPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                CatalogEntry existing = entries[i];
                if (existing != null && !string.IsNullOrEmpty(existing.Path))
                {
                    byPath[existing.Path] = i;
                }
            }

            foreach (string file in files)
            {
                if (CancelRequested)
                {
                    break;
                }

                seen++;
                CatalogEntry entry = ReadEntry(file);
                if (entry == null)
                {
                    continue;
                }

                int index;
                if (byPath.TryGetValue(entry.Path, out index))
                {
                    // Same path, possibly a rebuilt file: keep the newer facts in place so
                    // the list does not grow on every scan.
                    if (IdentityOf(entries[index]) == IdentityOf(entry))
                    {
                        continue;
                    }
                    entries[index] = entry;
                }
                else
                {
                    byPath[entry.Path] = entries.Count;
                    entries.Add(entry);
                    added++;
                }

                if (entry.IsManaged)
                {
                    managed++;
                }

                if (progress != null && (seen % 100) == 0)
                {
                    progress(seen, managed);
                }
            }

            if (progress != null)
            {
                progress(seen, managed);
            }

            return added;
        }

        /// <summary>
        /// Adds every entry of <paramref name="other"/> that is not already present, using
        /// path + size + modified time as the identity. Returns the number of added entries.
        /// </summary>
        public int Merge(AssemblyCatalog other)
        {
            if (other == null)
            {
                return 0;
            }

            HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CatalogEntry entry in entries)
            {
                if (entry != null)
                {
                    known.Add(IdentityOf(entry));
                }
            }

            int added = 0;
            foreach (CatalogEntry entry in other.entries)
            {
                if (entry == null)
                {
                    continue;
                }
                if (known.Add(IdentityOf(entry)))
                {
                    entries.Add(entry);
                    added++;
                }
            }

            return added;
        }

        /// <summary>
        /// Case-insensitive substring search over assembly name, full path and target
        /// framework. An empty query returns every entry (a copy, so callers can sort it).
        /// </summary>
        public List<CatalogEntry> Search(string text)
        {
            string query = text == null ? string.Empty : text.Trim();
            List<CatalogEntry> results = new List<CatalogEntry>();

            foreach (CatalogEntry entry in entries)
            {
                if (entry == null)
                {
                    continue;
                }
                if (query.Length == 0 || Matches(entry, query))
                {
                    results.Add(entry);
                }
            }

            return results;
        }

        /// <summary>
        /// Computes the obfuscation score for managed entries that do not have one yet.
        /// This runs the full <see cref="ObfuscatorFingerprint"/> (every method body), so it
        /// is deliberately a separate, optional pass.
        /// </summary>
        /// <param name="limit">Maximum number of entries to score; values &lt;= 0 mean all.</param>
        /// <param name="progress">Called every 10 examined entries with (examined, scored); may be null.</param>
        /// <returns>Number of entries that received a score.</returns>
        public int ComputeObfuscationScores(int limit, Action<int, int> progress)
        {
            int examined = 0;
            int scored = 0;

            foreach (CatalogEntry entry in entries)
            {
                if (CancelRequested)
                {
                    break;
                }
                if (entry == null || !entry.IsManaged || entry.ObfuscationScore >= 0)
                {
                    continue;
                }
                if (limit > 0 && scored >= limit)
                {
                    break;
                }

                examined++;
                int score = ComputeScore(entry);
                if (score >= 0)
                {
                    entry.ObfuscationScore = score;
                    scored++;
                }

                if (progress != null && (examined % 10) == 0)
                {
                    progress(examined, scored);
                }
            }

            if (progress != null)
            {
                progress(examined, scored);
            }

            return scored;
        }

        /// <summary>
        /// Computes and stores the SHA-256 of one entry. Returns the lowercase hex digest,
        /// or null when the file is gone or unreadable.
        /// </summary>
        public string ComputeSha256(CatalogEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Path) || !File.Exists(entry.Path))
            {
                return null;
            }

            try
            {
                using (FileStream stream = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (SHA256 algorithm = SHA256.Create())
                {
                    string digest = ToHex(algorithm.ComputeHash(stream));
                    entry.Sha256 = digest;
                    return digest;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to hash '" + entry.Path + "'.", ex);
                return null;
            }
        }

        /// <summary>
        /// Plain-text summary: entry counts, size, target framework breakdown and the
        /// totals the index can prove. Safe for an empty catalog.
        /// </summary>
        public string FormatReport()
        {
            int managed = 0;
            int native = 0;
            int signed = 0;
            int obfuscated = 0;
            long totalSize = 0;
            long types = 0;
            long methods = 0;

            Dictionary<string, int> frameworks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (CatalogEntry entry in entries)
            {
                if (entry == null)
                {
                    continue;
                }

                if (entry.IsManaged)
                {
                    managed++;
                }
                else
                {
                    native++;
                }
                if (entry.IsSigned)
                {
                    signed++;
                }
                if (entry.ObfuscationScore >= 50)
                {
                    obfuscated++;
                }

                totalSize += entry.Size;
                types += entry.TypeCount;
                methods += entry.MethodCount;

                string framework = string.IsNullOrEmpty(entry.TargetFramework)
                    ? "unknown"
                    : entry.TargetFramework;
                int count;
                frameworks.TryGetValue(framework, out count);
                frameworks[framework] = count + 1;
            }

            StringBuilder text = new StringBuilder();
            text.AppendLine("catalog    : " + (string.IsNullOrEmpty(FilePath) ? "(none)" : FilePath));
            text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "entries    : {0} ({1} managed, {2} native/unreadable)", entries.Count, managed, native));
            text.AppendLine("size       : " + VersionTimeline.FormatSize(totalSize) +
                            " (" + totalSize.ToString(CultureInfo.InvariantCulture) + " bytes)");
            text.AppendLine("signed     : " + signed.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("types      : " + types.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("methods    : " + methods.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("obfuscated : " + obfuscated.ToString(CultureInfo.InvariantCulture) + " (score >= 50)");
            text.AppendLine("frameworks : " + FormatFrameworks(frameworks));

            return text.ToString();
        }

        // ------------------------------------------------------------------
        // Format helpers
        // ------------------------------------------------------------------

        private static CatalogEntry ParseLine(string[] fields)
        {
            try
            {
                CatalogEntry entry = new CatalogEntry();
                entry.Path = Unescape(fields[0]);
                entry.Size = ParseLong(fields[1]);
                entry.Modified = ParseModified(fields[2]);
                entry.AssemblyName = Unescape(fields[3]);
                entry.Version = Unescape(fields[4]);
                entry.TargetFramework = Unescape(fields[5]);
                entry.Runtime = Unescape(fields[6]);
                entry.Culture = Unescape(fields[7]);
                entry.PublicKeyToken = Unescape(fields[8]);
                entry.IsManaged = ParseBool(fields[9]);
                entry.IsSigned = ParseBool(fields[10]);
                entry.TypeCount = (int)ParseLong(fields[11]);
                entry.MethodCount = (int)ParseLong(fields[12]);
                entry.ObfuscationScore = (int)ParseLong(fields[13]);
                entry.Sha256 = fields.Length > 14 ? Unescape(fields[14]) : string.Empty;
                return entry;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string FormatLine(CatalogEntry entry)
        {
            string[] fields = new string[15];
            fields[0] = Escape(entry.Path);
            fields[1] = entry.Size.ToString(CultureInfo.InvariantCulture);
            fields[2] = entry.Modified == DateTime.MinValue
                ? string.Empty
                : entry.Modified.ToString(ModifiedFormat, CultureInfo.InvariantCulture);
            fields[3] = Escape(entry.AssemblyName);
            fields[4] = Escape(entry.Version);
            fields[5] = Escape(entry.TargetFramework);
            fields[6] = Escape(entry.Runtime);
            fields[7] = Escape(entry.Culture);
            fields[8] = Escape(entry.PublicKeyToken);
            fields[9] = entry.IsManaged ? "1" : "0";
            fields[10] = entry.IsSigned ? "1" : "0";
            fields[11] = entry.TypeCount.ToString(CultureInfo.InvariantCulture);
            fields[12] = entry.MethodCount.ToString(CultureInfo.InvariantCulture);
            fields[13] = entry.ObfuscationScore.ToString(CultureInfo.InvariantCulture);
            fields[14] = Escape(entry.Sha256);

            return string.Join("\t", fields);
        }

        /// <summary>
        /// Windows file names cannot contain tabs or newlines, but a hand-edited catalog
        /// can; replacing them keeps the row count and the column count stable.
        /// </summary>
        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }
            return value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string Unescape(string value)
        {
            return value ?? string.Empty;
        }

        private static long ParseLong(string value)
        {
            long result;
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private static bool ParseBool(string value)
        {
            return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static DateTime ParseModified(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return DateTime.MinValue;
            }

            DateTime result;
            return DateTime.TryParseExact(value, ModifiedFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out result)
                ? result
                : DateTime.MinValue;
        }

        private static string FormatFrameworks(Dictionary<string, int> frameworks)
        {
            if (frameworks.Count == 0)
            {
                return "(none)";
            }

            List<KeyValuePair<string, int>> pairs = new List<KeyValuePair<string, int>>(frameworks);
            pairs.Sort(delegate(KeyValuePair<string, int> left, KeyValuePair<string, int> right)
            {
                int result = right.Value.CompareTo(left.Value);
                return result != 0
                    ? result
                    : StringComparer.OrdinalIgnoreCase.Compare(left.Key, right.Key);
            });

            StringBuilder text = new StringBuilder();
            for (int i = 0; i < pairs.Count && i < 8; i++)
            {
                if (i > 0)
                {
                    text.Append("; ");
                }
                text.Append(pairs[i].Key).Append(' ').Append(pairs[i].Value.ToString(CultureInfo.InvariantCulture));
            }
            if (pairs.Count > 8)
            {
                text.Append("; ... ").Append((pairs.Count - 8).ToString(CultureInfo.InvariantCulture)).Append(" more");
            }
            return text.ToString();
        }

        private static string IdentityOf(CatalogEntry entry)
        {
            return (entry.Path ?? string.Empty) + "|" +
                   entry.Size.ToString(CultureInfo.InvariantCulture) + "|" +
                   (entry.Modified == DateTime.MinValue
                       ? string.Empty
                       : entry.Modified.ToString(ModifiedFormat, CultureInfo.InvariantCulture));
        }

        private static bool Matches(CatalogEntry entry, string query)
        {
            return Contains(entry.AssemblyName, query) ||
                   Contains(entry.Path, query) ||
                   Contains(entry.TargetFramework, query);
        }

        private static bool Contains(string value, string query)
        {
            return !string.IsNullOrEmpty(value) &&
                   value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ToHex(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return string.Empty;
            }

            StringBuilder text = new StringBuilder(data.Length * 2);
            foreach (byte value in data)
            {
                text.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }

        private static void ReplaceFile(string temporary, string target)
        {
            try
            {
                if (File.Exists(target))
                {
                    File.Replace(temporary, target, null);
                }
                else
                {
                    File.Move(temporary, target);
                }
            }
            catch (Exception)
            {
                // FAT, a locked target or a sharing violation: copy over the target and
                // drop the temporary file. The index is worth more than atomicity here.
                try
                {
                    File.Copy(temporary, target, true);
                }
                catch (Exception ex)
                {
                    Log.Warn("Unable to replace the assembly catalog '" + target + "'.", ex);
                }
                try
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        // ------------------------------------------------------------------
        // Scanning
        // ------------------------------------------------------------------

        /// <summary>
        /// Walks the tree iteratively. Junction points are not followed so a self-referencing
        /// folder cannot turn the scan into an infinite loop, and build output folders are
        /// skipped because they duplicate what is already next to them.
        /// </summary>
        private static void CollectFiles(string folder, bool recursive, List<string> files, int maxFiles)
        {
            if (!recursive)
            {
                AddCandidates(folder, files, maxFiles);
                files.Sort(StringComparer.OrdinalIgnoreCase);
                return;
            }

            Stack<string> pending = new Stack<string>();
            pending.Push(folder);

            while (pending.Count > 0 && files.Count < maxFiles)
            {
                string current = pending.Pop();
                AddCandidates(current, files, maxFiles);
                if (files.Count >= maxFiles)
                {
                    break;
                }

                string[] directories;
                try
                {
                    directories = Directory.GetDirectories(current);
                }
                catch (Exception)
                {
                    continue; // unreadable directory
                }

                foreach (string directory in directories)
                {
                    if (ShouldSkipDirectory(directory))
                    {
                        continue;
                    }

                    try
                    {
                        System.IO.FileAttributes attributes = File.GetAttributes(directory);
                        if ((attributes & System.IO.FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    pending.Push(directory);
                }
            }

            // Deterministic order regardless of the file system enumeration order.
            files.Sort(StringComparer.OrdinalIgnoreCase);
        }

        private static void AddCandidates(string folder, List<string> files, int maxFiles)
        {
            string[] candidates;
            try
            {
                candidates = Directory.GetFiles(folder);
            }
            catch (Exception)
            {
                return;
            }

            foreach (string file in candidates)
            {
                if (files.Count >= maxFiles)
                {
                    return;
                }
                if (IsCandidate(file))
                {
                    files.Add(file);
                }
            }
        }

        private static bool IsCandidate(string path)
        {
            string extension = Path.GetExtension(path);
            return string.Equals(extension, ".dll", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".winmd", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ShouldSkipDirectory(string directory)
        {
            string name;
            try
            {
                name = Path.GetFileName(directory);
            }
            catch (Exception)
            {
                return false;
            }

            return string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Reads one file. A managed assembly yields its metadata; anything else (native,
        /// zero-byte, truncated, locked) still yields an entry, just with
        /// <see cref="CatalogEntry.IsManaged"/> false. This never throws.
        /// </summary>
        private static CatalogEntry ReadEntry(string path)
        {
            CatalogEntry entry = new CatalogEntry();
            entry.Path = SafeFullPath(path);
            entry.AssemblyName = Path.GetFileNameWithoutExtension(path);
            entry.Version = string.Empty;
            entry.TargetFramework = string.Empty;
            entry.Runtime = string.Empty;
            entry.Culture = string.Empty;
            entry.PublicKeyToken = string.Empty;
            entry.Sha256 = string.Empty;
            entry.ObfuscationScore = -1;
            entry.Modified = DateTime.MinValue;

            try
            {
                FileInfo info = new FileInfo(path);
                entry.Size = info.Length;
                entry.Modified = TruncateToSeconds(info.LastWriteTime);
            }
            catch (Exception)
            {
                // Size and timestamp stay at their defaults; the file is still indexed.
            }

            try
            {
                ReaderParameters parameters = new ReaderParameters
                {
                    ReadingMode = ReadingMode.Deferred,
                    ReadSymbols = false
                };

                // The bundled Cecil is a 0.9-era fork without IDisposable: ReadAssembly
                // closes the file stream before returning, so there is nothing to release.
                AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(path, parameters);
                entry.IsManaged = true;

                if (assembly.Name != null)
                {
                    if (!string.IsNullOrEmpty(assembly.Name.Name))
                    {
                        entry.AssemblyName = assembly.Name.Name;
                    }
                    if (assembly.Name.Version != null)
                    {
                        entry.Version = assembly.Name.Version.ToString();
                    }
                    entry.Culture = assembly.Name.Culture ?? string.Empty;
                    entry.IsSigned = assembly.Name.HasPublicKey;
                    entry.PublicKeyToken = ToHex(assembly.Name.PublicKeyToken);
                }

                if (assembly.MainModule != null)
                {
                    entry.Runtime = assembly.MainModule.RuntimeVersion ?? string.Empty;
                    int typeCount;
                    int methodCount;
                    CountTypes(assembly.MainModule, out typeCount, out methodCount);
                    entry.TypeCount = typeCount;
                    entry.MethodCount = methodCount;
                    entry.TargetFramework = ReadTargetFramework(assembly) ?? string.Empty;
                }
            }
            catch (Exception ex)
            {
                entry.IsManaged = false;
                Log.Verbose("Catalog: '" + path + "' is not a readable managed assembly: " + ex.Message);
            }

            return entry;
        }

        private static string SafeFullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path;
            }
        }

        private static DateTime TruncateToSeconds(DateTime value)
        {
            // The TSV stores whole seconds, so the in-memory value must use the same
            // resolution or Merge would see a freshly scanned file as a different entry
            // than the same file after a Save/Load round trip.
            return new DateTime(value.Year, value.Month, value.Day,
                value.Hour, value.Minute, value.Second, value.Kind);
        }

        private static void CountTypes(ModuleDefinition module, out int typeCount, out int methodCount)
        {
            int types = 0;
            int methods = 0;
            foreach (TypeDefinition type in module.Types)
            {
                CountType(type, ref types, ref methods);
            }
            typeCount = types;
            methodCount = methods;
        }

        private static void CountType(TypeDefinition type, ref int typeCount, ref int methodCount)
        {
            if (type.Name != "<Module>")
            {
                typeCount++;
            }
            methodCount += type.Methods.Count;
            foreach (TypeDefinition nested in type.NestedTypes)
            {
                CountType(nested, ref typeCount, ref methodCount);
            }
        }

        /// <summary>Reads TargetFrameworkAttribute and shortens the framework name.</summary>
        private static string ReadTargetFramework(AssemblyDefinition assembly)
        {
            try
            {
                foreach (CustomAttribute attribute in assembly.CustomAttributes)
                {
                    if (attribute.AttributeType == null ||
                        attribute.AttributeType.FullName != "System.Runtime.Versioning.TargetFrameworkAttribute" ||
                        attribute.ConstructorArguments.Count == 0)
                    {
                        continue;
                    }

                    string raw = Convert.ToString(attribute.ConstructorArguments[0].Value, CultureInfo.InvariantCulture);
                    return VersionTimeline.ShortenFramework(raw);
                }
            }
            catch (Exception ex)
            {
                Log.Verbose("Catalog: unable to read TargetFrameworkAttribute: " + ex.Message);
            }
            return null;
        }

        private static int ComputeScore(CatalogEntry entry)
        {
            if (string.IsNullOrEmpty(entry.Path))
            {
                return -1;
            }

            try
            {
                ReaderParameters parameters = new ReaderParameters
                {
                    ReadingMode = ReadingMode.Deferred,
                    ReadSymbols = false
                };
                AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(entry.Path, parameters);
                FingerprintReport report = ObfuscatorFingerprint.Analyse(assembly, entry.Path);
                if (report != null && report.Indicators != null)
                {
                    return report.Indicators.ObfuscationScore;
                }
            }
            catch (Exception ex)
            {
                Log.Verbose("Catalog: unable to fingerprint '" + entry.Path + "': " + ex.Message);
            }
            return -1;
        }
    }
}
