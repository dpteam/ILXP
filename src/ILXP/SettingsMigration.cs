using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace ILXP
{
    /// <summary>
    /// One key/value pair read from a foreign settings store (ILSpy, dnSpy) or from a
    /// portable ILXP settings file. The instance doubles as a row of the import report:
    /// <see cref="MappedTo"/> is null when ILXP has no matching setting and the value is
    /// therefore never applied.
    /// </summary>
    internal sealed class ImportedSetting
    {
        /// <summary>Origin of the value: "ILSpy", "dnSpy" or "ILXP".</summary>
        public string Source;

        /// <summary>Key exactly as the source file spells it.</summary>
        public string Key;

        /// <summary>Value read from the source file, trimmed.</summary>
        public string Value;

        /// <summary>ILXP setting the key maps to, or null when the key is not mapped.</summary>
        public string MappedTo;

        /// <summary>True only when the value was actually written to <see cref="AppSettings"/>.</summary>
        public bool Applied;
    }

    /// <summary>
    /// Result of a settings import. A dry run keeps every <see cref="ImportedSetting.Applied"/>
    /// flag false and <see cref="Applied"/> at zero while <see cref="Mapped"/> still tells how
    /// many values would be written.
    /// </summary>
    internal sealed class SettingsMigrationReport
    {
        /// <summary>Every key that was read, in file order.</summary>
        public List<ImportedSetting> Items = new List<ImportedSetting>();

        /// <summary>Number of values that were written to the settings object.</summary>
        public int Applied;

        /// <summary>Number of keys that could not be mapped (or had an invalid value).</summary>
        public int Skipped;

        /// <summary>Number of keys that map to a real ILXP setting (applied or not).</summary>
        public int Mapped;

        /// <summary>True when the import only previewed the changes.</summary>
        public bool DryRun;

        /// <summary>Files the report was built from.</summary>
        public List<string> Sources = new List<string>();

        /// <summary>Diagnostics: missing files, malformed XML, duplicates, size limits.</summary>
        public List<string> Notes = new List<string>();

        /// <summary>
        /// Plain-text report used by the settings dialog and the command line. One row per
        /// imported key, followed by the diagnostic notes.
        /// </summary>
        public string Format()
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("ILXP settings import");
            text.AppendLine("mode: " + (DryRun ? "dry run (nothing written)" : "apply"));
            if (Sources.Count > 0)
            {
                text.AppendLine("sources:");
                foreach (string source in Sources)
                {
                    text.AppendLine("  " + source);
                }
            }
            text.AppendLine("items: " + Items.Count + ", mapped: " + Mapped +
                ", applied: " + Applied + ", skipped: " + Skipped);
            if (Notes.Count > 0)
            {
                text.AppendLine("notes:");
                foreach (string note in Notes)
                {
                    text.AppendLine("  " + note);
                }
            }
            text.AppendLine("settings:");
            foreach (ImportedSetting item in Items)
            {
                text.Append("  [").Append(item.Source).Append("] ")
                    .Append(item.Key).Append(" = ").Append(DescribeValue(item.Value));
                if (item.MappedTo == null)
                {
                    text.Append(" -> (unmapped)");
                }
                else
                {
                    text.Append(" -> ").Append(item.MappedTo);
                    if (item.Applied)
                    {
                        text.Append(" (applied)");
                    }
                    else if (DryRun)
                    {
                        text.Append(" (would apply)");
                    }
                    else
                    {
                        text.Append(" (not applied)");
                    }
                }
                text.AppendLine();
            }
            return text.ToString();
        }

        /// <summary>Short, single-line rendering of a value for the report.</summary>
        private static string DescribeValue(string value)
        {
            string text = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (text.Length == 0)
            {
                return "(empty)";
            }
            if (text.Length > 120)
            {
                return text.Substring(0, 117) + "...";
            }
            return text;
        }
    }

    /// <summary>
    /// Moves settings between ILXP and other decompilers. ILSpy keeps a single
    /// <c>%APPDATA%\ICSharpCode\ILSpy.xml</c>; dnSpy spreads its options over several
    /// files in <c>%APPDATA%\dnSpy</c>. Both formats are read defensively: malformed XML,
    /// missing files, oversized files and duplicate keys are reported, never thrown.
    ///
    /// The portable <c>.ilxp-settings</c> format written by <see cref="Export"/> is a
    /// documented INI-like file that round-trips through <see cref="ImportFile"/>.
    /// </summary>
    internal static class SettingsMigration
    {
        /// <summary>Files above this size are skipped instead of being parsed.</summary>
        private const long MaxFileBytes = 4L * 1024L * 1024L;

        /// <summary>Maximum number of notes kept in a report (keeps the dialog readable).</summary>
        private const int MaxNotes = 40;

        /// <summary>Portable settings extension.</summary>
        internal const string FileExtension = ".ilxp-settings";

        /// <summary>Every ILXP setting that can be exported and imported.</summary>
        private static readonly SettingDescriptor[] KnownSettings;

        /// <summary>Lookup of the known settings by their ILXP name.</summary>
        private static readonly Dictionary<string, SettingDescriptor> KnownByName;

        /// <summary>Foreign key names that map to an ILXP setting name.</summary>
        private static readonly Dictionary<string, string> SourceKeyMap;

        static SettingsMigration()
        {
            KnownSettings = BuildKnownSettings();
            KnownByName = new Dictionary<string, SettingDescriptor>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < KnownSettings.Length; i++)
            {
                KnownByName[KnownSettings[i].Name] = KnownSettings[i];
            }
            SourceKeyMap = BuildSourceKeyMap();
        }

        // ------------------------------------------------------------------
        // Detection
        // ------------------------------------------------------------------

        /// <summary>
        /// Returns the settings files of other decompilers that exist on this machine.
        /// The list is empty when neither ILSpy nor dnSpy has ever been started.
        /// </summary>
        internal static List<string> DetectSources()
        {
            List<string> sources = new List<string>();
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrEmpty(appData))
                {
                    return sources;
                }

                AddExisting(sources, Path.Combine(appData, "ICSharpCode", "ILSpy.xml"));

                string dnSpy = Path.Combine(appData, "dnSpy");
                if (Directory.Exists(dnSpy))
                {
                    string[] files = Directory.GetFiles(dnSpy, "*.xml");
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length; i++)
                    {
                        AddExisting(sources, files[i]);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to detect ILSpy / dnSpy settings.", ex);
            }
            return sources;
        }

        private static void AddExisting(List<string> sources, string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path) && !sources.Contains(path))
                {
                    sources.Add(path);
                }
            }
            catch (Exception)
            {
                // A path we cannot even probe is simply not offered.
            }
        }

        // ------------------------------------------------------------------
        // Import from ILSpy / dnSpy
        // ------------------------------------------------------------------

        /// <summary>
        /// Reads every detected ILSpy / dnSpy settings file and maps the keys ILXP knows.
        /// When <paramref name="apply"/> is false nothing is written and the returned report
        /// is a preview. When it is true the mapped values are stored and the settings file
        /// is saved.
        /// </summary>
        internal static SettingsMigrationReport Import(AppSettings settings, bool apply)
        {
            return Import(settings, apply, DetectSources());
        }

        /// <summary>
        /// Same as <see cref="Import(AppSettings, bool)"/> but for an explicit list of files.
        /// The settings dialog uses it for the checked sources.
        /// </summary>
        internal static SettingsMigrationReport Import(AppSettings settings, bool apply, IList<string> sources)
        {
            SettingsMigrationReport report = new SettingsMigrationReport();
            report.DryRun = !apply;

            if (settings == null)
            {
                AddNote(report, "No settings object was supplied.");
                return report;
            }
            if (sources == null || sources.Count == 0)
            {
                AddNote(report, "No ILSpy or dnSpy settings files were found.");
                return report;
            }

            for (int i = 0; i < sources.Count; i++)
            {
                string path = sources[i];
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }
                report.Sources.Add(path);
                string sourceName = DescribeSourceName(path);
                List<KeyValuePair<string, string>> pairs = ReadSource(path, report);
                for (int j = 0; j < pairs.Count; j++)
                {
                    ImportedSetting item = CreateItem(settings, sourceName, pairs[j].Key,
                        pairs[j].Value, apply);
                    report.Items.Add(item);
                    if (item.MappedTo != null)
                    {
                        report.Mapped++;
                    }
                    else
                    {
                        report.Skipped++;
                    }
                    if (item.Applied)
                    {
                        report.Applied++;
                    }
                }
            }

            Finish(report, settings, apply);
            return report;
        }

        /// <summary>Creates one report row and, when requested, applies the value.</summary>
        private static ImportedSetting CreateItem(AppSettings settings, string source, string key,
            string value, bool apply)
        {
            return CreateItemForTarget(settings, source, key, value, LookupTarget(key), apply);
        }

        /// <summary>
        /// Creates one report row for an explicit ILXP target name. XML imports resolve the
        /// target through the mapping table; portable files already use ILXP key names.
        /// </summary>
        private static ImportedSetting CreateItemForTarget(AppSettings settings, string source,
            string key, string value, string target, bool apply)
        {
            ImportedSetting item = new ImportedSetting();
            item.Source = source;
            item.Key = key;
            item.Value = value;

            if (target != null)
            {
                SettingDescriptor descriptor = FindDescriptor(target);
                if (descriptor != null)
                {
                    string canonical = descriptor.Normalize(value);
                    if (canonical != null)
                    {
                        item.MappedTo = descriptor.Name;
                        if (apply)
                        {
                            descriptor.Write(settings, canonical);
                            item.Applied = true;
                        }
                    }
                }
            }
            return item;
        }

        // ------------------------------------------------------------------
        // Portable export / import
        // ------------------------------------------------------------------

        /// <summary>
        /// Writes every ILXP setting to a portable <c>.ilxp-settings</c> file. Failures are
        /// logged; use <see cref="TryExport"/> when the caller needs the error message.
        /// </summary>
        internal static void Export(AppSettings settings, string path)
        {
            string error;
            if (!TryExport(settings, path, out error))
            {
                Log.Warn("Unable to export settings: " + error);
            }
        }

        /// <summary>Export with an explicit result, used by the dialog and the command line.</summary>
        internal static bool TryExport(AppSettings settings, string path, out string error)
        {
            error = null;
            if (settings == null)
            {
                error = "No settings object was supplied.";
                return false;
            }
            if (string.IsNullOrEmpty(path))
            {
                error = "No output path was supplied.";
                return false;
            }

            try
            {
                StringBuilder text = new StringBuilder();
                text.AppendLine("; ILXP portable settings");
                text.AppendLine("; generated by ILXP " + AppInfo.VersionText);
                text.AppendLine(";");
                text.AppendLine("; INI-like format: one key=value pair per line inside the [ILXP] section.");
                text.AppendLine("; Lines starting with ';' or '#' are comments. Unknown keys are");
                text.AppendLine("; reported and skipped, never applied.");
                text.AppendLine("; Import with Settings > Import > Import settings..., or with");
                text.AppendLine(";   ILXP --import-settings-file <path> [--apply]");
                text.AppendLine();
                text.AppendLine("[ILXP]");
                for (int i = 0; i < KnownSettings.Length; i++)
                {
                    SettingDescriptor descriptor = KnownSettings[i];
                    text.Append(descriptor.Name).Append('=')
                        .AppendLine(SanitizeLine(descriptor.Read(settings)));
                }

                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }
                File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Warn("Unable to export settings to '" + path + "'.", ex);
                return false;
            }
        }

        /// <summary>
        /// Imports a portable <c>.ilxp-settings</c> file. Keys that do not match an ILXP
        /// setting are reported as skipped and are never applied. A dry run (apply = false)
        /// leaves the settings object untouched.
        /// </summary>
        internal static SettingsMigrationReport ImportFile(AppSettings settings, string path, bool apply)
        {
            SettingsMigrationReport report = new SettingsMigrationReport();
            report.DryRun = !apply;

            if (settings == null)
            {
                AddNote(report, "No settings object was supplied.");
                return report;
            }

            string text;
            string error;
            if (!TryReadCapped(path, out text, out error))
            {
                AddNote(report, error);
                return report;
            }
            report.Sources.Add(path);

            List<KeyValuePair<string, string>> pairs = ParseIni(text, report);
            for (int i = 0; i < pairs.Count; i++)
            {
                ImportedSetting item = CreateItemForTarget(settings, "ILXP", pairs[i].Key,
                    pairs[i].Value, pairs[i].Key, apply);
                report.Items.Add(item);
                if (item.MappedTo != null)
                {
                    report.Mapped++;
                }
                else
                {
                    report.Skipped++;
                }
                if (item.Applied)
                {
                    report.Applied++;
                }
            }

            Finish(report, settings, apply);
            return report;
        }

        /// <summary>Parses the INI-like file, keeping the last value of a duplicated key.</summary>
        private static List<KeyValuePair<string, string>> ParseIni(string text, SettingsMigrationReport report)
        {
            List<KeyValuePair<string, string>> pairs = new List<KeyValuePair<string, string>>();
            Dictionary<string, int> index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string section = null;
            int lineNumber = 0;

            using (StringReader reader = new StringReader(text ?? string.Empty))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNumber++;
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }
                    if (trimmed.StartsWith(";", StringComparison.Ordinal) ||
                        trimmed.StartsWith("#", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (trimmed.StartsWith("[", StringComparison.Ordinal) &&
                        trimmed.EndsWith("]", StringComparison.Ordinal))
                    {
                        section = trimmed.Substring(1, trimmed.Length - 2).Trim();
                        if (!string.Equals(section, "ILXP", StringComparison.OrdinalIgnoreCase))
                        {
                            AddNote(report, "Section [" + section + "] ignored; only [ILXP] is imported.");
                        }
                        continue;
                    }
                    if (section != null && !string.Equals(section, "ILXP", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int separator = trimmed.IndexOf('=');
                    if (separator <= 0)
                    {
                        AddNote(report, "Line " + lineNumber + " has no '=' and was ignored.");
                        continue;
                    }

                    string key = trimmed.Substring(0, separator).Trim();
                    string value = trimmed.Substring(separator + 1).Trim();
                    if (key.Length == 0)
                    {
                        AddNote(report, "Line " + lineNumber + " has an empty key and was ignored.");
                        continue;
                    }

                    int existing;
                    if (index.TryGetValue(key, out existing))
                    {
                        pairs[existing] = new KeyValuePair<string, string>(key, value);
                        AddNote(report, "Duplicate key '" + key + "' on line " + lineNumber +
                            "; the later value wins.");
                        continue;
                    }

                    index[key] = pairs.Count;
                    pairs.Add(new KeyValuePair<string, string>(key, value));
                }
            }
            return pairs;
        }

        // ------------------------------------------------------------------
        // XML reading
        // ------------------------------------------------------------------

        /// <summary>
        /// Reads one XML settings file and returns its key/value pairs. The parser accepts
        /// both the old flat ILSpy layout and the attribute-heavy modern layout, as well as
        /// the dnSpy &lt;Setting name="..." value="..."/&gt; shape.
        /// </summary>
        private static List<KeyValuePair<string, string>> ReadSource(string path, SettingsMigrationReport report)
        {
            List<KeyValuePair<string, string>> pairs = new List<KeyValuePair<string, string>>();
            string text;
            string error;
            if (!TryReadCapped(path, out text, out error))
            {
                AddNote(report, error);
                return pairs;
            }

            try
            {
                XmlDocument document = new XmlDocument();
                document.XmlResolver = null;
                document.LoadXml(text);

                XmlElement root = document.DocumentElement;
                if (root == null)
                {
                    AddNote(report, "No XML root element in " + path + ".");
                    return pairs;
                }

                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectSettings(root, true, pairs, seen, report, path);
            }
            catch (XmlException ex)
            {
                AddNote(report, "Malformed XML in " + path + " at line " + ex.LineNumber +
                    ", position " + ex.LinePosition + ".");
                Log.Warn("Malformed settings XML in '" + path + "'.", ex);
            }
            catch (Exception ex)
            {
                AddNote(report, "Cannot parse " + path + ": " + ex.Message);
                Log.Warn("Cannot parse settings file '" + path + "'.", ex);
            }
            return pairs;
        }

        /// <summary>
        /// Walks the XML tree and records every value it recognises. Attributes become keys
        /// of their own (the modern ILSpy layout keeps all options in attributes), leaf
        /// elements use their name and text, and the dnSpy name/value attribute pair wins.
        /// </summary>
        private static void CollectSettings(XmlElement element, bool isRoot,
            List<KeyValuePair<string, string>> pairs, HashSet<string> seen,
            SettingsMigrationReport report, string path)
        {
            if (element == null)
            {
                return;
            }

            string name = element.LocalName;
            if (!isRoot && IsIgnoredContainer(name))
            {
                return;
            }

            if (!isRoot)
            {
                XmlAttribute nameAttribute = FindAttribute(element, "name");
                XmlAttribute valueAttribute = FindAttribute(element, "value");
                if (nameAttribute != null && valueAttribute != null)
                {
                    AddPair(pairs, seen, report, path, nameAttribute.Value, valueAttribute.Value);
                }
                else
                {
                    foreach (XmlAttribute attribute in element.Attributes)
                    {
                        if (attribute.Prefix == "xmlns" || attribute.Name == "xmlns")
                        {
                            continue;
                        }
                        string attributeName = attribute.LocalName;
                        if (string.Equals(attributeName, "name", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(attributeName, "value", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        AddPair(pairs, seen, report, path, attributeName, attribute.Value);
                    }
                }

                if (!HasChildElements(element))
                {
                    string innerText = element.InnerText;
                    if (!string.IsNullOrEmpty(innerText) && innerText.Trim().Length > 0)
                    {
                        AddPair(pairs, seen, report, path, name, innerText.Trim());
                    }
                }
            }

            foreach (XmlNode child in element.ChildNodes)
            {
                XmlElement childElement = child as XmlElement;
                if (childElement != null)
                {
                    CollectSettings(childElement, false, pairs, seen, report, path);
                }
            }
        }

        private static bool IsIgnoredContainer(string name)
        {
            return string.Equals(name, "AssemblyLists", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Assembly", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Node", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasChildElements(XmlElement element)
        {
            foreach (XmlNode child in element.ChildNodes)
            {
                if (child is XmlElement)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Case-insensitive attribute lookup (dnSpy is not consistent about case).</summary>
        private static XmlAttribute FindAttribute(XmlElement element, string name)
        {
            foreach (XmlAttribute attribute in element.Attributes)
            {
                if (string.Equals(attribute.LocalName, name, StringComparison.OrdinalIgnoreCase))
                {
                    return attribute;
                }
            }
            return null;
        }

        private static void AddPair(List<KeyValuePair<string, string>> pairs, HashSet<string> seen,
            SettingsMigrationReport report, string path, string key, string value)
        {
            string trimmedKey = (key ?? string.Empty).Trim();
            if (trimmedKey.Length == 0)
            {
                return;
            }
            if (seen.Contains(trimmedKey))
            {
                AddNote(report, "Duplicate key '" + trimmedKey + "' in " +
                    Path.GetFileName(path) + " ignored.");
                return;
            }
            seen.Add(trimmedKey);
            pairs.Add(new KeyValuePair<string, string>(trimmedKey, (value ?? string.Empty).Trim()));
        }

        /// <summary>Reads a file but refuses anything above the 4 MB limit.</summary>
        private static bool TryReadCapped(string path, out string text, out string error)
        {
            text = null;
            error = null;
            try
            {
                if (string.IsNullOrEmpty(path))
                {
                    error = "No settings file was supplied.";
                    return false;
                }
                if (!File.Exists(path))
                {
                    error = "File not found: " + path;
                    return false;
                }

                FileInfo info = new FileInfo(path);
                if (info.Length > MaxFileBytes)
                {
                    error = "File is larger than the 4 MB limit and was skipped: " + path;
                    return false;
                }

                using (StreamReader reader = new StreamReader(path, Encoding.UTF8, true))
                {
                    text = reader.ReadToEnd();
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Cannot read " + path + ": " + ex.Message;
                Log.Warn("Cannot read settings file '" + path + "'.", ex);
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Mapping table
        // ------------------------------------------------------------------

        /// <summary>Maps a foreign key name to an ILXP setting name (null when unknown).</summary>
        private static string LookupTarget(string key)
        {
            string target;
            return key != null && SourceKeyMap.TryGetValue(key, out target) ? target : null;
        }

        private static SettingDescriptor FindDescriptor(string name)
        {
            SettingDescriptor descriptor;
            return name != null && KnownByName.TryGetValue(name, out descriptor) ? descriptor : null;
        }

        private static Dictionary<string, string> BuildSourceKeyMap()
        {
            Dictionary<string, string> map =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // ILSpy: old flat key, current DecompilerSettings attribute.
            map["AutoLoadAssembliesOnStartup"] = "AutoLoadReferences";
            map["AutoLoadAssemblyReferences"] = "AutoLoadReferences";
            map["AutoLoadReferences"] = "AutoLoadReferences";

            // ILSpy stores the output language in LanguageVersion (old) or Language (filter).
            map["LanguageVersion"] = "SelectedLanguage";
            map["Language"] = "SelectedLanguage";
            map["SelectedLanguage"] = "SelectedLanguage";

            map["ExpandDepth"] = "TreeExpandDepth";
            map["TreeExpandDepth"] = "TreeExpandDepth";
            map["LazyReferences"] = "LazyReferences";
            map["ShowLoadingOverlay"] = "ShowLoadingOverlay";
            map["RecursiveFolders"] = "RecursiveFolders";

            map["MusicEnabled"] = "MusicEnabled";
            map["MusicTrack"] = "MusicTrack";
            map["MusicVolume"] = "MusicVolume";

            map["DecompilerTarget"] = "DecompilerTarget";
            map["OutputDialect"] = "DecompilerTarget";
            map["Dialect"] = "DecompilerTarget";

            return map;
        }

        private static SettingDescriptor[] BuildKnownSettings()
        {
            return new[]
            {
                new SettingDescriptor(
                    "SelectedLanguage",
                    delegate(AppSettings settings)
                    {
                        return settings.SelectedLanguage.ToString(CultureInfo.InvariantCulture);
                    },
                    NormalizeLanguage,
                    delegate(AppSettings settings, string value)
                    {
                        settings.SelectedLanguage = int.Parse(value, CultureInfo.InvariantCulture);
                    }),

                new SettingDescriptor(
                    "TreeExpandDepth",
                    delegate(AppSettings settings)
                    {
                        return settings.TreeExpandDepth.ToString(CultureInfo.InvariantCulture);
                    },
                    NormalizeTreeDepth,
                    delegate(AppSettings settings, string value)
                    {
                        settings.TreeExpandDepth = int.Parse(value, CultureInfo.InvariantCulture);
                    }),

                new SettingDescriptor(
                    "LazyReferences",
                    delegate(AppSettings settings) { return settings.LazyReferences ? "1" : "0"; },
                    NormalizeBool,
                    delegate(AppSettings settings, string value)
                    {
                        settings.LazyReferences = value == "1";
                    }),

                new SettingDescriptor(
                    "ShowLoadingOverlay",
                    delegate(AppSettings settings) { return settings.ShowLoadingOverlay ? "1" : "0"; },
                    NormalizeBool,
                    delegate(AppSettings settings, string value)
                    {
                        settings.ShowLoadingOverlay = value == "1";
                    }),

                new SettingDescriptor(
                    "AutoLoadReferences",
                    delegate(AppSettings settings) { return settings.AutoLoadReferences ? "1" : "0"; },
                    NormalizeBool,
                    delegate(AppSettings settings, string value)
                    {
                        settings.AutoLoadReferences = value == "1";
                    }),

                new SettingDescriptor(
                    "RecursiveFolders",
                    delegate(AppSettings settings) { return settings.RecursiveFolders ? "1" : "0"; },
                    NormalizeBool,
                    delegate(AppSettings settings, string value)
                    {
                        settings.RecursiveFolders = value == "1";
                    }),

                new SettingDescriptor(
                    "MusicEnabled",
                    delegate(AppSettings settings) { return settings.MusicEnabled ? "1" : "0"; },
                    NormalizeBool,
                    delegate(AppSettings settings, string value)
                    {
                        settings.MusicEnabled = value == "1";
                    }),

                new SettingDescriptor(
                    "MusicTrack",
                    delegate(AppSettings settings) { return settings.MusicTrack; },
                    NormalizeText,
                    delegate(AppSettings settings, string value)
                    {
                        settings.MusicTrack = value;
                    }),

                new SettingDescriptor(
                    "MusicVolume",
                    delegate(AppSettings settings)
                    {
                        return settings.MusicVolume.ToString("0.00", CultureInfo.InvariantCulture);
                    },
                    NormalizeVolume,
                    delegate(AppSettings settings, string value)
                    {
                        settings.MusicVolume = float.Parse(value, NumberStyles.Float,
                            CultureInfo.InvariantCulture);
                    }),

                new SettingDescriptor(
                    "DecompilerTarget",
                    delegate(AppSettings settings) { return settings.DecompilerTarget; },
                    NormalizeDialect,
                    delegate(AppSettings settings, string value)
                    {
                        settings.DecompilerTarget = value;
                    }),

                new SettingDescriptor(
                    "LastFile",
                    delegate(AppSettings settings) { return settings.LastFile; },
                    NormalizeText,
                    delegate(AppSettings settings, string value)
                    {
                        settings.LastFile = value;
                    }),

                new SettingDescriptor(
                    "LastSelectedNodePath",
                    delegate(AppSettings settings) { return settings.LastSelectedNodePath; },
                    NormalizeText,
                    delegate(AppSettings settings, string value)
                    {
                        settings.LastSelectedNodePath = value;
                    })
            };
        }

        // ------------------------------------------------------------------
        // Value normalisation
        // ------------------------------------------------------------------

        private static string NormalizeBool(string value)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                return null;
            }
            if (text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "on", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }
            if (text == "0" || string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "no", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(text, "off", StringComparison.OrdinalIgnoreCase))
            {
                return "0";
            }
            return null;
        }

        private static string NormalizeLanguage(string value)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                return null;
            }

            int number;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            {
                return number >= 0 && number <= 2
                    ? number.ToString(CultureInfo.InvariantCulture)
                    : null;
            }

            string lower = text.ToLowerInvariant().Replace(" ", string.Empty).Replace("#", "sharp");
            if (lower == "il" || lower == "ilasm")
            {
                return "0";
            }
            if (lower == "csharp" || lower == "cs" || lower == "csharp1")
            {
                return "1";
            }
            if (lower == "vb" || lower == "visualbasic" || lower == "vbnet")
            {
                return "2";
            }
            return null;
        }

        private static string NormalizeTreeDepth(string value)
        {
            int number;
            if (!int.TryParse((value ?? string.Empty).Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out number))
            {
                return null;
            }
            if (number < -1 || number > 9)
            {
                return null;
            }
            return number.ToString(CultureInfo.InvariantCulture);
        }

        private static string NormalizeVolume(string value)
        {
            float volume;
            if (!float.TryParse((value ?? string.Empty).Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out volume))
            {
                return null;
            }
            if (volume < 0f || volume > 1f)
            {
                return null;
            }
            return volume.ToString("0.00", CultureInfo.InvariantCulture);
        }

        private static string NormalizeDialect(string value)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                return null;
            }
            if (string.Equals(text, "auto", StringComparison.OrdinalIgnoreCase))
            {
                return "auto";
            }

            string compact = text.ToLowerInvariant().Replace(" ", string.Empty).Replace("#", string.Empty);
            if (compact.StartsWith("csharp", StringComparison.Ordinal))
            {
                compact = "cs" + compact.Substring(6);
            }

            if (compact.StartsWith("cs", StringComparison.Ordinal))
            {
                int end = 2;
                while (end < compact.Length && char.IsDigit(compact[end]))
                {
                    end++;
                }
                string digits = compact.Substring(2, end - 2);
                int number;
                if (digits.Length > 0 && int.TryParse(digits, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out number) && number >= 1 && number <= 9)
                {
                    return "cs" + number.ToString(CultureInfo.InvariantCulture);
                }
            }

            if (compact == "visualbasic" || compact == "vbnet" || compact == "vb.net")
            {
                return "vb";
            }
            if (compact == "ilasm")
            {
                return "il";
            }

            OutputDialect dialect = OutputDialect.FromId(compact);
            return dialect == null ? null : dialect.Id;
        }

        private static string NormalizeText(string value)
        {
            return (value ?? string.Empty).Trim();
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        /// <summary>Saves the settings after an apply run and records the outcome.</summary>
        private static void Finish(SettingsMigrationReport report, AppSettings settings, bool apply)
        {
            if (!apply)
            {
                return;
            }
            if (report.Applied > 0)
            {
                settings.Save();
            }
            else
            {
                AddNote(report, "Nothing was applied; the settings file was left unchanged.");
            }
        }

        private static void AddNote(SettingsMigrationReport report, string note)
        {
            if (report == null || string.IsNullOrEmpty(note) || report.Notes.Count >= MaxNotes)
            {
                return;
            }
            report.Notes.Add(note);
        }

        private static string SanitizeLine(string value)
        {
            return (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string DescribeSourceName(string path)
        {
            string directory = Path.GetDirectoryName(path) ?? string.Empty;
            string combined = Path.Combine(directory, Path.GetFileName(path));
            if (combined.IndexOf("dnSpy", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "dnSpy";
            }
            if (combined.IndexOf("ILSpy", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "ILSpy";
            }
            if (path.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
            {
                return "ILXP";
            }
            return "ILSpy";
        }

        /// <summary>One exportable/importable ILXP setting and its text conversion.</summary>
        private sealed class SettingDescriptor
        {
            public SettingDescriptor(string name, Func<AppSettings, string> read,
                Func<string, string> normalize, Action<AppSettings, string> write)
            {
                Name = name;
                Read = read;
                Normalize = normalize;
                Write = write;
            }

            /// <summary>ILXP setting name, as stored in the INI file.</summary>
            public string Name { get; private set; }

            /// <summary>Reads the current value as text.</summary>
            public Func<AppSettings, string> Read { get; private set; }

            /// <summary>Validates and canonicalises text; null means the value is invalid.</summary>
            public Func<string, string> Normalize { get; private set; }

            /// <summary>Writes a canonical value to the settings object.</summary>
            public Action<AppSettings, string> Write { get; private set; }
        }
    }
}
