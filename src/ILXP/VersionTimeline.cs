using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Mono.Cecil;

namespace ILXP
{
    /// <summary>
    /// One assembly file found while scanning a folder for a version timeline.
    /// The fields are intentionally public and plain: the form and the command line
    /// both read them directly and there is nothing to keep consistent.
    /// </summary>
    internal sealed class TimelineEntry
    {
        /// <summary>Absolute or scan-relative path of the file.</summary>
        public string Path;

        /// <summary>Assembly simple name (not the file name).</summary>
        public string Name;

        /// <summary>Assembly version, or <c>null</c> when the metadata has none.</summary>
        public Version Version;

        /// <summary>
        /// Short target framework parsed from <c>TargetFrameworkAttribute</c>,
        /// e.g. <c>.NET 4.0</c> or <c>.NET 6.0</c>; <c>null</c> when the attribute is absent.
        /// </summary>
        public string TargetFramework;

        /// <summary>Last write time of the file (local time).</summary>
        public DateTime Modified;

        /// <summary>File size in bytes.</summary>
        public long Size;

        /// <summary>True when the file has a CLR header and was readable by Cecil.</summary>
        public bool IsManaged;

        /// <summary>
        /// Obfuscation score 0..100, or -1 when it has not been computed. <see cref="VersionTimeline.Scan"/>
        /// leaves this at -1 because the full fingerprint walks every method body; call
        /// <see cref="VersionTimeline.ComputeObfuscationScore"/> to fill it on demand.
        /// </summary>
        public int ObfuscationScore;

        /// <summary>One-line description used by the report and the list: version, target, date.</summary>
        public string Label;

        public override string ToString()
        {
            return string.IsNullOrEmpty(Label) ? (Path ?? string.Empty) : Label;
        }
    }

    /// <summary>
    /// Finds same-named assemblies of different versions in a folder tree. The scan is a
    /// single metadata pass: one Cecil read per file, no reference resolution, no loading of
    /// dependencies. Unreadable, locked or native files are skipped silently.
    /// <para>
    /// The bundled Cecil is a 0.9-era fork without <see cref="IDisposable"/>: its
    /// <c>ModuleDefinition.ReadModule</c> closes the file stream in a <c>using</c> block before
    /// returning, so every read here releases the file handle immediately. There is nothing to
    /// dispose, which is why the reads below have no <c>using</c> statement.
    /// </para>
    /// </summary>
    internal static class VersionTimeline
    {
        /// <summary>Default guard for very large folder trees.</summary>
        internal const int DefaultMaxFiles = 20000;

        /// <summary>
        /// Recursively scans <paramref name="folder"/> for <c>*.dll</c> and <c>*.exe</c>,
        /// groups managed assemblies by simple name (case-insensitive) and returns the groups.
        /// When <paramref name="includeSingles"/> is false only names with more than one distinct
        /// version are returned. The result is sorted by assembly name; each group is sorted by
        /// version ascending (entries without a version last).
        /// </summary>
        /// <param name="maxFiles">Stop after this many candidate files; values &lt;= 0 mean <see cref="DefaultMaxFiles"/>.</param>
        internal static List<List<TimelineEntry>> Scan(string folder, bool includeSingles, int maxFiles)
        {
            List<List<TimelineEntry>> groups = new List<List<TimelineEntry>>();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return groups;
            }

            if (maxFiles <= 0)
            {
                maxFiles = DefaultMaxFiles;
            }

            List<string> files = new List<string>();
            CollectCandidates(folder, files, maxFiles);

            Dictionary<string, List<TimelineEntry>> byName =
                new Dictionary<string, List<TimelineEntry>>(StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                TimelineEntry entry = ReadEntry(file);
                if (entry == null)
                {
                    continue;
                }

                List<TimelineEntry> list;
                if (!byName.TryGetValue(entry.Name, out list))
                {
                    list = new List<TimelineEntry>();
                    byName[entry.Name] = list;
                }
                list.Add(entry);
            }

