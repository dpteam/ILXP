using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ILXP.Interop;
using Mono.Cecil;

namespace ILXP
{
    /// <summary>
    /// Options for one batch run. Plain public fields: the command line fills them in and
    /// the (optional) batch dialog does the same, so there is nothing to keep consistent.
    /// </summary>
    internal sealed class BatchOptions
    {
        /// <summary>Folder that is scanned for <c>*.dll</c> and <c>*.exe</c>.</summary>
        public string SourceFolder;

        /// <summary>Destination root; when empty a folder next to the source is used.</summary>
        public string OutputFolder;

        /// <summary>Output language: <c>"il"</c>, <c>"cs"</c> or <c>"vb"</c>.</summary>
        public string Language;

        /// <summary>Walk sub-folders (default true).</summary>
        public bool Recursive = true;

        /// <summary>Skip System.*, mscorlib and Microsoft.* framework assemblies.</summary>
        public bool SkipFramework;

        /// <summary>Render method bodies (C#/VB). IL output always contains the bodies.</summary>
        public bool Bodies;

        /// <summary>Write one folder per assembly (default true).</summary>
        public bool PerAssemblyFolder = true;

        /// <summary>Export a full csproj/vbproj tree instead of a single source file.</summary>
        public bool ProjectExport;

        /// <summary>Keep going after a failed assembly (default true).</summary>
        public bool ContinueOnError = true;

        /// <summary>Stop after this many assemblies; zero or less means no limit.</summary>
        public int MaxAssemblies;
    }

    /// <summary>
    /// One line of a batch run: what was read, what was written, and what went wrong.
    /// </summary>
    internal sealed class BatchItem
    {
        /// <summary>Absolute path of the input file.</summary>
        public string SourcePath;

        /// <summary>Absolute path of the produced file (or project file); empty when nothing was written.</summary>
        public string OutputPath;

        /// <summary>True when the assembly was decompiled and written.</summary>
        public bool Success;

        /// <summary>Failure or skip reason; <c>null</c> on success.</summary>
        public string Error;

        /// <summary>Wall clock time spent on this assembly.</summary>
        public long Milliseconds;

        /// <summary>Number of types written (or exported).</summary>
        public int Types;

        /// <summary>Number of methods in those types.</summary>
        public int Methods;

        /// <summary>True when the file was deliberately not decompiled (native, empty, over the cap).</summary>
        public bool Skipped;

        /// <summary>Assembly simple name, or the file stem when the file is not managed.</summary>
        public string AssemblyName;

        /// <summary>Assembly version as text; empty when unknown.</summary>
        public string Version;

        /// <summary>Size of the input file in bytes.</summary>
        public long SizeBytes;

        /// <summary>Lower-case SHA-256 of the input file; empty when it could not be read.</summary>
        public string Sha256;

        /// <summary>Short status word used by the command line: ok, skip or FAIL.</summary>
        public string StatusText
        {
            get
            {
                if (Success)
                {
                    return "ok";
                }
                return Skipped ? "skip" : "FAIL";
            }
        }
    }

    /// <summary>Aggregated result of a batch run.</summary>
    internal sealed class BatchReport
    {
        /// <summary>Every assembly that was examined, in processing order.</summary>
        public List<BatchItem> Items = new List<BatchItem>();

        /// <summary>Assemblies decompiled and written.</summary>
        public int Succeeded;

        /// <summary>Assemblies that were attempted and failed.</summary>
        public int Failed;

        /// <summary>Files deliberately not decompiled: native, empty, unreadable, locked.</summary>
        public int Skipped;

        /// <summary>Candidate files that were never examined because of the cap or the framework filter.</summary>
        public int NotAttempted;

        /// <summary>Total wall clock time of the run.</summary>
        public long TotalMilliseconds;

        /// <summary>Folder that was scanned.</summary>
        public string SourceFolder;

        /// <summary>Folder the output was written to.</summary>
        public string OutputFolder;

        /// <summary>Output language of the run.</summary>
        public string Language;

        /// <summary>
        /// Plain-text report: one summary block, then every failure with its reason.
        /// Safe for <c>null</c> members and for an empty run.
        /// </summary>
        public string Format()
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("Batch decompile report");
            text.AppendLine("  source    : " + (SourceFolder ?? "?"));
            text.AppendLine("  output    : " + (OutputFolder ?? "?"));
            text.AppendLine("  language  : " + (Language ?? "?"));

