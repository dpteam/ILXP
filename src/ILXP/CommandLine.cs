using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;
using ILXP.Deobfuscation;
using ILXP.Interop;
using ILXP.Music;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace ILXP
{
    /// <summary>
    /// Non-interactive command line mode. It is intentionally small but complete
    /// enough to batch-process assemblies (useful for testing and for damaged files
    /// that the GUI cannot easily inspect).
    /// </summary>
    internal static class CommandLine
    {
        public static int Run(string[] args)
        {
            Options options;
            try
            {
                options = Options.Parse(args);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                Console.Error.WriteLine();
                PrintUsage();
                return 2;
            }

            if (options.Help || options.Command == null)
            {
                PrintUsage();
                return options.Help ? 0 : 2;
            }

            try
            {
                switch (options.Command)
                {
                    case "version":
                        Console.WriteLine(AppInfo.Title);
                        return 0;
                    case "list":
                        return ListTypes(options.Input);
                    case "decompile":
                        return Decompile(options);
                    case "project":
                        return ProjectCommand(options);
                    case "resources":
                        return ExtractResources(options.Input, options.Output);
                    case "ildasm":
                        return DisassembleIl(options);
                    case "ilasm":
                        return AssembleIl(options);
                    case "disasm-x86":
                        return DisassembleX86(options);
                    case "clean":
                        return Clean(options);
                    case "tree":
                        return DumpTree(options);
                    case "accuracy":
                        return MeasureAccuracy(options);
                    case "verify":
                        return Verify(options);
                    case "search":
                        return SearchCommand(options);
                    case "expand":
                        return ExpandCommand(options);
                    case "ilmap":
                        return IlMapCommand(options);
                    case "ilsearch":
                        return IlSearchCommand(options);
                    case "explain":
                        return ExplainCommand(options);
                    case "import-settings":
                        return ImportSettingsCommand(options);
                    case "export-settings":
                        return ExportSettingsCommand(options);
                    case "import-settings-file":
                        return ImportSettingsFileCommand(options);
                    case "gen-fixture":
                        return GenerateFixture(options);
                    case "batch":
                        return BatchCommand(options);
                    case "deps":
                        return DependencyCommand(options);
                    case "health":
                        return HealthCommand(options);
                    case "hex":
                        return HexCommand(options);
                    case "pe-structure":
                        return PeStructureCommand(options);
                    case "diff":
                        return DiffCommand(options);
                    case "catalog":
                        return CatalogCommand(options);
                    case "catalog-search":
                        return CatalogSearchCommand(options);
                    case "timeline":
                        return TimelineCommand(options);
                    case "bodydiff":
                        return BodyDiffCommand(options);
                    case "bundle":
                        return BundleCommand(options);
                    case "fixpoint":
                        return FixpointCommand(options);
                    case "callgraph":
                        return CallGraphCommand(options);
                    case "ilverify":
                        return IlVerifyCommand(options);
                    case "headless":
                        return HeadlessShell.Run(Console.In, Console.Out);
                    case "music":
                        return MusicCommand(options);
                    case "screenshot":
                        return Screenshot(options);
                    case "render-water":
                        return RenderWater(options);
                    case "ui-selfcheck":
                        return UiSelfCheck(options);
                    default:
                        Console.Error.WriteLine("error: unknown command '" + options.Command + "'");
                        return 2;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Command line operation failed.", ex);
                Console.Error.WriteLine("error: " + ex.Message);
                return 1;
            }
        }

        private static int ListTypes(string path)
        {
            AssemblyDefinition assembly = ReadAssembly(path);
            foreach (ModuleDefinition module in assembly.Modules)
            {
                Console.WriteLine("module " + module.Name);
                foreach (TypeDefinition type in module.Types)
                {
                    Console.WriteLine("  " + type.FullName);
                }
            }
            return 0;
        }

        /// <summary>Exports a decompiled assembly as a project that opens in Visual Studio.</summary>
        private static int ProjectCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            AssemblyItem item = new AssemblyItem(Path.GetFullPath(options.Input), assembly);

            string outputDirectory = options.Output;
            if (string.IsNullOrEmpty(outputDirectory))
            {
                outputDirectory = Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(options.Input)) ?? ".",
                    Path.GetFileNameWithoutExtension(options.Input) + ".project");
            }

            OutputDialect dialect = OutputDialect.FromId(options.Dialect);

            // A project file only exists for a managed language, so "il" (the CLI default for
            // --decompile) falls back to C# here.
            string language = options.Language;
            if (string.IsNullOrEmpty(language) || language == "il")
            {
                language = "cs";
            }

            ProjectExportResult result = ProjectExporter.Export(item, outputDirectory, language,
                !options.NoBodies, dialect);

            Console.WriteLine("project  : " + result.ProjectPath);
            Console.WriteLine("folder   : " + Path.GetFullPath(result.OutputDirectory));
            Console.WriteLine("contents : " + result.Summary());

            foreach (string warning in result.Warnings)
            {
                Log.Warn(warning);
            }
            if (result.Warnings.Count > 0)
            {
                Console.WriteLine("warnings : " + result.Warnings.Count.ToString(CultureInfo.InvariantCulture) +
                                  " (see README.md in the export)");
            }

            return 0;
        }

        private static int Decompile(Options options)
        {
            LanguageWriter writer;
            switch (options.Language)
            {
                case "il":
                    writer = new IlWriter();
                    break;
                case "cs":
                case "csharp":
                    writer = new CSharpWriter();
                    break;
                case "vb":
                    writer = new VbWriter();
                    break;
                default:
                    Console.Error.WriteLine("error: unsupported language '" + options.Language + "'");
                    return 2;
            }

            OutputDialect dialect = OutputDialect.FromId(options.Dialect);
            if (dialect != null)
            {
                writer.Dialect = dialect;
            }
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            {
                string outputDirectory = options.Output;
                if (string.IsNullOrEmpty(outputDirectory))
                {
                    outputDirectory = Path.Combine(
                        Path.GetDirectoryName(Path.GetFullPath(options.Input)) ?? ".",
                        Path.GetFileNameWithoutExtension(options.Input) + "." + options.Language);
                }
                Directory.CreateDirectory(outputDirectory);

                StringBuilder manifest = new StringBuilder();
                manifest.AppendLine("assembly: " + assembly.Name.FullName);
                manifest.AppendLine("file: " + Path.GetFullPath(options.Input));
                manifest.AppendLine("language: " + writer);
                manifest.AppendLine();

                int count = 0;
                int bodyFailures = 0;
                foreach (ModuleDefinition module in assembly.Modules)
                {
                    foreach (TypeDefinition type in module.Types)
                    {
                        string text = writer.StripMarkup(writer.WriteType(type));
                        if (options.Bodies)
                        {
                            StringBuilder withBodies = new StringBuilder(text);
                            foreach (MethodDefinition method in type.Methods)
                            {
                                if (!method.HasBody || LanguageWriter.IsCompilerGeneratedName(method.Name))
                                {
                                    continue;
                                }
                                try
                                {
                                    withBodies.AppendLine(writer.StripMarkup(writer.WriteMethod(method)));
                                }
                                catch (Exception ex)
                                {
                                    bodyFailures++;
                                    Log.Warn("Unable to render body of '" + type.FullName + "::" + method.Name + "'.", ex);
                                }
                            }
                            text = withBodies.ToString();
                        }

                        string fileName = SanitizeFileName(type.FullName) + "." + options.Language;
                        string header = writer.Dialect == null
                            ? string.Empty
                            : (options.Language == "vb" ? "' " : "// ") + "Dialect: " + writer.Dialect.DisplayName +
                              " (" + writer.Dialect.Toolchain + ")" + Environment.NewLine;
                        File.WriteAllText(Path.Combine(outputDirectory, fileName), header + text, Encoding.UTF8);
                        manifest.AppendLine(fileName);
                        count++;
                    }
                }

                File.WriteAllText(Path.Combine(outputDirectory, "manifest.txt"), manifest.ToString(), Encoding.UTF8);
                Console.WriteLine("decompiled " + count.ToString(CultureInfo.InvariantCulture) + " types into " + outputDirectory);
                if (bodyFailures > 0)
                {
                    Console.WriteLine("method bodies that could not be rendered: " + bodyFailures.ToString(CultureInfo.InvariantCulture));
                    Log.Warn("Decompile finished with " + bodyFailures + " method body failure(s).");
                }
            }
            return 0;
        }

        private static int ExtractResources(string path, string output)
        {
            if (string.IsNullOrEmpty(output))
            {
                Console.Error.WriteLine("error: --output is required for the resources command");
                return 2;
            }
            Directory.CreateDirectory(output);

            AssemblyDefinition assembly = ReadAssembly(path);
            {
                int count = 0;
                foreach (Resource resource in assembly.MainModule.Resources)
                {
                    EmbeddedResource embedded = resource as EmbeddedResource;
                    if (embedded == null)
                    {
                        continue;
                    }

                    byte[] data = embedded.GetResourceData();
                    string target = Path.Combine(output, SanitizeFileName(resource.Name));
                    File.WriteAllBytes(target, data);
                    Console.WriteLine(resource.Name + " -> " + target);
                    count++;
                }
                Console.WriteLine("extracted " + count.ToString(CultureInfo.InvariantCulture) + " resources");
            }
            return 0;
        }

        private static AssemblyDefinition ReadAssembly(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                throw new ArgumentException("--input is required");
            }
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("file not found", path);
            }

            LoadedAssembly loaded = AssemblyLoader.Load(path);
            AssemblyDefinition assembly = loaded.Assembly;
            if (loaded.CarvedFromBlob)
            {
                Console.WriteLine("carved PE image from " + path + " at offset 0x" + loaded.BlobOffset.ToString("x"));
            }
            else
            {
                // Symbols are optional: a missing, portable or damaged PDB must never
                // prevent the assembly itself from being read.
                try
                {
                    string pdb = Path.ChangeExtension(path, ".pdb");
                    if (File.Exists(pdb))
                    {
                        Mono.Cecil.Pdb.PdbReaderProvider provider = new Mono.Cecil.Pdb.PdbReaderProvider();
                        assembly.MainModule.ReadSymbols(provider.GetSymbolReader(assembly.MainModule, pdb));
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("Unable to read symbols for '" + path + "'.", ex);
                }
            }

            return assembly;
        }

        private static int DisassembleIl(Options options)
        {
            if (options.UseNativeTools)
            {
                string text = IlTools.Disassemble(options.Input, options.Output, options.KeepBytes);
                if (string.IsNullOrEmpty(options.Output))
                {
                    Console.Write(text);
                }
                else
                {
                    Console.WriteLine("IL written to " + options.Output);
                }
                return 0;
            }

            // Default: the managed disassembler, which needs no external executable.
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            string il = ManagedIlDisassembler.Disassemble(assembly, options.KeepBytes);
            if (string.IsNullOrEmpty(options.Output))
            {
                Console.Write(il);
            }
            else
            {
                File.WriteAllText(options.Output, il, new UTF8Encoding(false));
                Console.WriteLine("IL written to " + options.Output);
            }
            return 0;
        }

        private static int AssembleIl(Options options)
        {
            string output = options.Output;
            if (string.IsNullOrEmpty(output))
            {
                output = Path.ChangeExtension(options.Input, options.IsDll ? ".dll" : ".exe");
            }

            if (options.UseNativeTools)
            {
                IlTools.Assemble(options.Input, output, options.IsDll, options.Is64Bit, options.Is32Bit);
            }
            else
            {
                ManagedIlAssembler.AssembleFile(options.Input, output, options.IsDll);
                if (ManagedIlAssembler.LastWarnings != null)
                {
                    foreach (string warning in ManagedIlAssembler.LastWarnings)
                    {
                        Console.Error.WriteLine("warning: " + warning);
                    }
                }
            }

            Console.WriteLine("assembly written to " + output);
            return 0;
        }

        private static int Screenshot(Options options)
        {
            if (string.IsNullOrEmpty(options.Output))
            {
                Console.Error.WriteLine("error: --output <file.png> is required");
                return 2;
            }

            using (Form form = CreateWindowForCapture(options))
            {
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(0, 0);
                form.Show();
                for (int i = 0; i < 40; i++)
                {
                    Application.DoEvents();
                    System.Threading.Thread.Sleep(40);
                }

                AboutForm about = form as AboutForm;
                if (about != null)
                {
                    about.SimulateWaterForCapture();
                    for (int i = 0; i < 10; i++)
                    {
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(30);
                    }
                }

                MainForm main = form as MainForm;
                if (main != null && !string.IsNullOrEmpty(options.Input))
                {
                    main.LoadForCapture(options.Input, options.Select);
                    if (options.TreeDepth != 0)
                    {
                        main.ExpandForCapture(options.TreeDepth);
                        // Expanding reorders the visible nodes; bring the selection back.
                        main.LoadForCapture(options.Input, options.Select);
                    }
                    // The preview decompiles in the background; wait for it so the capture
                    // shows the code and not the "Decompiling..." bar.
                    main.WaitForPreview(10000);
                    for (int i = 0; i < 25; i++)
                    {
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(40);
                    }
                }

                using (Bitmap bitmap = new Bitmap(form.Width, form.Height))
                {
                    form.DrawToBitmap(bitmap, new Rectangle(0, 0, form.Width, form.Height));
                    bitmap.Save(options.Output, System.Drawing.Imaging.ImageFormat.Png);
                }
                form.Close();
            }

            Console.WriteLine("screenshot written to " + options.Output);
            return 0;
        }

        /// <summary>
        /// Diagnostic: drives the code preview on a hidden MainForm and reports whether the
        /// background decompilation and its Cancel button behave. Used by the test suite, so the
        /// preview path is covered without a real user session.
        /// </summary>
        private static int UiSelfCheck(Options options)
        {
            if (string.IsNullOrEmpty(options.Input))
            {
                Console.Error.WriteLine("error: --ui-selfcheck <assembly>");
                return 2;
            }

            int failures = 0;
            using (MainForm form = new MainForm())
            {
                form.SuppressStartupDialogs = true;
                form.Show();

                if (!form.LoadForCapture(options.Input, null))
                {
                    Console.WriteLine("FAIL  assembly did not load");
                    return 1;
                }

                // 1. A type preview is decompiled in the background and then shown.
                string first = form.SelectForCheck("ILXP.StatementDecompiler");
                Application.DoEvents();
                if (!form.WaitForPreview(20000))
                {
                    Console.WriteLine("FAIL  preview did not finish");
                    failures++;
                }

                string previewed = form.CurrentPreviewText();
                if (string.IsNullOrEmpty(previewed) || previewed == first)
                {
                    Console.WriteLine("FAIL  preview produced no new text");
                    failures++;
                }
                else
                {
                    Console.WriteLine("ok    preview rendered " + previewed.Length + " chars");
                }

                // 2. Cancel while a preview is still running restores the previous document.
                string beforeCancel = form.SelectForCheck("ILXP.StatementDecompiler");
                form.CancelPreviewForCheck();
                string restored = form.CurrentPreviewText();
                if (restored != beforeCancel)
                {
                    Console.WriteLine("FAIL  cancel did not restore the previous view");
                    failures++;
                }
                else
                {
                    Console.WriteLine("ok    cancel restored the previous view");
                }

                // 3. A reference node shows code and metadata in one place: expanding it must
                //    list namespaces directly, not a file node plus a module node.
                string referenceCheck = form.CheckReferenceNodeShape();
                if (referenceCheck != null)
                {
                    Console.WriteLine("FAIL  " + referenceCheck);
                    failures++;
                }
                else
                {
                    Console.WriteLine("ok    reference node exposes namespaces directly");
                }

                // 4. Closing (Del) removes the assembly node.
                string closeCheck = form.CheckCloseForCheck();
                if (closeCheck != null)
                {
                    Console.WriteLine("FAIL  " + closeCheck);
                    failures++;
                }
                else
                {
                    Console.WriteLine("ok    closing removes the assembly node");
                }

                form.Close();
            }

            Console.WriteLine(failures == 0 ? "ui selfcheck passed" : "ui selfcheck failed");
            return failures == 0 ? 0 : 1;
        }

        private static int RenderWater(Options options)
        {
            if (string.IsNullOrEmpty(options.Output))
            {
                Console.Error.WriteLine("error: --output <file.png> is required");
                return 2;
            }

            int width = options.Width > 0 ? options.Width : 540;
            int height = options.Height > 0 ? options.Height : 150;

            using (UI.WaterLogo water = new UI.WaterLogo())
            {
                water.Size = new Size(width, height);
                water.Image = AppResources.CompanyLogo;
                water.AddDrop(width / 3, height / 2, 30);
                water.AddDrop(width * 2 / 3, height / 3, 22);
                water.AddDrop(width / 2, height * 2 / 3, 26);
                water.Advance(options.Frames > 0 ? options.Frames : 14);

                using (Bitmap bitmap = new Bitmap(width, height))
                {
                    water.DrawToBitmap(bitmap, new Rectangle(0, 0, width, height));
                    bitmap.Save(options.Output, System.Drawing.Imaging.ImageFormat.Png);
                }
            }

            Console.WriteLine("water rendered to " + options.Output);
            return 0;
        }

        private static Form CreateWindowForCapture(Options options)
        {
            string window = options.Window;
            if (string.Equals(window, "main", StringComparison.OrdinalIgnoreCase))
            {
                MainForm main = new MainForm();
                main.SuppressStartupDialogs = true;
                return main;
            }

            if (string.Equals(window, "quickopen", StringComparison.OrdinalIgnoreCase))
            {
                List<UI.QuickOpenForm.Entry> index = new List<UI.QuickOpenForm.Entry>();
                if (!string.IsNullOrEmpty(options.Input))
                {
                    index.AddRange(QuickOpenIndex.Build(AssemblyLoader.Load(options.Input).Assembly));
                }
                return new UI.QuickOpenForm(index, options.Query ?? string.Empty);
            }

            if (string.Equals(window, "ilsearch", StringComparison.OrdinalIgnoreCase))
            {
                List<AssemblyDefinition> assemblies = new List<AssemblyDefinition>();
                if (!string.IsNullOrEmpty(options.Input))
                {
                    assemblies.Add(AssemblyLoader.Load(options.Input).Assembly);
                }

                string query = options.Query ?? "ldstr";
                return new UI.IlSearchForm(
                    delegate(string pattern, IlSearch.Options searchOptions)
                    {
                        List<IlMatch> results = new List<IlMatch>();
                        foreach (AssemblyDefinition assembly in assemblies)
                        {
                            results.AddRange(IlSearch.Search(assembly, pattern, searchOptions));
                        }
                        return results;
                    },
                    null,
                    query);
            }

            if (string.Equals(window, "timeline", StringComparison.OrdinalIgnoreCase))
            {
                TimelineForm timeline = new TimelineForm(
                    string.IsNullOrEmpty(options.Input) ? Environment.CurrentDirectory : options.Input,
                    options.Name ?? options.Query);
                timeline.LoadSynchronously();
                return timeline;
            }

            if (string.Equals(window, "explain", StringComparison.OrdinalIgnoreCase))
            {
                MethodExplanation explanation = null;
                if (!string.IsNullOrEmpty(options.Input) && !string.IsNullOrEmpty(options.Select))
                {
                    try
                    {
                        AssemblyDefinition assembly = AssemblyLoader.Load(options.Input).Assembly;
                        explanation = MethodExplainer.Explain(assembly, options.Select, options.Query);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("Unable to prepare the method explanation for the capture.", ex);
                    }
                }

                return new UI.ExplainForm(explanation);
            }

            if (string.Equals(window, "clean", StringComparison.OrdinalIgnoreCase))
            {
                UI.CleanAssemblyForm clean = new UI.CleanAssemblyForm(
                    options.Input, DeobfuscationPipeline.CreateDefault());
                if (!string.IsNullOrEmpty(options.Select))
                {
                    clean.SelectPassesForCheck(options.Select.Split(','));
                }
                // Fill the report so the capture shows a real dry run, not the empty box.
                clean.RunDryForCapture();
                return clean;
            }

            if (string.Equals(window, "batch", StringComparison.OrdinalIgnoreCase))
            {
                UI.BatchForm batch = new UI.BatchForm();
                batch.SourceFolder = string.IsNullOrEmpty(options.Input)
                    ? Environment.CurrentDirectory
                    : options.Input;
                return batch;
            }

            if (string.Equals(window, "deps", StringComparison.OrdinalIgnoreCase))
            {
                string target = options.Input;
                if (string.IsNullOrEmpty(target))
                {
                    target = Application.ExecutablePath;
                }

                DependencyGraph graph;
                try
                {
                    graph = DependencyMap.Build(target,
                        options.Depth > 0 ? options.Depth : DependencyMap.DefaultMaxDepth,
                        DependencyMap.DefaultMaxNodes);
                }
                catch (Exception ex)
                {
                    Log.Warn("Unable to build the dependency map for the screenshot.", ex);
                    graph = new DependencyGraph();
                    graph.Source = target;
                }
                return new DependencyMapForm(graph);
            }

            if (string.Equals(window, "catalog", StringComparison.OrdinalIgnoreCase))
            {
                // The capture uses a throw-away catalog file: a screenshot must never
                // overwrite the user's real index.
                string capturePath = Path.Combine(Path.GetTempPath(), "ilxp-catalog-capture.tsv");
                AssemblyCatalog catalog = new AssemblyCatalog(capturePath);
                CatalogForm catalogForm = new CatalogForm(catalog);
                catalogForm.ScanForCapture(string.IsNullOrEmpty(options.Input)
                    ? Environment.CurrentDirectory
                    : options.Input);

                // The row count is printed so a test can compare it with the scan result
                // without reaching into the window internals. --query applies the live
                // filter, which exercises the same path the search box uses.
                Console.WriteLine("catalog rows : " + catalogForm.VisibleRowCount);
                if (!string.IsNullOrEmpty(options.Query))
                {
                    catalogForm.SearchForCapture(options.Query);
                    Console.WriteLine("catalog filtered rows : " + catalogForm.VisibleRowCount);
                }
                return catalogForm;
            }

            if (string.Equals(window, "settings", StringComparison.OrdinalIgnoreCase))
            {
                return new UI.SettingsForm();
            }

            if (string.Equals(window, "hex", StringComparison.OrdinalIgnoreCase))
            {
                string path = string.IsNullOrEmpty(options.Input) ? Application.ExecutablePath : options.Input;
                UI.HexViewForm hexViewer = new UI.HexViewForm(HexDocument.Open(path));
                hexViewer.GoToOffsetForCapture(options.Offset > 0 ? options.Offset : 0x80);
                return hexViewer;
            }

            return new AboutForm();
        }
        private static int MusicCommand(Options options)
        {
            string input = options.Input;
            if (string.IsNullOrEmpty(input) || !File.Exists(input))
            {
                Console.Error.WriteLine("error: input file not found");
                return 2;
            }

            bool isMidi = input.EndsWith(".mid", StringComparison.OrdinalIgnoreCase) ||
                          input.EndsWith(".midi", StringComparison.OrdinalIgnoreCase);

            MidiSequence sequence;
            if (isMidi)
            {
                sequence = MidiReader.Read(input);
            }
            else
            {
                sequence = MidiTextFormat.Parse(File.ReadAllText(input));
            }

            Console.WriteLine("format      : " + sequence.Format);
            Console.WriteLine("tracks      : " + sequence.Tracks.Count);
            Console.WriteLine("ticks/qn    : " + sequence.TicksPerQuarterNote);
            Console.WriteLine("tempo       : " + sequence.MicrosecondsPerQuarter + " us/qn");
            Console.WriteLine("notes       : " + sequence.NoteCount);
            Console.WriteLine("duration    : " + TimeSpan.FromSeconds(sequence.Duration));

            string output = options.Output;
            if (!string.IsNullOrEmpty(output))
            {
                string extension = Path.GetExtension(output).ToLowerInvariant();
                if (extension == ".mid" || extension == ".midi")
                {
                    MidiWriter.Write(sequence, output);
                }
                else if (extension == ".wav")
                {
                    Synthesizer.RenderToWav(sequence, options.MusicVolume, output);
                }
                else
                {
                    File.WriteAllText(output, MidiTextFormat.Format(sequence));
                }
                Console.WriteLine("written to  : " + output);
            }
            return 0;
        }

        /// <summary>
        /// Checks that every instruction has an operand matching its opcode and that branch
        /// targets point inside the method body. Useful before writing an assembly back to
        /// disk (and for diagnosing damaged input).
        /// </summary>
        /// <summary>
        /// Quick Open from the command line: prints the best fuzzy matches for a query.
        /// Same index and scoring as the Ctrl+P palette, so it doubles as a test hook.
        /// </summary>
        private static int SearchCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            List<UI.QuickOpenForm.Entry> index = QuickOpenIndex.Build(assembly);

            string query = options.Query ?? string.Empty;
            List<UI.QuickOpenForm.Entry> results = string.IsNullOrEmpty(query)
                ? index.GetRange(0, Math.Min(index.Count, 40))
                : QuickOpenIndex.Search(index, query, 40);

            Console.WriteLine("indexed: " + index.Count + " entries");
            Console.WriteLine("query  : " + (string.IsNullOrEmpty(query) ? "(all)" : query));
            Console.WriteLine();

            foreach (UI.QuickOpenForm.Entry entry in results)
            {
                Console.WriteLine(string.Format("[{0,-9}] {1}", entry.Kind, entry.Display));
                if (options.VerboseOutput)
                {
                    Console.WriteLine("            " + entry.Path);
                }
            }

            Console.WriteLine();
            Console.WriteLine("matches: " + results.Count);
            return results.Count > 0 ? 0 : 1;
        }

        private static int Verify(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            int methods = 0;
            int instructions = 0;
            int badOperands = 0;
            int badTargets = 0;
            List<string> problems = new List<string>();

            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    VerifyType(type, ref methods, ref instructions, ref badOperands, ref badTargets, problems);
                }
            }

            Console.WriteLine("assembly    : " + assembly.Name.FullName);
            Console.WriteLine("methods     : " + methods);
            Console.WriteLine("instructions: " + instructions);
            Console.WriteLine("bad operands: " + badOperands);
            Console.WriteLine("bad targets : " + badTargets);

            if (problems.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("problems:");
                for (int i = 0; i < problems.Count && i < 40; i++)
                {
                    Console.WriteLine("  " + problems[i]);
                }
                if (problems.Count > 40)
                {
                    Console.WriteLine("  ... " + (problems.Count - 40) + " more");
                }
            }

            return badOperands == 0 && badTargets == 0 ? 0 : 1;
        }

        private static void VerifyType(TypeDefinition type, ref int methods, ref int instructions,
            ref int badOperands, ref int badTargets, List<string> problems)
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                {
                    continue;
                }

                methods++;
                HashSet<Instruction> body = new HashSet<Instruction>(method.Body.Instructions);
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    instructions++;
                    OperandType operandType = instruction.OpCode.OperandType;
                    if (operandType != OperandType.InlineNone && instruction.Operand == null)
                    {
                        badOperands++;
                        if (problems.Count < 200)
                        {
                            problems.Add(type.FullName + "::" + method.Name + " IL_" +
                                         instruction.Offset.ToString("x4") + " " + instruction.OpCode.Name + " has a null operand");
                        }
                        continue;
                    }

                    Instruction target = instruction.Operand as Instruction;
                    if (target != null && !body.Contains(target))
                    {
                        badTargets++;
                        if (problems.Count < 200)
                        {
                            problems.Add(type.FullName + "::" + method.Name + " IL_" +
                                         instruction.Offset.ToString("x4") + " branches outside the body");
                        }
                    }

                    Instruction[] targets = instruction.Operand as Instruction[];
                    if (targets != null)
                    {
                        foreach (Instruction item in targets)
                        {
                            if (item == null || !body.Contains(item))
                            {
                                badTargets++;
                                break;
                            }
                        }
                    }
                }
            }

            foreach (TypeDefinition nested in type.NestedTypes)
            {
                VerifyType(nested, ref methods, ref instructions, ref badOperands, ref badTargets, problems);
            }
        }

        /// <summary>
        /// Measures how a depth-limited tree expansion behaves (the same budget and
        /// level-by-level logic as the GUI, without a window). Used by the tests to make
        /// sure "Expand all" can never explode.
        /// </summary>
        private static int ExpandCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            int depth = options.Depth;

            // Simulate the expansion: count nodes that would be created per level.
            int[] perLevel = new int[Math.Max(1, depth + 1)];
            int total = 0;
            long memberNodes = 0;

            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    if (type.Name == "<Module>")
                    {
                        continue;
                    }

                    total++;                        // level 1: type
                    memberNodes += type.Methods.Count + type.Fields.Count +
                                   type.Properties.Count + type.Events.Count;
                }
            }

            long projected = total + memberNodes;
            Console.WriteLine("assembly            : " + assembly.Name.FullName);
            Console.WriteLine("depth               : " + (depth < 0 ? "infinite" : depth.ToString()));
            Console.WriteLine("types (level 1)     : " + total);
            Console.WriteLine("member nodes        : " + memberNodes);
            Console.WriteLine("projected nodes     : " + projected);
            Console.WriteLine("node budget         : 25000");
            Console.WriteLine(projected > 25000
                ? "expansion would stop at the budget"
                : "expansion fits the budget");
            return 0;
        }

        /// <summary>Structural verification of every method body (stack, branches, handlers).</summary>
        private static int IlVerifyCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            VerificationReport report = IlVerifier.Verify(assembly);
            Console.WriteLine("assembly      : " + assembly.Name.FullName);
            Console.Write(report.Format(options.MaxResults > 0 ? options.MaxResults : 20));
            return report.InvalidBodies == 0 ? 0 : 1;
        }

        private static int GenerateFixture(Options options)
        {
            if (string.IsNullOrEmpty(options.Output))
            {
                Console.Error.WriteLine(
                    "error: --gen-fixture <output> [--features <list|All>] [--namespace <ns>] [--seed <n>] [--keep-il]");
                return 2;
            }

            FixtureOptions fixture = new FixtureOptions();
            fixture.AssemblyName = Path.GetFileNameWithoutExtension(options.Output);
            fixture.Namespace = string.IsNullOrEmpty(options.Namespace) ? "Fixture" : options.Namespace;
            fixture.Seed = options.Seed;
            fixture.Features = string.IsNullOrEmpty(options.FeatureList)
                ? FixtureFeatures.All
                : TestAssemblyGenerator.ParseFeatures(options.FeatureList);

            string path = TestAssemblyGenerator.Generate(fixture, options.Output);
            List<string> members = TestAssemblyGenerator.ExpectedMembers(fixture);

            Console.WriteLine("fixture  : " + path);
            Console.WriteLine("features : " + TestAssemblyGenerator.FeaturesText(fixture.Features));
            Console.WriteLine("members  : " + members.Count.ToString(CultureInfo.InvariantCulture));
            Console.WriteLine("manifest : " + TestAssemblyGenerator.ManifestPath(path));

            if (options.VerboseOutput)
            {
                Console.WriteLine("expected members:");
                foreach (string member in members)
                {
                    Console.WriteLine("  " + member);
                }
            }

            if (options.KeepIl)
            {
                string ilPath = Path.ChangeExtension(path, ".il");
                File.WriteAllText(ilPath, TestAssemblyGenerator.GenerateIl(fixture), new UTF8Encoding(false));
                Console.WriteLine("il       : " + ilPath);
            }

            return 0;
        }

        /// <summary>Call graph: fan-in/fan-out, orphans and recursion cycles.</summary>
        private static int CallGraphCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            CallGraphReport report = CallGraph.Build(assembly);
            Console.WriteLine("assembly      : " + assembly.Name.FullName);
            Console.Write(CallGraph.Format(report, options.MaxResults > 0 ? options.MaxResults : 10));
            return 0;
        }

        /// <summary>Decompile → reassemble → compare: the honest decompiler quality metric.</summary>
        private static int FixpointCommand(Options options)
        {
            FixpointResult result = Fixpoint.Run(options.Input, options.Iterations < 1 ? 1 : options.Iterations);
            Console.Write(Fixpoint.Format(result, options.MaxResults > 0 ? options.MaxResults : 25));

            if (!string.IsNullOrEmpty(result.Error))
            {
                return 2;
            }
            return result.Fidelity >= 99.0 ? 0 : 1;
        }

        /// <summary>Writes a preservation bundle (original bytes, IL, sources, resources).</summary>
        private static int BundleCommand(Options options)
        {
            string output = options.Output;
            if (string.IsNullOrEmpty(output))
            {
                Console.Error.WriteLine("error: --bundle <assembly> --output <directory>");
                return 2;
            }

            LoadedAssembly loaded = AssemblyLoader.Load(options.Input);
            PreservationBundle.Result result = PreservationBundle.Export(
                new AssemblyItem(options.Input, loaded.Assembly), output);

            Console.WriteLine("bundle : " + result.Directory);
            Console.WriteLine("files  : " + result.Files);
            Console.WriteLine("bytes  : " + result.Bytes);
            return 0;
        }

        /// <summary>Compares two assemblies by metadata identity and IL hash.</summary>
        /// <summary>Explains why individual method bodies differ between two assemblies.</summary>
        private static int BodyDiffCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Output))
            {
                Console.Error.WriteLine("error: --bodydiff <left> <right> [--match <text>] [--max <n>]");
                return 2;
            }

            AssemblyDefinition left = ReadAssembly(options.Input);
            AssemblyDefinition right = ReadAssembly(options.Output);
            DiffReport report = AssemblyDiff.Compare(left, right);

            int limit = options.MaxResults > 0 ? options.MaxResults : 10;
            string match = options.Match;
            int shown = 0;
            int total = 0;

            foreach (DiffEntry entry in report.Entries)
            {
                if (entry.Change != ChangeKind.Changed || entry.Kind != "method")
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(match) &&
                    entry.FullName.IndexOf(match, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                total++;
                if (shown >= limit)
                {
                    continue;
                }

                shown++;
                MethodDefinition leftMethod = FindMethodByKey(left, entry.FullName);
                MethodDefinition rightMethod = FindMethodByKey(right, entry.FullName);
                Console.WriteLine(entry.FullName);
                if (leftMethod == null || rightMethod == null)
                {
                    Console.WriteLine("  method missing on one side");
                    continue;
                }

                Console.WriteLine("  " + AssemblyDiff.ExplainDifference(leftMethod.Body, rightMethod.Body));
            }

            Console.WriteLine();
            Console.WriteLine("changed bodies: " + total.ToString(CultureInfo.InvariantCulture) +
                              ", explained: " + shown.ToString(CultureInfo.InvariantCulture));
            return total == 0 ? 0 : 1;
        }

        private static MethodDefinition FindMethodByKey(AssemblyDefinition assembly, string key)
        {
            foreach (ModuleDefinition module in assembly.Modules)
            {
                MethodDefinition found = FindMethodByKey(module.Types, key);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        private static MethodDefinition FindMethodByKey(IEnumerable<TypeDefinition> types, string key)
        {
            foreach (TypeDefinition type in types)
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (string.Equals(AssemblyDiff.MethodKey(type, method), key, StringComparison.Ordinal))
                    {
                        return method;
                    }
                }

                MethodDefinition nested = FindMethodByKey(type.NestedTypes, key);
                if (nested != null)
                {
                    return nested;
                }
            }
            return null;
        }

        /// <summary>
        /// Scans a folder (or a drive) and writes the collection catalog. Without
        /// <c>--output</c> the default catalog is updated by merging, so a one-folder scan
        /// never throws away the entries of an earlier scan.
        /// </summary>
        private static int CatalogCommand(Options options)
        {
            string folder = options.Input;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                Console.Error.WriteLine("error: --catalog <folder>  (folder not found: " +
                    (folder ?? "<none>") + ")");
                return 2;
            }

            string path = string.IsNullOrEmpty(options.Output)
                ? AssemblyCatalog.DefaultFilePath
                : options.Output;

            AssemblyCatalog scanned = new AssemblyCatalog(path);
            Stopwatch watch = Stopwatch.StartNew();
            int added = scanned.Scan(folder, options.Recursive, AssemblyCatalog.DefaultMaxFiles, null);
            watch.Stop();

            AssemblyCatalog result = scanned;
            int merged = 0;
            if (string.IsNullOrEmpty(options.Output) && File.Exists(path))
            {
                result = AssemblyCatalog.Load(path);
                merged = result.Merge(scanned);
            }
            result.Save();

            Console.Write(result.FormatReport());
            Console.WriteLine("scan time  : " + watch.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s");
            Console.WriteLine("this scan  : " + added.ToString(CultureInfo.InvariantCulture) + " file(s) indexed" +
                              (merged > 0 ? ", " + merged.ToString(CultureInfo.InvariantCulture) + " new after merge" : string.Empty));
            Console.WriteLine("written to : " + Path.GetFullPath(path));
            return result.Entries.Count > 0 ? 0 : 1;
        }

        /// <summary>
        /// Prints the entries of a saved catalog that match <c>--query</c> in the assembly
        /// name, the path or the target framework.
        /// </summary>
        private static int CatalogSearchCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Input))
            {
                Console.Error.WriteLine("error: --catalog-search <catalog.tsv> [--query <text>]");
                return 2;
            }
            if (!File.Exists(options.Input))
            {
                Console.Error.WriteLine("error: catalog not found: " + options.Input);
                return 2;
            }

            AssemblyCatalog catalog = AssemblyCatalog.Load(options.Input);
            string query = options.Query ?? string.Empty;
            List<CatalogEntry> matches = catalog.Search(query);

            Console.WriteLine("catalog : " + Path.GetFullPath(options.Input));
            Console.WriteLine("entries : " + catalog.Entries.Count.ToString(CultureInfo.InvariantCulture));
            Console.WriteLine("query   : " + (query.Length == 0 ? "(all)" : query));
            Console.WriteLine("matches : " + matches.Count.ToString(CultureInfo.InvariantCulture));
            Console.WriteLine();

            int shown = 0;
            foreach (CatalogEntry entry in matches)
            {
                if (shown >= 500)
                {
                    Console.WriteLine("... " + (matches.Count - shown).ToString(CultureInfo.InvariantCulture) + " more");
                    break;
                }

                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-40} {1,-12} {2,-14} {3,10}  {4}",
                    entry.AssemblyName ?? string.Empty,
                    string.IsNullOrEmpty(entry.Version) ? "-" : entry.Version,
                    string.IsNullOrEmpty(entry.TargetFramework) ? "-" : entry.TargetFramework,
                    VersionTimeline.FormatSize(entry.Size),
                    entry.Path));
                shown++;
            }

            return matches.Count > 0 ? 0 : 1;
        }

        private static int TimelineCommand(Options options)
        {
            string folder = options.Input;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                Console.Error.WriteLine("error: --timeline <folder>  (folder not found: " +
                    (folder ?? "<none>") + ")");
                return 2;
            }

            List<List<TimelineEntry>> groups =
                VersionTimeline.Scan(folder, options.All, VersionTimeline.DefaultMaxFiles);

            if (!string.IsNullOrEmpty(options.Name))
            {
                List<List<TimelineEntry>> filtered = new List<List<TimelineEntry>>();
                foreach (List<TimelineEntry> group in groups)
                {
                    if (group.Count > 0 &&
                        string.Equals(group[0].Name, options.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        filtered.Add(group);
                    }
                }
                groups = filtered;
            }

            Console.Write(VersionTimeline.FormatReport(groups));
            return groups.Count == 0 ? 1 : 0;
        }

        private static int DiffCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Output))
            {
                Console.Error.WriteLine("error: --diff <left> <right>  (pass the second file with --output)");
                return 2;
            }

            AssemblyDefinition left = ReadAssembly(options.Input);
            AssemblyDefinition right = ReadAssembly(options.Output);
            DiffReport report = AssemblyDiff.Compare(left, right);

            Console.Write(AssemblyDiff.Format(report));

            if (options.VerboseOutput)
            {
                Console.WriteLine();
                Console.WriteLine("unchanged members: " +
                    (CountUnchanged(left, right)).ToString(CultureInfo.InvariantCulture));
            }

            return report.HasChanges ? 1 : 0;
        }

        private static int CountUnchanged(AssemblyDefinition left, AssemblyDefinition right)
        {
            // Cheap approximation used only for the verbose footer.
            int leftCount = 0;
            foreach (ModuleDefinition module in left.Modules)
            {
                foreach (TypeDefinition type in module.Types)
                {
                    leftCount += type.Methods.Count + type.Fields.Count;
                }
            }
            return leftCount;
        }

        /// <summary>Assembly health report: PE facts, dependencies, obfuscation fingerprint.</summary>
        private static int HealthCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            AssemblyHealthReport report = AssemblyHealth.Analyse(assembly, options.Input);
            Console.Write(AssemblyHealth.Format(report));
            return report.HealthScore >= 40 ? 0 : 1;
        }

        /// <summary>Hex dump of a file plus the map of its PE and metadata structures.</summary>
        private static int HexCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Input))
            {
                Console.Error.WriteLine("error: --hex <file> [--offset <n>] [--length <n>]");
                return 2;
            }

            HexDocument document = HexDocument.Open(options.Input);
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                Console.Error.WriteLine("error: " + (document.LoadNote ?? "the file is empty"));
                return 1;
            }

            long offset = options.Offset;
            if (offset < 0)
            {
                offset = 0;
            }
            int length = options.Length > 0 ? options.Length : 256;

            Console.WriteLine("file          : " + Path.GetFullPath(options.Input));
            Console.WriteLine("size          : " + document.Bytes.Length + " bytes");

            if (offset >= document.Bytes.Length)
            {
                Console.WriteLine("offset 0x" + offset.ToString("X", CultureInfo.InvariantCulture) +
                                  " is past the end of the file; nothing to dump.");
                return 0;
            }

            byte[] pattern = HexDocument.ParsePattern(options.Match);
            if (pattern != null && pattern.Length > 0)
            {
                long found = document.FindNext(pattern, offset);
                Console.WriteLine("match         : " +
                    (found < 0 ? "not found" : "0x" + found.ToString("X", CultureInfo.InvariantCulture)) +
                    " (" + pattern.Length + " byte(s), searched from 0x" +
                    offset.ToString("X", CultureInfo.InvariantCulture) + ")");
            }

            Console.WriteLine();
            Console.Write(document.FormatRange(offset, length));
            Console.WriteLine();
            Console.Write(document.FormatRegionMap());
            return 0;
        }

        /// <summary>Region map only: name, start, length and detail for every structure.</summary>
        private static int PeStructureCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Input))
            {
                Console.Error.WriteLine("error: --pe-structure <file>");
                return 2;
            }

            HexDocument document = HexDocument.Open(options.Input);
            Console.Write(document.FormatRegionDetails());

            // Exit 1 means "nothing recognisable", which is a useful signal for scripts.
            bool recognised = false;
            for (int i = 0; i < document.Regions.Count; i++)
            {
                if (document.Regions[i].Kind != HexRegionKind.CustomData)
                {
                    recognised = true;
                    break;
                }
            }
            return recognised ? 0 : 1;
        }

        /// <summary>
        /// Explains one method: every IL instruction, a nested pseudocode sketch and a
        /// plain-English summary. This is the same report the "Explain this method" menu
        /// item shows, printed for scripts and for the documentation screenshots.
        /// </summary>
        private static int ExplainCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Select))
            {
                Console.Error.WriteLine("error: --explain <assembly> --type <full name> [--method <name>]");
                return 2;
            }

            AssemblyDefinition assembly = ReadAssembly(options.Input);
            MethodExplanation explanation;
            try
            {
                explanation = MethodExplainer.Explain(assembly, options.Select, options.Query);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                return 2;
            }

            Console.Write(explanation.ToText());
            return 0;
        }

        private static int ImportSettingsCommand(Options options)
        {
            List<string> sources;
            if (!string.IsNullOrEmpty(options.Input))
            {
                sources = new List<string>();
                sources.Add(options.Input);
            }
            else
            {
                sources = SettingsMigration.DetectSources();
            }

            SettingsMigrationReport report = SettingsMigration.Import(
                AppSettings.Default, options.Apply, sources);
            Console.Write(report.Format());
            return 0;
        }

        /// <summary>Writes every ILXP setting to a portable .ilxp-settings file.</summary>
        private static int ExportSettingsCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Output))
            {
                Console.Error.WriteLine("error: --export-settings <path> is required");
                return 2;
            }

            string error;
            if (!SettingsMigration.TryExport(AppSettings.Default, options.Output, out error))
            {
                Console.Error.WriteLine("error: " + error);
                return 1;
            }
            Console.WriteLine("exported settings to " + options.Output);
            return 0;
        }

        /// <summary>Imports a portable .ilxp-settings file (dry run unless --apply).</summary>
        private static int ImportSettingsFileCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Input))
            {
                Console.Error.WriteLine("error: --import-settings-file <path> is required");
                return 2;
            }

            SettingsMigrationReport report = SettingsMigration.ImportFile(
                AppSettings.Default, options.Input, options.Apply);
            Console.Write(report.Format());
            return 0;
        }

        private static int BatchCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Input))
            {
                Console.Error.WriteLine("error: --batch requires a folder");
                return 2;
            }

            // Validate before printing the header, so a typo in --language fails cleanly.
            string language;
            try
            {
                language = BatchDecompiler.ResolveLanguage(options.Language);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                return 2;
            }

            BatchOptions batch = new BatchOptions();
            batch.SourceFolder = options.Input;
            batch.OutputFolder = options.Output;
            batch.Language = language;
            batch.Recursive = !options.NoRecursive;
            batch.SkipFramework = options.SkipFramework;
            batch.Bodies = options.Bodies;
            batch.ProjectExport = options.ProjectExport;
            batch.ContinueOnError = !options.StopOnError;
            batch.MaxAssemblies = options.MaxResults;

            string source = Path.GetFullPath(batch.SourceFolder);
            string output = string.IsNullOrEmpty(batch.OutputFolder)
                ? Path.Combine(source, "ilxp-batch-" + batch.Language)
                : Path.GetFullPath(batch.OutputFolder);

            Console.WriteLine("batch    : " + source);
            Console.WriteLine("output   : " + output);
            Console.WriteLine("language : " + batch.Language);
            Console.WriteLine();

            BatchReport report = BatchDecompiler.Run(batch, delegate(BatchItem item)
            {
                PrintBatchItem(item, source);
            });

            Console.WriteLine();
            Console.Write(report.Format());

            BatchDecompiler.WriteIndex(report, batch);
            Console.WriteLine("index    : " + Path.Combine(output, "index.md"));

            if (report.Failed > 0 && !batch.ContinueOnError)
            {
                return 1;
            }
            return 0;
        }

        /// <summary>Prints one batch line: <c>ok  Foo.dll  12 types  240 ms</c>.</summary>
        private static void PrintBatchItem(BatchItem item, string sourceRoot)
        {
            if (item == null)
            {
                return;
            }

            string name = item.SourcePath;
            try
            {
                string root = sourceRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? sourceRoot
                    : sourceRoot + Path.DirectorySeparatorChar;
                if (name.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    name = name.Substring(root.Length);
                }
            }
            catch (Exception)
            {
            }

            if (name.Length > 44)
            {
                name = "..." + name.Substring(name.Length - 41);
            }

            if (item.Success)
            {
                Console.WriteLine(item.StatusText.PadRight(4) + "  " + name.PadRight(44) + " " +
                    item.Types.ToString(CultureInfo.InvariantCulture).PadLeft(5) + " types  " +
                    item.Methods.ToString(CultureInfo.InvariantCulture).PadLeft(6) + " methods  " +
                    item.Milliseconds.ToString(CultureInfo.InvariantCulture).PadLeft(6) + " ms");
            }
            else
            {
                Console.WriteLine(item.StatusText.PadRight(4) + "  " + name.PadRight(44) + " " +
                    (item.Error ?? "unknown"));
            }
        }

        private static int DependencyCommand(Options options)
        {
            if (string.IsNullOrEmpty(options.Input))
            {
                Console.Error.WriteLine("error: --deps <assembly> is required");
                return 2;
            }
            if (!File.Exists(options.Input))
            {
                Console.Error.WriteLine("error: file not found: " + options.Input);
                return 2;
            }

            int depth = options.Depth > 0 ? options.Depth : DependencyMap.DefaultMaxDepth;
            int maxNodes = options.MaxResults > 0 ? options.MaxResults : DependencyMap.DefaultMaxNodes;

            DependencyGraph graph = DependencyMap.Build(options.Input, depth, maxNodes, options.Deep);
            Console.Write(graph.FormatReport());

            // A name turns the report into a reachability query: how does the root get there?
            if (!string.IsNullOrEmpty(options.Query))
            {
                string root = graph.Roots.Count > 0 ? graph.Roots[0].Name : null;
                Console.WriteLine();
                if (string.IsNullOrEmpty(root))
                {
                    Console.WriteLine("path           : no root assembly to start from");
                }
                else
                {
                    List<string> path = graph.FindPath(root, options.Query);
                    if (path.Count == 0)
                    {
                        Console.WriteLine("path           : no connection from " + root + " to " + options.Query);
                    }
                    else
                    {
                        StringBuilder text = new StringBuilder();
                        for (int i = 0; i < path.Count; i++)
                        {
                            if (i > 0)
                            {
                                text.Append(" -> ");
                            }
                            text.Append(path[i]);
                        }
                        Console.WriteLine("path           : " + text + "  (" + (path.Count - 1) +
                                          (path.Count == 2 ? " hop)" : " hops)"));
                    }
                }
            }

            if (!string.IsNullOrEmpty(options.Dot))
            {
                try
                {
                    File.WriteAllText(options.Dot, graph.ToDot());
                    Console.WriteLine();
                    Console.WriteLine("dot            : " + Path.GetFullPath(options.Dot));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("error: cannot write '" + options.Dot + "': " + ex.Message);
                    return 2;
                }
            }

            return graph.MissingCount == 0 ? 0 : 1;
        }

        /// <summary>Regex search over the IL of every method (the Ctrl+Shift+F engine).</summary>
        private static int IlSearchCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            IlSearch.Options searchOptions = new IlSearch.Options
            {
                IgnoreCase = options.IgnoreCase,
                UseRegex = !options.Literal,
                MaxResults = options.MaxResults > 0 ? options.MaxResults : 500
            };

            List<IlMatch> matches;
            try
            {
                matches = IlSearch.Search(assembly, options.Query ?? string.Empty, searchOptions);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                return 2;
            }

            Console.WriteLine("assembly : " + assembly.Name.FullName);
            Console.WriteLine("pattern  : " + (options.Query ?? string.Empty));
            Console.WriteLine("matches  : " + matches.Count);
            Console.WriteLine();

            foreach (IlMatch match in matches)
            {
                Console.WriteLine(match.Display);
            }

            return matches.Count > 0 ? 0 : 1;
        }

        /// <summary>
        /// Prints the line → IL offset map for one method and verifies the reverse lookup.
        /// This is the same map the editor uses for Ctrl+G, exposed for tests and scripts.
        /// </summary>
        private static int IlMapCommand(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            string typeName = options.Select;
            string methodName = options.Query;

            TypeDefinition type = null;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                foreach (TypeDefinition candidate in module.Types)
                {
                    if (string.Equals(candidate.FullName, typeName, StringComparison.Ordinal) ||
                        string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
                    {
                        type = candidate;
                        break;
                    }
                }
                if (type != null)
                {
                    break;
                }
            }

            if (type == null)
            {
                Console.Error.WriteLine("error: type not found: " + typeName);
                return 2;
            }

            MethodDefinition method = null;
            foreach (MethodDefinition candidate in type.Methods)
            {
                if (string.Equals(candidate.Name, methodName, StringComparison.Ordinal))
                {
                    method = candidate;
                    break;
                }
            }

            if (method == null)
            {
                Console.Error.WriteLine("error: method not found: " + methodName);
                return 2;
            }

            string il = new IlWriter().StripMarkup(new IlWriter().WriteMethod(method));
            IlLineMap map = IlLineMap.Parse(il);

            Console.WriteLine("method : " + type.FullName + "::" + method.Name);
            Console.WriteLine("lines  : " + il.Replace("\r\n", "\n").Split('\n').Length);
            Console.WriteLine("labels : " + map.Count);
            Console.WriteLine();

            int failures = 0;
            foreach (KeyValuePair<int, int> entry in map.Entries)
            {
                int line;
                bool roundTrip = map.TryGetLine(entry.Value, out line) && line == entry.Key;
                if (!roundTrip)
                {
                    failures++;
                }

                Console.WriteLine(string.Format("  line {0,4}  IL_{1:x4}  {2}",
                    entry.Key + 1, entry.Value, roundTrip ? "ok" : "MISMATCH"));
            }

            // Nearest-instruction lookup must never fail for an offset inside the body.
            if (map.Count > 0)
            {
                int lastLine = map.FindLine(0x7fffffff);
                if (lastLine < 0)
                {
                    failures++;
                }
            }

            Console.WriteLine();
            Console.WriteLine(failures == 0 ? "map ok" : failures + " problem(s)");
            return failures == 0 ? 0 : 1;
        }

        /// <summary>Prints the structural completeness report for an assembly.</summary>
        private static int MeasureAccuracy(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);

            LanguageWriter writer;
            switch (options.Language)
            {
                case "cs":
                case "csharp":
                    writer = new CSharpWriter();
                    break;
                case "vb":
                    writer = new VbWriter();
                    break;
                default:
                    writer = new IlWriter();
                    break;
            }

            if (!string.IsNullOrEmpty(options.Dialect))
            {
                OutputDialect dialect = OutputDialect.FromId(options.Dialect);
                if (dialect != null)
                {
                    writer.Dialect = dialect;
                }
            }

            AccuracyReport report = Accuracy.Measure(assembly, writer);
            Console.Write(report.ToString());

            if (options.VerboseOutput && report.Missing.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("missing members:");
                foreach (string item in report.Missing)
                {
                    Console.WriteLine("  " + item);
                }
            }

            return report.Percent >= 99.0 ? 0 : 1;
        }

        private static int DumpTree(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            StringBuilder text = new StringBuilder();

            foreach (ModuleDefinition module in assembly.Modules)
            {
                text.AppendLine(module.Name);
                text.AppendLine("  References:");

                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (AssemblyNameReference reference in module.AssemblyReferences)
                {
                    if (!seen.Add(reference.FullName))
                    {
                        continue;
                    }

                    string resolved = null;
                    try
                    {
                        resolved = AssemblyResolver.Resolve(reference.FullName, null);
                    }
                    catch (Exception)
                    {
                    }

                    text.Append("    ").Append(reference.Name).Append(' ').Append(reference.Version);
                    text.Append(resolved == null ? "   [not found]" : "   -> " + resolved);
                    text.AppendLine();

                    if (resolved != null && options.Deep)
                    {
                        try
                        {
                            LoadedAssembly loaded = AssemblyLoader.Load(resolved);
                            foreach (TypeDefinition type in loaded.Assembly.MainModule.Types)
                            {
                                if (!string.IsNullOrEmpty(type.Namespace) && type.Name != "<Module>")
                                {
                                    text.Append("      ").AppendLine(type.FullName);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            text.Append("      (cannot read: ").Append(ex.Message).AppendLine(")");
                        }
                    }
                }

                text.AppendLine("  Namespaces:");
                foreach (TypeDefinition type in module.Types)
                {
                    if (type.Name == "<Module>")
                    {
                        continue;
                    }
                    text.Append("    ").Append(type.FullName).Append("  (").Append(type.Methods.Count).Append(" methods, ")
                        .Append(type.Fields.Count).Append(" fields)").AppendLine();
                }
            }

            Console.Write(text.ToString());
            return 0;
        }

        private static int Clean(Options options)
        {
            AssemblyDefinition assembly = ReadAssembly(options.Input);
            DeobfuscationReport report = DeobfuscationPipeline.Run(assembly, DeobfuscationPipeline.CreateDefault());

            string output = options.Output;
            if (string.IsNullOrEmpty(output))
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(options.Input)) ?? ".";
                output = Path.Combine(directory, Path.GetFileNameWithoutExtension(options.Input) + ".cleaned" + Path.GetExtension(options.Input));
            }

            WriterParameters parameters = new WriterParameters { WriteSymbols = false };
            assembly.Write(output, parameters);

            Console.WriteLine("cleaned assembly written to " + output);
            foreach (System.Collections.Generic.KeyValuePair<string, int> pair in report.Results)
            {
                Console.WriteLine("  " + pair.Key + ": " + pair.Value);
            }
            return 0;
        }

        private static int DisassembleX86(Options options)
        {
            byte[] data = File.ReadAllBytes(options.Input);
            int offset = options.Offset;
            int length = options.Length > 0 ? options.Length : data.Length - offset;

            // The managed decoder is always used; the native BeaEngine library is only a
            // fallback for byte sequences the managed decoder does not recognise.
            string text = ManagedDisassembler.DisassembleBlock(data, offset, length, options.Is64Bit, (ulong)Math.Max(offset, 0));
            if (!string.IsNullOrEmpty(options.Output))
            {
                File.WriteAllText(options.Output, text);
                Console.WriteLine("disassembly written to " + options.Output);
            }
            else
            {
                Console.Write(text);
            }
            return 0;
        }

        private static string SanitizeFileName(string name)
        {
            StringBuilder text = new StringBuilder(name.Length);
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (char c in name)
            {
                text.Append(Array.IndexOf(invalid, c) >= 0 || c == '`' || c == '/' ? '_' : c);
            }
            string result = text.ToString();
            return result.Length > 180 ? result.Substring(0, 180) : result;
        }

        private static void PrintUsage()
        {
            Console.WriteLine(AppInfo.Title);
            Console.WriteLine();
            Console.WriteLine("Usage:");
            Console.WriteLine("  ILXP                                     start the GUI");
            Console.WriteLine("  ILXP --version                           print the version");
            Console.WriteLine("  ILXP --list <assembly>                   list types in an assembly");
            Console.WriteLine("  ILXP --tree <assembly> [--deep]          list references/namespaces (with resolution)");
            Console.WriteLine("  ILXP --accuracy <assembly> [--language il|cs|vb] [--verbose]");
            Console.WriteLine("                                           structural completeness report");
            Console.WriteLine("  ILXP --headless                          command shell on stdin (no window)");
            Console.WriteLine("  ILXP --portable                          keep settings and logs next to the exe");
            Console.WriteLine("  ILXP --verify <assembly>                 validate instruction operands and branches");
            Console.WriteLine("  ILXP --search <assembly> <query>         quick-open search (fuzzy)");
            Console.WriteLine("  ILXP --expand <assembly> [--depth <n>]   preview a tree expansion (node counts)");
            Console.WriteLine("  ILXP --ilmap <assembly> <type> <method>  line -> IL offset map (Ctrl+G source)");
            Console.WriteLine("  ILXP --ilsearch <assembly> <pattern> [--literal] [--ignore-case] [--max <n>]");
            Console.WriteLine("  ILXP --explain <assembly> --type <type> [--method <name>]");
            Console.WriteLine("                                           explain one method: IL, pseudocode, meaning");
            Console.WriteLine("                                           regex search over rendered IL (case-insensitive)");
            Console.WriteLine("  ILXP --hex <file> [--offset <n>] [--length <n>] [--match <bytes>]");
            Console.WriteLine("                                           hex dump plus the PE/metadata region map");
            Console.WriteLine("  ILXP --pe-structure <file>               region list (name, start, length, detail)");
            Console.WriteLine("  ILXP --health <assembly>                 PE facts, dependencies, obfuscation fingerprint");
            Console.WriteLine("  ILXP --diff <left> <right>               compare two versions (IL hashes)");
            Console.WriteLine("  ILXP --catalog <folder> [--output <catalog.tsv>] [--recursive]");
            Console.WriteLine("                                           index every assembly in a folder (collection catalog)");
            Console.WriteLine("  ILXP --catalog-search <catalog.tsv> [--query <text>]");
            Console.WriteLine("  ILXP --gen-fixture <out.dll> [--features <list|All>] [--namespace <ns>] [--seed <n>] [--keep-il]");
            Console.WriteLine("                                           build a test assembly with chosen constructs");
            Console.WriteLine("  ILXP --import-settings [<file>] [--apply]");
            Console.WriteLine("                                           map ILSpy/dnSpy settings into ILXP (dry run by default)");
            Console.WriteLine("  ILXP --export-settings <file>            write a portable .ilxp-settings file");
            Console.WriteLine("  ILXP --import-settings-file <file> [--apply]");
            Console.WriteLine("  ILXP --batch <folder> --output <dir> [--language il|cs|vb] [--no-recursive]");
            Console.WriteLine("        [--skip-framework] [--bodies] [--project] [--max <n>] [--stop-on-error]");
            Console.WriteLine("                                           decompile a whole folder tree in one run");
            Console.WriteLine("  ILXP --deps <assembly> [--depth <n>] [--dot <out.dot>] [--max <n>] [--deep] [--query <name>]");
            Console.WriteLine("                                           assembly dependency graph, missing references highlighted");
            Console.WriteLine("  ILXP --timeline <folder> [--name <asm>] [--all]");
            Console.WriteLine("                                           same-named assemblies of different versions");
            Console.WriteLine("  ILXP --bodydiff <left> <right> [--match <text>] [--max <n>]");
            Console.WriteLine("                                           show where changed bodies diverge");
            Console.WriteLine("  ILXP --bundle <assembly> --output <dir>  write a preservation bundle");
            Console.WriteLine("  ILXP --fixpoint <assembly> [--iterations <n>]");
            Console.WriteLine("                                           decompile -> reassemble -> diff (quality metric)");
            Console.WriteLine("  ILXP --callgraph <assembly> [--max <n>]  fan-in/fan-out, orphans, recursion cycles");
            Console.WriteLine("  ILXP --ilverify <assembly> [--max <n>]  structural check of every method body");
            Console.WriteLine("  ILXP --decompile <assembly> [options]    write generated source to disk");
            Console.WriteLine("  ILXP --project <assembly> --output <dir> [--language cs|vb] [--no-bodies]");
            Console.WriteLine("                                           export a project that opens in Visual Studio");
            Console.WriteLine("  ILXP --resources <assembly> --output <dir>");
            Console.WriteLine("  ILXP --ildasm <assembly> [--output <file.il>] [--bytes]");
            Console.WriteLine("  ILXP --ilasm <file.il> [--output <assembly>] [--dll] [--x86|--x64]");
            Console.WriteLine("  ILXP --disasm-x86 <file> [--offset <n>] [--length <n>] [--x64]");
            Console.WriteLine("  ILXP --clean <assembly> [--output <assembly>]   run IL cleanup passes");
            Console.WriteLine("  ILXP --music <file.mid|file.txt> [--output <out.mid|out.txt|out.wav>]");
            Console.WriteLine("  ILXP --screenshot <out.png> [--window about|main|quickopen|ilsearch|timeline|explain|clean|hex|catalog|deps|batch|settings] [--open <assembly>] [--select <type>] [--query <text>] [--tree-depth <n>]");
            Console.WriteLine();
            Console.WriteLine("Decompile options:");
            Console.WriteLine("  --language <il|cs|vb>   output language (default: il)");
            Console.WriteLine("  --dialect <id>          output dialect: cs1 cs2 cs3 cs4 cs5 cs6 cs7 cs8 cs9 sd vb");
            Console.WriteLine("  --output <directory>    destination directory");
            Console.WriteLine("  --bodies                also render method bodies (C#/VB)");
            Console.WriteLine();
            Console.WriteLine("Run without arguments to start the graphical interface.");
        }

        private sealed class Options
        {
            public string Command { get; private set; }
            public string Input { get; private set; }
            public string Output { get; private set; }
            public string Language { get; private set; }
            public bool Help { get; private set; }
            public bool KeepBytes { get; private set; }
            public bool IsDll { get; private set; }
            public bool Is64Bit { get; private set; }
            public bool Is32Bit { get; private set; }
            public bool Bodies { get; private set; }
            public bool NoBodies { get; private set; }
            public int Offset { get; private set; }
            public int Length { get; private set; }
            public float MusicVolume { get; private set; }
            public string Window { get; private set; }
            public string Dialect { get; private set; }
            public bool Deep { get; private set; }
            public int Width { get; private set; }
            public int Height { get; private set; }
            public int Frames { get; private set; }
            public bool VerboseOutput { get; private set; }
            public string Match { get; private set; }
            public string Select { get; private set; }
            public string Query { get; private set; }
            public string Name { get; private set; }
            public bool All { get; private set; }
            public bool Recursive { get; private set; }
            public bool NoRecursive { get; private set; }
            public bool SkipFramework { get; private set; }
            public bool ProjectExport { get; private set; }
            public bool StopOnError { get; private set; }
            public bool Apply { get; private set; }
            public string FeatureList { get; private set; }
            public string Namespace { get; private set; }
            public int Seed { get; private set; }
            public bool KeepIl { get; private set; }
            public string Dot { get; private set; }
            public int Depth { get; private set; }
            public int TreeDepth { get; private set; }
            public bool IgnoreCase { get; private set; }
            public bool Literal { get; private set; }
            public int MaxResults { get; private set; }
            public int Iterations { get; private set; }
            public bool UseNativeTools { get; private set; }

            public static Options Parse(string[] args)
            {
                Options options = new Options { Language = "il", MusicVolume = 0.55f, IgnoreCase = true, Seed = 1 };

                for (int i = 0; i < args.Length; i++)
                {
                    string argument = args[i];
                    switch (argument)
                    {
                        case "-h":
                        case "--help":
                        case "/?":
                            options.Help = true;
                            break;
                        case "--version":
                            options.Command = "version";
                            break;
                        case "--list":
                            options.Command = "list";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--decompile":
                            options.Command = "decompile";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--project":
                            // "--project <assembly>" exports one assembly; the bare flag (as in
                            // "--batch ... --project") asks for a csproj/vbproj tree per assembly.
                            // Look ahead instead of assuming an argument, so the flag works in
                            // any position on the command line.
                            {
                                string next = i + 1 < args.Length ? args[i + 1] : null;
                                if (next != null && !next.StartsWith("-", StringComparison.Ordinal))
                                {
                                    options.Command = "project";
                                    options.Input = Next(args, ref i, argument);
                                }
                                else
                                {
                                    options.ProjectExport = true;
                                }
                            }
                            break;
                        case "--resources":
                            options.Command = "resources";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--ildasm":
                            options.Command = "ildasm";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--ilasm":
                            options.Command = "ilasm";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--disasm-x86":
                            options.Command = "disasm-x86";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--clean":
                            options.Command = "clean";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--music":
                            options.Command = "music";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--screenshot":
                            options.Command = "screenshot";
                            options.Output = Next(args, ref i, argument);
                            break;
                        case "--ui-selfcheck":
                            options.Command = "ui-selfcheck";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--render-water":
                            options.Command = "render-water";
                            options.Output = Next(args, ref i, argument);
                            break;
                        case "--width":
                            options.Width = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--height":
                            options.Height = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--frames":
                            options.Frames = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--window":
                            options.Window = Next(args, ref i, argument);
                            break;
                        case "--open":
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--select":
                            options.Select = Next(args, ref i, argument);
                            break;
                        case "--match":
                            options.Match = Next(args, ref i, argument);
                            break;
                        case "--query":
                            options.Query = Next(args, ref i, argument);
                            break;
                        case "--volume":
                            options.MusicVolume = float.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--bytes":
                            options.KeepBytes = true;
                            break;
                        case "--tree":
                            options.Command = "tree";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--accuracy":
                            options.Command = "accuracy";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--verify":
                            options.Command = "verify";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--search":
                            options.Command = "search";
                            options.Input = Next(args, ref i, argument);
                            options.Query = Next(args, ref i, argument);
                            break;
                        case "--expand":
                            options.Command = "expand";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--ilmap":
                            options.Command = "ilmap";
                            options.Input = Next(args, ref i, argument);
                            options.Select = Next(args, ref i, argument);
                            options.Query = Next(args, ref i, argument);
                            break;
                        case "--ilsearch":
                            options.Command = "ilsearch";
                            options.Input = Next(args, ref i, argument);
                            options.Query = Next(args, ref i, argument);
                            break;
                        case "--explain":
                            options.Command = "explain";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--type":
                            options.Select = Next(args, ref i, argument);
                            break;
                        case "--method":
                            options.Query = Next(args, ref i, argument);
                            break;
                        case "--hex":
                            options.Command = "hex";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--pe-structure":
                            options.Command = "pe-structure";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--health":
                            options.Command = "health";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--diff":
                            options.Command = "diff";
                            options.Input = Next(args, ref i, argument);
                            options.Output = Next(args, ref i, argument);
                            break;
                        case "--catalog":
                            options.Command = "catalog";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--catalog-search":
                            options.Command = "catalog-search";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--import-settings":
                            options.Command = "import-settings";
                            if (i + 1 < args.Length &&
                                !args[i + 1].StartsWith("-", StringComparison.Ordinal))
                            {
                                options.Input = Next(args, ref i, argument);
                            }
                            break;
                        case "--export-settings":
                            options.Command = "export-settings";
                            options.Output = Next(args, ref i, argument);
                            break;
                        case "--import-settings-file":
                            options.Command = "import-settings-file";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--gen-fixture":
                            options.Command = "gen-fixture";
                            options.Output = Next(args, ref i, argument);
                            break;
                        case "--features":
                            options.FeatureList = Next(args, ref i, argument);
                            break;
                        case "--namespace":
                            options.Namespace = Next(args, ref i, argument);
                            break;
                        case "--seed":
                            options.Seed = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--keep-il":
                            options.KeepIl = true;
                            break;
                        case "--apply":
                            options.Apply = true;
                            break;
                        case "--batch":
                            options.Command = "batch";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--batch-project":
                            options.ProjectExport = true;
                            break;
                        case "--no-recursive":
                            options.NoRecursive = true;
                            break;
                        case "--skip-framework":
                            options.SkipFramework = true;
                            break;
                        case "--continue-on-error":
                            options.StopOnError = false;
                            break;
                        case "--stop-on-error":
                            options.StopOnError = true;
                            break;
                        case "--deps":
                            options.Command = "deps";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--dot":
                            options.Dot = Next(args, ref i, argument);
                            break;
                        case "--timeline":
                            options.Command = "timeline";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--recursive":
                            options.Recursive = true;
                            break;
                        case "--name":
                            options.Name = Next(args, ref i, argument);
                            break;
                        case "--all":
                            options.All = true;
                            break;
                        case "--bodydiff":
                            options.Command = "bodydiff";
                            options.Input = Next(args, ref i, argument);
                            options.Output = Next(args, ref i, argument);
                            break;
                        case "--bundle":
                            options.Command = "bundle";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--fixpoint":
                            options.Command = "fixpoint";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--callgraph":
                            options.Command = "callgraph";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--ilverify":
                            options.Command = "ilverify";
                            options.Input = Next(args, ref i, argument);
                            break;
                        case "--iterations":
                            options.Iterations = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--ignore-case":
                            options.IgnoreCase = true;
                            break;
                        case "--literal":
                            options.Literal = true;
                            break;
                        case "--max":
                            options.MaxResults = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--depth":
                            options.Depth = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--tree-depth":
                            options.TreeDepth = int.Parse(Next(args, ref i, argument), CultureInfo.InvariantCulture);
                            break;
                        case "--headless":
                            options.Command = "headless";
                            break;
                        case "--verbose":
                            options.VerboseOutput = true;
                            break;
                        case "--portable":
                            PortableMode.Activate();
                            break;
                        case "--deep":
                            options.Deep = true;
                            break;
                        case "--native":
                            options.UseNativeTools = true;
                            break;
                        case "--bodies":
                            options.Bodies = true;
                            break;
                        case "--no-bodies":
                            options.NoBodies = true;
                            break;
                        case "--dll":
                            options.IsDll = true;
                            break;
                        case "--x64":
                            options.Is64Bit = true;
                            break;
                        case "--x86":
                            options.Is32Bit = true;
                            break;
                        case "--offset":
                            options.Offset = ParseNumber(Next(args, ref i, argument));
                            break;
                        case "--length":
                            options.Length = ParseNumber(Next(args, ref i, argument));
                            break;
                        case "--language":
                            options.Language = Next(args, ref i, argument).ToLowerInvariant();
                            break;
                        case "--dialect":
                            options.Dialect = Next(args, ref i, argument);
                            break;
                        case "--output":
                        case "-o":
                            options.Output = Next(args, ref i, argument);
                            break;
                        default:
                            if (argument.StartsWith("-", StringComparison.Ordinal))
                            {
                                throw new ArgumentException("unknown option '" + argument + "'");
                            }
                            if (options.Input == null)
                            {
                                options.Input = argument;
                                if (options.Command == null)
                                {
                                    options.Command = "decompile";
                                }
                            }
                            else
                            {
                                throw new ArgumentException("unexpected argument '" + argument + "'");
                            }
                            break;
                    }
                }

                return options;
            }

            /// <summary>Parses a decimal number or a 0x-prefixed hexadecimal one.</summary>
            private static int ParseNumber(string value)
            {
                if (value != null && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return int.Parse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                }
                return int.Parse(value, CultureInfo.InvariantCulture);
            }

            private static string Next(string[] args, ref int index, string option)
            {
                if (index + 1 >= args.Length)
                {
                    throw new ArgumentException("missing value for " + option);
                }
                index++;
                return args[index];
            }
        }
    }
}