            foreach (KeyValuePair<string, List<TimelineEntry>> pair in byName)
            {
                List<TimelineEntry> list = pair.Value;
                list.Sort(CompareEntries);
                if (includeSingles || DistinctVersionCount(list) > 1)
                {
                    groups.Add(list);
                }
            }

            groups.Sort(delegate(List<TimelineEntry> left, List<TimelineEntry> right)
            {
                string leftName = left.Count == 0 ? string.Empty : left[0].Name;
                string rightName = right.Count == 0 ? string.Empty : right[0].Name;
                return StringComparer.OrdinalIgnoreCase.Compare(leftName, rightName);
            });

            return groups;
        }

        /// <summary>
        /// Renders a plain-text report: one section per assembly name with its files sorted by
        /// version, followed by a summary line. Safe for <c>null</c> and empty input.
        /// </summary>
        internal static string FormatReport(List<List<TimelineEntry>> groups)
        {
            StringBuilder text = new StringBuilder();
            if (groups == null || groups.Count == 0)
            {
                text.AppendLine("No version groups found.");
                return text.ToString();
            }

            int totalEntries = 0;
            int multipleVersionGroups = 0;

            foreach (List<TimelineEntry> group in groups)
            {
                if (group == null || group.Count == 0)
                {
                    continue;
                }

                List<TimelineEntry> sorted = new List<TimelineEntry>(group);
                sorted.Sort(CompareEntries);

                int versions = DistinctVersionCount(sorted);
                if (versions > 1)
                {
                    multipleVersionGroups++;
                }
                totalEntries += sorted.Count;

                string heading = sorted[0].Name + "  (" + sorted.Count +
                                 (sorted.Count == 1 ? " file" : " files") +
                                 (versions > 1 ? ", " + versions + " versions" : string.Empty) + ")";
                text.AppendLine(heading);

                foreach (TimelineEntry entry in sorted)
                {
                    string version = entry.Version == null ? "?" : entry.Version.ToString();
                    string target = string.IsNullOrEmpty(entry.TargetFramework) ? "unknown" : entry.TargetFramework;
                    string modified = entry.Modified == DateTime.MinValue
                        ? "?"
                        : entry.Modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

                    text.AppendLine("  " + version.PadRight(14) + target.PadRight(18) + modified.PadRight(18) +
                                    FormatSize(entry.Size).PadLeft(10) + "  " + entry.Path);
                }
                text.AppendLine();
            }

            text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0} assembly name(s), {1} file(s); {2} name(s) with more than one version.",
                groups.Count, totalEntries, multipleVersionGroups));

            return text.ToString();
        }

        /// <summary>
        /// Compares two timeline entries with <see cref="AssemblyDiff"/> and returns a short
        /// summary such as <c>added 3, removed 1, changed 12</c>. Returns <c>null</c> when the
        /// files cannot be read; comparison failures never escape to the caller.
        /// </summary>
        internal static string Compare(TimelineEntry left, TimelineEntry right)
        {
            if (left == null || right == null ||
                string.IsNullOrEmpty(left.Path) || string.IsNullOrEmpty(right.Path))
            {
                return null;
            }

            // The bundled Cecil (0.9-era) has no IDisposable: ModuleDefinition.ReadModule closes
            // the file stream in its own using block, so there is no handle to release here.
            AssemblyDefinition leftAssembly = null;
            AssemblyDefinition rightAssembly = null;
            try
            {
                ReaderParameters parameters = new ReaderParameters
                {
                    ReadingMode = ReadingMode.Immediate,
                    ReadSymbols = false
                };

                leftAssembly = AssemblyDefinition.ReadAssembly(left.Path, parameters);
                rightAssembly = AssemblyDefinition.ReadAssembly(right.Path, parameters);
                DiffReport report = AssemblyDiff.Compare(leftAssembly, rightAssembly);

                return string.Format(CultureInfo.InvariantCulture,
                    "added {0}, removed {1}, changed {2}",
                    report.Count(ChangeKind.Added),
                    report.Count(ChangeKind.Removed),
                    report.Count(ChangeKind.Changed));
            }
            catch (Exception ex)
            {
                Log.Verbose("Timeline comparison failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Computes and caches the obfuscation score of one entry. This runs the full
        /// <see cref="ObfuscatorFingerprint"/>, which walks every type and method body, so it is
        /// deliberately not part of <see cref="Scan"/>. Returns -1 when the file is unreadable.
        /// </summary>
        internal static int ComputeObfuscationScore(TimelineEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Path))
            {
                return -1;
            }
            if (entry.ObfuscationScore >= 0)
            {
                return entry.ObfuscationScore;
            }

            AssemblyDefinition assembly = null;
            try
            {
                ReaderParameters parameters = new ReaderParameters
                {
                    ReadingMode = ReadingMode.Deferred,
                    ReadSymbols = false
                };
                assembly = AssemblyDefinition.ReadAssembly(entry.Path, parameters);
                FingerprintReport report = ObfuscatorFingerprint.Analyse(assembly, entry.Path);
                if (report != null && report.Indicators != null)
                {
                    entry.ObfuscationScore = report.Indicators.ObfuscationScore;
                }
                return entry.ObfuscationScore;
            }
            catch (Exception ex)
            {
                Log.Verbose("Unable to fingerprint '" + entry.Path + "': " + ex.Message);
                return -1;
            }
        }

        /// <summary>Number of distinct versions in a group; entries without a version count as one.</summary>
        internal static int DistinctVersionCount(List<TimelineEntry> group)
        {
            if (group == null)
            {
                return 0;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (TimelineEntry entry in group)
            {
                seen.Add(entry.Version == null ? "?" : entry.Version.ToString());
            }
            return seen.Count;
        }

        /// <summary>Sorts by version ascending with null versions last, then by path.</summary>
        internal static int CompareEntries(TimelineEntry left, TimelineEntry right)
        {
            int result = CompareVersions(left == null ? null : left.Version, right == null ? null : right.Version);
            if (result != 0)
            {
                return result;
            }

            string leftPath = left == null ? string.Empty : left.Path;
            string rightPath = right == null ? string.Empty : right.Path;
            return StringComparer.OrdinalIgnoreCase.Compare(leftPath, rightPath);
        }

        private static int CompareVersions(Version left, Version right)
        {
            if (left == null && right == null)
            {
                return 0;
            }
            if (left == null)
            {
                return 1; // nulls last
            }
            if (right == null)
            {
                return -1;
            }
            return left.CompareTo(right);
        }

        /// <summary>
        /// Walks the tree iteratively. Reparse points (junctions) are not followed so a
        /// self-referencing folder cannot turn the scan into an infinite loop.
        /// </summary>
        private static void CollectCandidates(string folder, List<string> files, int maxFiles)
        {
            Stack<string> pending = new Stack<string>();
            pending.Push(folder);

            while (pending.Count > 0 && files.Count < maxFiles)
            {
                string current = pending.Pop();

                string[] entries;
                try
                {
                    entries = Directory.GetFiles(current);
                }
                catch (Exception)
                {
                    continue; // unreadable directory
                }

                foreach (string file in entries)
                {
                    if (files.Count >= maxFiles)
                    {
                        break;
                    }

                    string extension = Path.GetExtension(file);
                    if (string.Equals(extension, ".dll", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        files.Add(file);
                    }
                }

                string[] directories;
                try
                {
                    directories = Directory.GetDirectories(current);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (string directory in directories)
                {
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

        /// <summary>Reads one candidate file; returns null for anything that is not a readable managed assembly.</summary>
        private static TimelineEntry ReadEntry(string path)
        {
            AssemblyDefinition assembly = null;
            try
            {
                ReaderParameters parameters = new ReaderParameters
                {
                    ReadingMode = ReadingMode.Deferred,
                    ReadSymbols = false
                };

                assembly = AssemblyDefinition.ReadAssembly(path, parameters);

                TimelineEntry entry = new TimelineEntry();
                entry.Path = path;
                entry.IsManaged = true;
                entry.ObfuscationScore = -1;

                entry.Name = assembly.Name == null || string.IsNullOrEmpty(assembly.Name.Name)
                    ? Path.GetFileNameWithoutExtension(path)
                    : assembly.Name.Name;
                entry.Version = assembly.Name == null ? null : assembly.Name.Version;
                entry.TargetFramework = ReadTargetFramework(assembly);

                try
                {
                    FileInfo info = new FileInfo(path);
                    entry.Modified = info.LastWriteTime;
                    entry.Size = info.Length;
                }
                catch (Exception)
                {
                    entry.Modified = DateTime.MinValue;
                    entry.Size = 0;
                }

                entry.Label = BuildLabel(entry);
                return entry;
            }
            catch (Exception)
            {
                // Locked, truncated, native or otherwise unreadable: skip it, never throw.
                return null;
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
                    return ShortenFramework(raw);
                }
            }
            catch (Exception ex)
            {
                Log.Verbose("Unable to read TargetFrameworkAttribute from '" + assembly.Name + "': " + ex.Message);
            }
            return null;
        }

        /// <summary>
        /// Turns the attribute value into a compact name:
        /// <c>.NETFramework,Version=v4.0</c> becomes <c>.NET 4.0</c>,
        /// <c>.NETCoreApp,Version=v6.0</c> becomes <c>.NET 6.0</c>.
        /// </summary>
        internal static string ShortenFramework(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            string value = raw.Trim();
            int versionIndex = value.IndexOf("Version=v", StringComparison.OrdinalIgnoreCase);
            string version = versionIndex >= 0 ? value.Substring(versionIndex + 9).Trim() : string.Empty;

            if (value.StartsWith(".NETFramework", StringComparison.OrdinalIgnoreCase))
            {
                return version.Length == 0 ? ".NET Framework" : ".NET " + version;
            }
            if (value.StartsWith(".NETCoreApp", StringComparison.OrdinalIgnoreCase))
            {
                return version.Length == 0 ? ".NET" : ".NET " + version;
            }
            if (value.StartsWith(".NETStandard", StringComparison.OrdinalIgnoreCase))
            {
                return version.Length == 0 ? ".NET Standard" : ".NET Standard " + version;
            }
            if (value.StartsWith(".NETPlatform", StringComparison.OrdinalIgnoreCase))
            {
                return version.Length == 0 ? ".NET Platform" : ".NET Platform " + version;
            }

            // Unknown profile (e.g. Silverlight or a hand-written value): keep it readable.
            return value;
        }

        private static string BuildLabel(TimelineEntry entry)
        {
            string version = entry.Version == null ? "?" : entry.Version.ToString();
            string target = string.IsNullOrEmpty(entry.TargetFramework) ? "unknown" : entry.TargetFramework;
            string modified = entry.Modified == DateTime.MinValue
                ? "?"
                : entry.Modified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            // U+00B7 MIDDLE DOT, kept as an escape so the source stays ASCII-safe.
            return version + "  \u00B7  " + target + "  \u00B7  " + modified;
        }

        /// <summary>Human readable file size, matching the health report wording.</summary>
        internal static string FormatSize(long bytes)
        {
            if (bytes >= 1024 * 1024)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB", bytes / (1024.0 * 1024.0));
            }
            if (bytes >= 1024)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.0} KB", bytes / 1024.0);
            }
            return bytes.ToString(CultureInfo.InvariantCulture) + " bytes";
        }
    }
}