            int examined = Items == null ? 0 : Items.Count;
            long average = examined == 0 ? 0 : TotalMilliseconds / examined;
            text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  examined  : {0} ({1} ok, {2} failed, {3} skipped)", examined, Succeeded, Failed, Skipped));
            if (NotAttempted > 0)
            {
                text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  not run   : {0} (over --max or filtered by --skip-framework)", NotAttempted));
            }
            text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  time      : {0} ms total, {1} ms average per examined assembly", TotalMilliseconds, average));

            if (Failed > 0)
            {
                text.AppendLine();
                text.AppendLine("Failures:");
                foreach (BatchItem item in Items)
                {
                    if (item == null || item.Success || item.Skipped)
                    {
                        continue;
                    }
                    text.AppendLine("  - " + item.SourcePath + ": " + item.Error);
                }
            }

            return text.ToString();
        }
    }

    /// <summary>
    /// Decompiles every managed assembly under a folder into IL, C# or VB.
    /// <para>
    /// The batch is defensive by design: reparse points are not followed, <c>bin</c>,
    /// <c>obj</c> and <c>.git</c> are skipped, native and empty files are reported as
    /// skipped instead of crashing, and a single broken assembly never aborts the run
    /// (unless <see cref="BatchOptions.ContinueOnError"/> is off).
    /// </para>
    /// </summary>
    internal static class BatchDecompiler
    {
        /// <summary>Folder names that never contain interesting output of a build.</summary>
        private static readonly string[] SkippedDirectories = { "bin", "obj", ".git" };

        /// <summary>Default guard for huge folder trees; zero means "no limit".</summary>
        internal const int DefaultMaxAssemblies = 0;

        /// <summary>
        /// Runs a batch. The callback is invoked once per examined assembly, after the
        /// item is complete, so the command line can print a line and the GUI can move a
        /// progress bar. Exceptions thrown by the callback are logged and ignored.
        /// </summary>
        /// <exception cref="ArgumentException">The source folder is missing or the language is unknown.</exception>
        internal static BatchReport Run(BatchOptions options, Action<BatchItem> onItem)
        {
            if (options == null)
            {
                throw new ArgumentNullException("options");
            }
            if (string.IsNullOrEmpty(options.SourceFolder))
            {
                throw new ArgumentException("A source folder is required.", "options");
            }

            string source = Path.GetFullPath(options.SourceFolder);
            if (!Directory.Exists(source))
            {
                throw new DirectoryNotFoundException("Folder not found: " + source);
            }

            string language = ResolveLanguage(options.Language);
            string output = options.OutputFolder;
            if (string.IsNullOrEmpty(output))
            {
                output = Path.Combine(source, "ilxp-batch-" + language);
            }
            output = Path.GetFullPath(output);
            Directory.CreateDirectory(output);

            BatchReport report = new BatchReport
            {
                SourceFolder = source,
                OutputFolder = output,
                Language = language
            };

            Stopwatch total = Stopwatch.StartNew();

            List<string> files = new List<string>();
            CollectCandidates(source, files, options.Recursive);

            // The framework filter runs before the cap so "--max 25 --skip-framework" still
            // yields 25 non-framework assemblies on a machine whose framework folder is huge.
            int frameworkSkipped = 0;
            if (options.SkipFramework)
            {
                frameworkSkipped = RemoveFrameworkAssemblies(files);
                report.NotAttempted += frameworkSkipped;
            }

            int max = options.MaxAssemblies > 0 ? options.MaxAssemblies : DefaultMaxAssemblies;

            Dictionary<string, int> usedNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int attempted = 0;
            for (int i = 0; i < files.Count; i++)
            {
                // The cap counts assemblies that are actually decompiled, not native files
                // that the header sniff rejects: "--max 25" on the framework folder means
                // 25 managed assemblies, not 25 random DLLs of which 20 are native.
                if (max > 0 && attempted >= max)
                {
                    report.NotAttempted += files.Count - i;
                    break;
                }

                string file = files[i];
                BatchItem item = ProcessFile(file, source, output, language, options, usedNames);
                report.Items.Add(item);
                if (!item.Skipped)
                {
                    attempted++;
                }

                if (item.Success)
                {
                    report.Succeeded++;
                }
                else if (item.Skipped)
                {
                    report.Skipped++;
                }
                else
                {
                    report.Failed++;
                }

                if (onItem != null)
                {
                    try
                    {
                        onItem(item);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Batch progress callback failed for '" + file + "'.", ex);
                    }
                }

                if (!item.Success && !item.Skipped && !options.ContinueOnError)
                {
                    break;
                }
            }

            total.Stop();
            report.TotalMilliseconds = total.ElapsedMilliseconds;
            return report;
        }

        /// <summary>
        /// Writes <c>index.md</c> into the output folder: a Markdown table with assembly,
        /// version, type and method counts, size and SHA-256, plus the failure and skip
        /// lists. Silently does nothing when the report has no output folder.
        /// </summary>
        internal static void WriteIndex(BatchReport report, BatchOptions options)
        {
            if (report == null || options == null)
            {
                return;
            }

            string root = report.OutputFolder;
            if (string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(options.OutputFolder))
            {
                root = Path.GetFullPath(options.OutputFolder);
            }
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(root);
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to create the index folder '" + root + "'.", ex);
                return;
            }

            StringBuilder text = new StringBuilder();
            text.AppendLine("# Batch decompile index");
            text.AppendLine();
            text.AppendLine("- source: `" + (report.SourceFolder ?? "?") + "`");
            text.AppendLine("- output: `" + root + "`");
            text.AppendLine("- language: " + (report.Language ?? "?") + ", generated " +
                            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- examined: {0} ({1} ok, {2} failed, {3} skipped), {4} ms",
                report.Items == null ? 0 : report.Items.Count, report.Succeeded, report.Failed,
                report.Skipped, report.TotalMilliseconds));
            if (report.NotAttempted > 0)
            {
                text.AppendLine("- not run: " + report.NotAttempted.ToString(CultureInfo.InvariantCulture) +
                                " (over --max or filtered by --skip-framework)");
            }
            text.AppendLine();

            text.AppendLine("| Assembly | Version | Types | Methods | Size | SHA-256 | Output |");
            text.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");

            if (report.Items != null)
            {
                foreach (BatchItem item in report.Items)
                {
                    if (item == null || !item.Success)
                    {
                        continue;
                    }

                    text.Append("| ").Append(EscapeCell(item.AssemblyName ?? Path.GetFileName(item.SourcePath)))
                        .Append(" | ").Append(EscapeCell(string.IsNullOrEmpty(item.Version) ? "-" : item.Version))
                        .Append(" | ").Append(item.Types.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(item.Methods.ToString(CultureInfo.InvariantCulture))
                        .Append(" | ").Append(EscapeCell(VersionTimeline.FormatSize(item.SizeBytes)))
                        .Append(" | ").Append(EscapeCell(string.IsNullOrEmpty(item.Sha256) ? "-" : item.Sha256))
                        .Append(" | ").Append(EscapeCell(RelativePath(root, item.OutputPath)))
                        .AppendLine(" |");
                }
            }

            AppendItemList(text, report, "Failed", false);
            AppendItemList(text, report, "Skipped", true);

            try
            {
                File.WriteAllText(Path.Combine(root, "index.md"), text.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to write index.md into '" + root + "'.", ex);
            }
        }

        private static void AppendItemList(StringBuilder text, BatchReport report, string heading, bool skipped)
        {
            if (report.Items == null)
            {
                return;
            }

            int count = 0;
            foreach (BatchItem item in report.Items)
            {
                if (item != null && !item.Success && item.Skipped == skipped)
                {
                    count++;
                }
            }
            if (count == 0)
            {
                return;
            }

            text.AppendLine();
            text.AppendLine("## " + heading);
            text.AppendLine();
            foreach (BatchItem item in report.Items)
            {
                if (item == null || item.Success || item.Skipped != skipped)
                {
                    continue;
                }
                text.Append("- `").Append(item.SourcePath).Append("` - ").AppendLine(item.Error ?? "unknown");
            }
        }

        private static string EscapeCell(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "-";
            }
            return value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
        }

        /// <summary>Path of <paramref name="path"/> relative to <paramref name="root"/>, with forward slashes.</summary>
        private static string RelativePath(string root, string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            try
            {
                string full = Path.GetFullPath(path);
                string prefix = Path.GetFullPath(root);
                if (!prefix.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                {
                    prefix += Path.DirectorySeparatorChar;
                }
                if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return full.Substring(prefix.Length).Replace('\\', '/');
                }
                return full.Replace('\\', '/');
            }
            catch (Exception)
            {
                return path.Replace('\\', '/');
            }
        }

        /// <summary>Decompiles one file and never throws: every failure becomes an item.</summary>
        private static BatchItem ProcessFile(string path, string sourceRoot, string outputRoot,
            string language, BatchOptions options, Dictionary<string, int> usedNames)
        {
            BatchItem item = new BatchItem
            {
                SourcePath = path,
                AssemblyName = Path.GetFileNameWithoutExtension(path)
            };

            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                item.SizeBytes = ReadSize(path);

                string reason;
                if (!LooksManaged(path, out reason))
                {
                    item.Skipped = true;
                    item.Error = reason;
                    return item;
                }

                item.Sha256 = ComputeSha256(path);

                LoadedAssembly loaded = AssemblyLoader.Load(path);
                AssemblyDefinition assembly = loaded.Assembly;
                if (assembly.Name != null)
                {
                    item.AssemblyName = assembly.Name.Name;
                    item.Version = assembly.Name.Version == null
                        ? string.Empty
                        : assembly.Name.Version.ToString();
                }

                string folderName = UniqueName(
                    ProjectExporter.SanitizeFileName(item.AssemblyName), usedNames);

                string targetDirectory = options.PerAssemblyFolder
                    ? Path.Combine(outputRoot, folderName)
                    : outputRoot;
                Directory.CreateDirectory(targetDirectory);

                bool projectExport = options.ProjectExport && (language == "cs" || language == "vb");
                if (projectExport)
                {
                    AssemblyItem assemblyItem = new AssemblyItem(path, assembly);
                    ProjectExportResult result = ProjectExporter.Export(assemblyItem, targetDirectory,
                        language, options.Bodies, null);
                    item.OutputPath = result.ProjectPath;
                    item.Types = result.Types;
                    item.Methods = CountMethods(assembly);
                }
                else if (language == "il")
                {
                    // The managed disassembler emits ILAsm-compatible text, so the result can
                    // be fed straight back to --ilasm. It always contains the method bodies.
                    string il = ManagedIlDisassembler.Disassemble(assembly, false);
                    string file = Path.Combine(targetDirectory, folderName + ".il");
                    File.WriteAllText(file, il, new UTF8Encoding(false));
                    item.OutputPath = file;
                    CountMembers(assembly, out item.Types, out item.Methods);
                }
                else
                {
                    string file = Path.Combine(targetDirectory,
                        folderName + ProjectExporter.Extension(language));
                    WriteSourceFile(assembly, file, language, options.Bodies, out item.Types, out item.Methods);
                    item.OutputPath = file;
                }

                item.Success = true;
            }
            catch (Exception ex)
            {
                item.Success = false;
                item.Error = OneLine(ex.Message);
                Log.Warn("Batch: unable to decompile '" + path + "'.", ex);
            }
            finally
            {
                watch.Stop();
                item.Milliseconds = watch.ElapsedMilliseconds;
            }

            return item;
        }

        /// <summary>
        /// Writes one C#/VB file containing every top-level type of the assembly, wrapped
        /// in its namespace. Mirrors the layout of <see cref="ProjectExporter"/> without
        /// the per-type files and the project scaffolding.
        /// </summary>
        private static void WriteSourceFile(AssemblyDefinition assembly, string path, string language,
            bool bodies, out int types, out int methods)
        {
            LanguageWriter writer = ProjectExporter.CreateWriter(language);
            writer.EmitBodies = bodies;
            try
            {
                writer.Runtime = RuntimeProfile.Detect(assembly);
            }
            catch (Exception ex)
            {
                Log.Verbose("Batch: unable to detect the runtime of '" + assembly.Name + "': " + ex.Message);
            }

            string comment = language == "vb" ? "' " : "// ";
            StringBuilder text = new StringBuilder();
            text.Append(comment).AppendLine("Decompiled by ILXP from " + assembly.Name.FullName + ".");
            text.Append(comment).AppendLine("One file per assembly; a starting point for reading, not a clean rebuild.");
            text.AppendLine();

            types = 0;
            methods = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    if (type.Name == "<Module>" || LanguageWriter.IsCompilerGeneratedName(type.Name))
                    {
                        continue;
                    }

                    string body;
                    try
                    {
                        body = writer.StripMarkup(writer.WriteType(type));
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Batch: unable to render type '" + type.FullName + "'.", ex);
                        continue;
                    }

                    AppendType(text, type.Namespace, body, language);
                    text.AppendLine();
                    types++;
                    methods += type.Methods.Count;
                }
            }

            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
        }

        private static void AppendType(StringBuilder text, string namespaceName, string typeText, string language)
        {
            const string indent = "    ";
            if (string.IsNullOrEmpty(namespaceName))
            {
                foreach (string line in typeText.TrimEnd().Split('\n'))
                {
                    AppendIndented(text, line, string.Empty);
                }
                return;
            }

            if (language == "vb")
            {
                text.Append("Namespace ").AppendLine(namespaceName);
                foreach (string line in typeText.TrimEnd().Split('\n'))
                {
                    AppendIndented(text, line, indent);
                }
                text.AppendLine("End Namespace");
                return;
            }

            text.Append("namespace ").AppendLine(namespaceName);
            text.AppendLine("{");
            foreach (string line in typeText.TrimEnd().Split('\n'))
            {
                AppendIndented(text, line, indent);
            }
            text.AppendLine("}");
        }

        /// <summary>
        /// Indents one generated line and puts an opening brace on its own line, matching
        /// <see cref="ProjectExporter"/>'s source layout.
        /// </summary>
        private static void AppendIndented(StringBuilder text, string line, string indent)
        {
            string trimmed = line.TrimEnd('\r', ' ', '\t');

            if (trimmed.Length > 1 && trimmed[trimmed.Length - 1] == '{')
            {
                string head = trimmed.Substring(0, trimmed.Length - 1).TrimEnd();
                if (head.Length > 0)
                {
                    text.Append(indent).AppendLine(head);
                    text.Append(indent).AppendLine("{");
                    return;
                }
            }

            if (trimmed.Length == 0)
            {
                text.AppendLine();
                return;
            }

            text.Append(indent).AppendLine(trimmed);
        }

        private static string OneLine(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return "unknown error";
            }
            return message.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static long ReadSize(string path)
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static int CountMethods(AssemblyDefinition assembly)
        {
            int types;
            int methods;
            CountMembers(assembly, out types, out methods);
            return methods;
        }

        private static void CountMembers(AssemblyDefinition assembly, out int types, out int methods)
        {
            types = 0;
            methods = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    if (type.Name == "<Module>")
                    {
                        continue;
                    }
                    types++;
                    methods += type.Methods.Count;
                }
            }
        }

        /// <summary>
        /// Registers an output name. Duplicate assembly names (for example
        /// <c>lib\System.dll</c> and <c>tools\System.dll</c>) get <c>_2</c>, <c>_3</c>, ...
        /// so no folder is ever overwritten inside one run.
        /// </summary>
        private static string UniqueName(string baseName, Dictionary<string, int> used)
        {
            int count;
            if (!used.TryGetValue(baseName, out count))
            {
                used[baseName] = 1;
                return baseName;
            }

            int next = count + 1;
            string candidate = baseName + "_" + next.ToString(CultureInfo.InvariantCulture);
            while (used.ContainsKey(candidate))
            {
                next++;
                candidate = baseName + "_" + next.ToString(CultureInfo.InvariantCulture);
            }

            used[baseName] = next;
            used[candidate] = 1;
            return candidate;
        }

        /// <summary>Validates a language id and returns its canonical form ("il", "cs", "vb").</summary>
        internal static string ResolveLanguage(string language)
        {
            string value = string.IsNullOrEmpty(language) ? "il" : language.Trim().ToLowerInvariant();
            switch (value)
            {
                case "il":
                case "ildasm":
                    return "il";
                case "cs":
                case "c#":
                case "csharp":
                    return "cs";
                case "vb":
                case "vb.net":
                case "vbnet":
                case "visualbasic":
                    return "vb";
                default:
                    throw new ArgumentException("Unsupported batch language '" + language + "'.");
            }
        }

        /// <summary>Removes framework assemblies from the candidate list; returns how many were removed.</summary>
        private static int RemoveFrameworkAssemblies(List<string> files)
        {
            int removed = 0;
            for (int i = files.Count - 1; i >= 0; i--)
            {
                string name = Path.GetFileNameWithoutExtension(files[i]);
                if (name == null)
                {
                    continue;
                }

                if (string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase))
                {
                    files.RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        /// <summary>
        /// Walks the tree iteratively. Reparse points (junctions) are not followed, and
        /// <c>bin</c>, <c>obj</c> and <c>.git</c> are pruned, so a build output folder
        /// cannot turn the batch into a duplicate factory.
        /// </summary>
        private static void CollectCandidates(string folder, List<string> files, bool recursive)
        {
            Stack<string> pending = new Stack<string>();
            pending.Push(folder);

            while (pending.Count > 0)
            {
                string current = pending.Pop();

                string[] entries;
                try
                {
                    entries = Directory.GetFiles(current);
                }
                catch (Exception)
                {
                    entries = new string[0]; // unreadable directory
                }

                foreach (string file in entries)
                {
                    string extension = Path.GetExtension(file);
                    if (string.Equals(extension, ".dll", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        files.Add(file);
                    }
                }

                if (!recursive)
                {
                    continue;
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
                    if (IsSkippedDirectory(directory))
                    {
                        continue;
                    }

                    try
                    {
                        System.IO.FileAttributes attributes = System.IO.File.GetAttributes(directory);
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

            // Deterministic order regardless of the file system enumeration order, so the
            // _2/_3 suffixes are stable between runs.
            files.Sort(StringComparer.OrdinalIgnoreCase);
        }

        private static bool IsSkippedDirectory(string path)
        {
            string name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            foreach (string skipped in SkippedDirectories)
            {
                if (string.Equals(name, skipped, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Cheap header sniff: does the file claim to be a managed PE? Native images and
        /// empty files are rejected here so they are reported as skipped, while a truncated
        /// managed image still gets a real load attempt (and a real error message).
        /// </summary>
        private static bool LooksManaged(string path, out string reason)
        {
            reason = null;
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length < 0x40)
                    {
                        reason = "not a PE file (file is too small)";
                        return false;
                    }

                    byte[] dos = new byte[0x40];
                    if (!ReadExactly(stream, dos, 0x40))
                    {
                        reason = "not a PE file (truncated DOS header)";
                        return false;
                    }
                    if (dos[0] != (byte)'M' || dos[1] != (byte)'Z')
                    {
                        reason = "not a PE file (no MZ header)";
                        return false;
                    }

                    int peOffset = BitConverter.ToInt32(dos, 0x3C);
                    if (peOffset <= 0 || peOffset > stream.Length - 0x18)
                    {
                        reason = "not a PE file (bad PE offset)";
                        return false;
                    }

                    stream.Position = peOffset;
                    byte[] pe = new byte[0x120];
                    int read = ReadUpTo(stream, pe, pe.Length);
                    if (read < 0x18)
                    {
                        reason = "not a PE file (truncated PE header)";
                        return false;
                    }
                    if (pe[0] != (byte)'P' || pe[1] != (byte)'E' || pe[2] != 0 || pe[3] != 0)
                    {
                        reason = "not a PE file (no PE signature)";
                        return false;
                    }

                    ushort magic = BitConverter.ToUInt16(pe, 0x18);
                    int numberOfRvaOffset;
                    int dataDirectoryOffset;
                    if (magic == 0x10B)
                    {
                        numberOfRvaOffset = 0x18 + 92;
                        dataDirectoryOffset = 0x18 + 96;
                    }
                    else if (magic == 0x20B)
                    {
                        numberOfRvaOffset = 0x18 + 108;
                        dataDirectoryOffset = 0x18 + 112;
                    }
                    else
                    {
                        reason = "not a PE file (unknown optional header)";
                        return false;
                    }

                    if (read < numberOfRvaOffset + 4)
                    {
                        reason = "not a PE file (truncated optional header)";
                        return false;
                    }

                    uint numberOfRva = BitConverter.ToUInt32(pe, numberOfRvaOffset);
                    if (numberOfRva <= 14)
                    {
                        reason = "native image (no CLR data directory)";
                        return false;
                    }

                    int clrOffset = dataDirectoryOffset + 14 * 8;
                    if (read < clrOffset + 8)
                    {
                        reason = "native image (no CLR data directory)";
                        return false;
                    }

                    uint clrRva = BitConverter.ToUInt32(pe, clrOffset);
                    if (clrRva == 0)
                    {
                        reason = "native image (no CLR header)";
                        return false;
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                reason = "cannot read the file: " + OneLine(ex.Message);
                return false;
            }
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int count)
        {
            return ReadUpTo(stream, buffer, count) == count;
        }

        private static int ReadUpTo(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int read = stream.Read(buffer, total, count - total);
                if (read <= 0)
                {
                    break;
                }
                total += read;
            }
            return total;
        }

        private static string ComputeSha256(string path)
        {
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    using (SHA256 sha = SHA256.Create())
                    {
                        byte[] hash = sha.ComputeHash(stream);
                        StringBuilder text = new StringBuilder(hash.Length * 2);
                        foreach (byte value in hash)
                        {
                            text.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                        }
                        return text.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Verbose("Batch: unable to hash '" + path + "': " + ex.Message);
                return null;
            }
        }
    }
}
