using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using ILXP.Deobfuscation;
using Mono.Cecil;

namespace ILXP.UI
{
    /// <summary>
    /// Human readable descriptions for the IL cleanup passes, plus the flag that decides
    /// whether a pass is selected by default. The <see cref="IIlPass"/> contract stays
    /// untouched, so a pass never has to know that a dialog exists; a pass that is not listed
    /// here still shows up in the dialog with a generic description and is selected by
    /// default.
    /// </summary>
    internal static class PassCatalog
    {
        /// <summary>Stored in the settings when the user unchecks every pass.</summary>
        public const string NoneMarker = "(none)";

        /// <summary>One catalog row: the sentence under the checkbox and the default state.</summary>
        private sealed class Entry
        {
            public string Description;
            public bool Aggressive;
        }

        private static readonly Dictionary<string, Entry> Entries = CreateEntries();

        private static Dictionary<string, Entry> CreateEntries()
        {
            Dictionary<string, Entry> entries =
                new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

            entries.Add("sizeof() replacement", new Entry
            {
                Description = "Rewrites sizeof(T) for primitive and blittable value types into a constant.",
                Aggressive = false
            });

            entries.Add("Type.EmptyTypes folding", new Entry
            {
                Description = "Rewrites Type.EmptyTypes.Length into the constant 0.",
                Aggressive = false
            });

            entries.Add("NOP remover", new Entry
            {
                Description = "Removes NOP instructions that no branch or exception handler targets.",
                Aggressive = false
            });

            entries.Add("Math constant folding", new Entry
            {
                Description = "Aggressive: folds Math.* calls with constant arguments (Math.Abs(-5) becomes 5). " +
                              "Changes float rounding and the exception behaviour of the call.",
                Aggressive = true
            });

            entries.Add("calli replacement", new Entry
            {
                Description = "Rewrites 'ldftn M; calli' into a direct 'call M' when the call-site " +
                              "signature matches; refuses ldvirtftn, generics and branch targets.",
                Aggressive = false
            });

            entries.Add("Convert.ToInt32 replacement", new Entry
            {
                Description = "Folds constant Convert.ToInt32 / Conversions.ToInteger calls and inlines " +
                              "trivial truncation helpers; refuses NaN, infinity, overflow and branch targets.",
                Aggressive = false
            });

            entries.Add("Double.Parse replacement", new Entry
            {
                Description = "Folds Double.Parse(\"literal\") and Convert.ToDouble(\"literal\") using " +
                              "invariant parsing; only plain decimal literals are accepted.",
                Aggressive = false
            });

            entries.Add("hide-calls remover", new Entry
            {
                Description = "Turns trivial proxy methods (a straight argument forwarder) into direct " +
                              "calls and drops the proxy when nothing else uses it.",
                Aggressive = false
            });

            entries.Add("interface-loop remover", new Entry
            {
                Description = "Collapses an interface indirection that resolves back to the same method; " +
                              "the helper interface is removed only when it is provably unused.",
                Aggressive = false
            });

            entries.Add("locals-to-fields remover", new Entry
            {
                Description = "Turns obfuscator static fields that are only used as locals back into real " +
                              "locals; fields shared by several methods are left alone.",
                Aggressive = false
            });

            return entries;
        }

        /// <summary>One line description of a pass; a generic sentence for unknown passes.</summary>
        public static string Describe(IIlPass pass)
        {
            Entry entry = Lookup(pass);
            return entry == null
                ? "Custom pass. No description is registered for this pass."
                : entry.Description;
        }

        /// <summary>
        /// True for passes that rewrite more than the obvious obfuscation pattern. They are
        /// listed but unchecked by default, so the safe set is what a user gets first.
        /// </summary>
        public static bool IsAggressive(IIlPass pass)
        {
            Entry entry = Lookup(pass);
            return entry != null && entry.Aggressive;
        }

        private static Entry Lookup(IIlPass pass)
        {
            if (pass == null || pass.Name == null)
            {
                return null;
            }

            Entry entry;
            return Entries.TryGetValue(pass.Name, out entry) ? entry : null;
        }
    }

    /// <summary>
    /// The "Clean assembly" dialog: choose the IL cleanup passes, preview their effect with a
    /// dry run, then write the rewritten assembly to a file the user picks.
    ///
    /// Both the dry run and the real run re-read the assembly from disk, so the copy that the
    /// main window has open is never mutated and the original file is never written to. The
    /// dry run additionally writes the result into a memory stream, which proves that the
    /// rewrite would succeed without touching the file system.
    /// </summary>
    internal sealed class CleanAssemblyForm : Form
    {
        /// <summary>Suffix appended to the assembly name for the default output file.</summary>
        private const string OutputSuffix = ".cleaned";

        private readonly string assemblyPath;
        private readonly List<PassRow> rows = new List<PassRow>();
        private readonly Label assemblyLabel;
        private readonly Label detailLabel;
        private readonly Panel passPanel;
        private readonly TextBox reportBox;
        private readonly Label progressLabel;
        private readonly Button dryRunButton;
        private readonly Button applyButton;
        private readonly Button closeButton;

        /// <summary>True while the constructor restores the saved selection (no saving back).</summary>
        private bool loading = true;

        /// <summary>True while a worker thread runs passes.</summary>
        private bool busy;

        /// <summary>False when the assembly cannot be read, which disables both run buttons.</summary>
        private bool canRun = true;

        /// <summary>One pass in the list: its descriptor and the checkbox that selects it.</summary>
        private sealed class PassRow
        {
            public IIlPass Pass;
            public CheckBox Box;
        }

        /// <summary>Report text plus the one line status shown next to the buttons.</summary>
        private sealed class RunOutcome
        {
            public string Report;
            public string Status;
            public bool Succeeded;
        }

        /// <summary>
        /// Builds the dialog for one assembly file. The pass list is supplied by the caller so
        /// that a caller can add its own passes; the default set comes from
        /// <see cref="DeobfuscationPipeline.CreateDefault"/>.
        /// </summary>
        internal CleanAssemblyForm(string assemblyPath, IList<IIlPass> passes)
        {
            if (passes == null)
            {
                throw new ArgumentNullException("passes");
            }

            this.assemblyPath = assemblyPath ?? string.Empty;

            Text = "Clean assembly";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(720, 564);
            KeyPreview = true;

            assemblyLabel = new Label
            {
                Location = new Point(12, 10),
                Size = new Size(696, 20),
                Font = new Font(Font, FontStyle.Bold),
                AutoEllipsis = true,
                Text = "Assembly: " + (this.assemblyPath.Length == 0
                    ? "(none)"
                    : Path.GetFileName(this.assemblyPath))
            };

            detailLabel = new Label
            {
                Location = new Point(12, 32),
                Size = new Size(696, 18),
                ForeColor = SystemColors.GrayText,
                AutoEllipsis = true,
                Text = "Reading the assembly..."
            };

            GroupBox passesGroup = new GroupBox
            {
                Text = "Passes",
                Location = new Point(12, 56),
                Size = new Size(696, 240)
            };

            passPanel = new Panel
            {
                Location = new Point(10, 22),
                Size = new Size(676, 208),
                AutoScroll = true
            };
            passesGroup.Controls.Add(passPanel);

            int y = 0;
            foreach (IIlPass pass in passes)
            {
                if (pass == null)
                {
                    continue;
                }

                CheckBox box = new CheckBox
                {
                    Location = new Point(6, y),
                    Size = new Size(640, 20),
                    Text = pass.Name,
                    Checked = !PassCatalog.IsAggressive(pass)
                };
                box.CheckedChanged += OnPassCheckedChanged;

                Label description = new Label
                {
                    Location = new Point(26, y + 19),
                    Size = new Size(620, 26),
                    ForeColor = SystemColors.GrayText,
                    Text = PassCatalog.Describe(pass)
                };

                passPanel.Controls.Add(box);
                passPanel.Controls.Add(description);

                PassRow row = new PassRow();
                row.Pass = pass;
                row.Box = box;
                rows.Add(row);

                y += 50;
            }

            GroupBox reportGroup = new GroupBox
            {
                Text = "Report",
                Location = new Point(12, 302),
                Size = new Size(696, 196)
            };

            reportBox = new TextBox
            {
                Location = new Point(10, 20),
                Size = new Size(676, 166),
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9f),
                BackColor = SystemColors.Window,
                Text = "Press \"Dry run\" to see what the selected passes would change. Nothing is written."
            };
            reportGroup.Controls.Add(reportBox);

            progressLabel = new Label
            {
                Location = new Point(12, 502),
                Size = new Size(470, 20),
                ForeColor = SystemColors.GrayText,
                Text = "Ready."
            };

            dryRunButton = new Button
            {
                Text = "&Dry run",
                Location = new Point(446, 520),
                Size = new Size(86, 28),
                FlatStyle = FlatStyle.System
            };
            dryRunButton.Click += OnDryRun;

            applyButton = new Button
            {
                Text = "&Apply...",
                Location = new Point(538, 520),
                Size = new Size(86, 28),
                FlatStyle = FlatStyle.System
            };
            applyButton.Click += OnApply;

            closeButton = new Button
            {
                Text = "Close",
                Location = new Point(630, 520),
                Size = new Size(86, 28),
                FlatStyle = FlatStyle.System,
                DialogResult = DialogResult.Cancel
            };

            Controls.Add(assemblyLabel);
            Controls.Add(detailLabel);
            Controls.Add(passesGroup);
            Controls.Add(reportGroup);
            Controls.Add(progressLabel);
            Controls.Add(dryRunButton);
            Controls.Add(applyButton);
            Controls.Add(closeButton);

            // Enter never writes anything: the safe action is the default one.
            AcceptButton = dryRunButton;
            CancelButton = closeButton;

            LoadAssemblyInfo();
            ApplySavedSelection();
            loading = false;
        }

        /// <summary>The text currently shown in the report box (test and screenshot hook).</summary>
        internal string ReportText
        {
            get { return reportBox.Text; }
        }

        /// <summary>Opens the dialog for an assembly file and disposes it afterwards.</summary>
        internal static void ShowFor(IWin32Window owner, string assemblyPath)
        {
            using (CleanAssemblyForm form =
                new CleanAssemblyForm(assemblyPath, DeobfuscationPipeline.CreateDefault()))
            {
                form.ShowDialog(owner);
            }
        }

        /// <summary>
        /// Runs the dry run synchronously on the calling thread and fills the report box. Used
        /// by the screenshot and self-check paths, which have no message loop to post back to.
        /// </summary>
        internal void RunDryForCapture()
        {
            RunOutcome outcome;
            try
            {
                outcome = RunDry(assemblyPath, SelectedPasses());
            }
            catch (Exception ex)
            {
                Log.Error("Dry run failed for '" + assemblyPath + "'.", ex);
                outcome = new RunOutcome();
                outcome.Report = "Dry run failed: " + ex.Message;
                outcome.Status = "Failed: " + ex.Message;
                outcome.Succeeded = false;
            }

            FinishWork(outcome, false);
        }

        /// <summary>
        /// Checks exactly the named passes and unchecks the rest. Used by tests and by the
        /// screenshot path; the stored selection is left alone.
        /// </summary>
        internal void SelectPassesForCheck(params string[] names)
        {
            HashSet<string> wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (names != null)
            {
                foreach (string name in names)
                {
                    if (name == null)
                    {
                        continue;
                    }

                    string trimmed = name.Trim();
                    if (trimmed.Length > 0)
                    {
                        wanted.Add(trimmed);
                    }
                }
            }

            bool previous = loading;
            loading = true;
            try
            {
                foreach (PassRow row in rows)
                {
                    row.Box.Checked = wanted.Contains(row.Pass.Name);
                }
            }
            finally
            {
                loading = previous;
            }
        }

        // ------------------------------------------------------------------
        // Assembly information and the stored selection
        // ------------------------------------------------------------------

        /// <summary>Reads the assembly once to show its name, method count and type count.</summary>
        private void LoadAssemblyInfo()
        {
            if (assemblyPath.Length == 0 || !File.Exists(assemblyPath))
            {
                detailLabel.Text = "The assembly is not available on disk, so no pass can run.";
                canRun = false;
                dryRunButton.Enabled = false;
                applyButton.Enabled = false;
                return;
            }

            try
            {
                AssemblyDefinition assembly = AssemblyLoader.Load(assemblyPath).Assembly;

                int types = 0;
                int methods = 0;
                int bodies = 0;
                foreach (ModuleDefinition module in assembly.Modules)
                {
                    CountMembers(module.Types, ref types, ref methods, ref bodies);
                }

                string version = assembly.Name.Version == null
                    ? string.Empty
                    : " " + assembly.Name.Version.ToString();

                assemblyLabel.Text = "Assembly: " + assembly.Name.Name + version +
                                     "   (" + Path.GetFileName(assemblyPath) + ")";
                detailLabel.Text = "Methods: " + methods.ToString("N0", CultureInfo.InvariantCulture) +
                                   " (" + bodies.ToString("N0", CultureInfo.InvariantCulture) + " with bodies)" +
                                   "   Types: " + types.ToString("N0", CultureInfo.InvariantCulture) +
                                   "   Passes: " + rows.Count.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to read '" + assemblyPath + "' for the clean dialog.", ex);
                detailLabel.Text = "Unable to read the assembly: " + ex.Message;
                canRun = false;
                dryRunButton.Enabled = false;
                applyButton.Enabled = false;
            }
        }

        private static void CountMembers(IEnumerable<TypeDefinition> types, ref int typeCount,
            ref int methods, ref int bodies)
        {
            foreach (TypeDefinition type in types)
            {
                typeCount++;
                foreach (MethodDefinition method in type.Methods)
                {
                    methods++;
                    if (method.HasBody)
                    {
                        bodies++;
                    }
                }

                CountMembers(type.NestedTypes, ref typeCount, ref methods, ref bodies);
            }
        }

        /// <summary>
        /// Restores the pass selection from the settings. Without a stored value the catalog
        /// default applies, which the constructor already set: every pass except the
        /// aggressive ones.
        /// </summary>
        private void ApplySavedSelection()
        {
            string saved = AppSettings.Default.CleanPasses;
            if (string.IsNullOrEmpty(saved))
            {
                return;
            }

            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.Equals(saved.Trim(), PassCatalog.NoneMarker, StringComparison.OrdinalIgnoreCase))
            {
                foreach (string part in saved.Split(','))
                {
                    string name = part.Trim();
                    if (name.Length > 0)
                    {
                        names.Add(name);
                    }
                }
            }

            foreach (PassRow row in rows)
            {
                row.Box.Checked = names.Contains(row.Pass.Name);
            }
        }

        private List<IIlPass> SelectedPasses()
        {
            List<IIlPass> selected = new List<IIlPass>();
            foreach (PassRow row in rows)
            {
                if (row.Box.Checked)
                {
                    selected.Add(row.Pass);
                }
            }
            return selected;
        }

        private void OnPassCheckedChanged(object sender, EventArgs e)
        {
            if (loading)
            {
                return;
            }
            SaveSelection();
        }

        /// <summary>Writes the checked pass names to the settings as a comma separated list.</summary>
        private void SaveSelection()
        {
            StringBuilder text = new StringBuilder();
            foreach (PassRow row in rows)
            {
                if (!row.Box.Checked)
                {
                    continue;
                }

                if (text.Length > 0)
                {
                    text.Append(", ");
                }
                text.Append(row.Pass.Name);
            }

            AppSettings.Default.CleanPasses = text.Length == 0 ? PassCatalog.NoneMarker : text.ToString();
            AppSettings.Default.Save();
        }

        // ------------------------------------------------------------------
        // Buttons
        // ------------------------------------------------------------------

        private void OnDryRun(object sender, EventArgs e)
        {
            StartWork(false, null);
        }

        private void OnApply(object sender, EventArgs e)
        {
            string outputPath = AskForOutputPath();
            if (outputPath == null)
            {
                return;
            }
            StartWork(true, outputPath);
        }

        /// <summary>Asks for the destination file; returns null when the user cancels.</summary>
        private string AskForOutputPath()
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath)) ?? ".";
            string fileName = Path.GetFileNameWithoutExtension(assemblyPath) + OutputSuffix +
                              Path.GetExtension(assemblyPath);

            string last = AppSettings.Default.CleanLastOutput;
            if (!string.IsNullOrEmpty(last))
            {
                string lastDirectory = Path.GetDirectoryName(last);
                if (!string.IsNullOrEmpty(lastDirectory) && Directory.Exists(lastDirectory))
                {
                    directory = lastDirectory;
                    fileName = Path.GetFileName(last);
                }
            }

            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Save the cleaned assembly";
                dialog.Filter = "Assemblies (*.dll;*.exe)|*.dll;*.exe|All files (*.*)|*.*";
                dialog.InitialDirectory = directory;
                dialog.FileName = fileName;
                dialog.OverwritePrompt = true;
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return null;
                }

                string full = Path.GetFullPath(dialog.FileName);
                if (string.Equals(full, Path.GetFullPath(assemblyPath), StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this,
                        "Choose a different path: the original assembly is never overwritten.",
                        Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }

                AppSettings.Default.CleanLastOutput = full;
                AppSettings.Default.Save();
                return full;
            }
        }

        /// <summary>
        /// Runs the selected passes on a background thread. Both modes re-read the assembly
        /// from disk, so neither the open document nor the original file is touched.
        /// </summary>
        private void StartWork(bool apply, string outputPath)
        {
            if (busy)
            {
                return;
            }

            List<IIlPass> selected = SelectedPasses();
            if (selected.Count == 0)
            {
                progressLabel.Text = "Select at least one pass.";
                return;
            }

            busy = true;
            SetBusy(true);
            reportBox.Text = string.Empty;
            progressLabel.Text = (apply ? "Applying " : "Running ") +
                                 selected.Count.ToString(CultureInfo.InvariantCulture) +
                                 " pass(es) on " + Path.GetFileName(assemblyPath) + "...";

            string path = assemblyPath;
            Thread thread = new Thread(delegate()
            {
                RunOutcome outcome;
                try
                {
                    outcome = apply ? RunApply(path, selected, outputPath) : RunDry(path, selected);
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to run the IL passes on '" + path + "'.", ex);
                    outcome = new RunOutcome();
                    outcome.Report = (apply ? "Clean run failed: " : "Dry run failed: ") + ex.Message;
                    outcome.Status = "Failed: " + ex.Message;
                    outcome.Succeeded = false;
                }

                RunOutcome captured = outcome;
                PostToUi(delegate { FinishWork(captured, true); });
            });
            thread.IsBackground = true;
            thread.Name = "ILXP clean assembly";
            thread.Start();
        }

        private void SetBusy(bool value)
        {
            bool enabled = !value && canRun;
            dryRunButton.Enabled = enabled;
            applyButton.Enabled = enabled;
            closeButton.Enabled = !value;
            UseWaitCursor = value;
            foreach (PassRow row in rows)
            {
                row.Box.Enabled = !value;
            }
        }

        /// <summary>
        /// Shows the outcome of a run and re-enables the buttons. The selection is only
        /// persisted for a real run, so the capture and test hooks leave the settings alone.
        /// </summary>
        private void FinishWork(RunOutcome outcome, bool persistSelection)
        {
            busy = false;
            SetBusy(false);
            reportBox.Text = outcome.Report ?? string.Empty;
            reportBox.SelectionStart = 0;
            reportBox.SelectionLength = 0;
            progressLabel.Text = outcome.Status ?? "Done.";
            if (persistSelection)
            {
                SaveSelection();
            }
        }

        /// <summary>Marshals a callback to the UI thread without async or Task.</summary>
        private void PostToUi(MethodInvoker action)
        {
            if (IsDisposed || Disposing)
            {
                return;
            }

            try
            {
                if (!IsHandleCreated)
                {
                    // Headless use (tests, screenshot capture): no window to post to.
                    action();
                    return;
                }
                BeginInvoke(action);
            }
            catch (InvalidOperationException)
            {
                // The handle disappeared between the check and the post; nothing to update.
            }
        }

        // ------------------------------------------------------------------
        // The work itself
        // ------------------------------------------------------------------

        /// <summary>
        /// Runs the passes on a fresh copy of the file and reports the change counts. The
        /// rewritten image is produced in memory only, which proves that it would write
        /// without touching the file on disk.
        /// </summary>
        private static RunOutcome RunDry(string path, IList<IIlPass> passes)
        {
            Stopwatch watch = Stopwatch.StartNew();
            AssemblyDefinition assembly = AssemblyLoader.Load(path).Assembly;

            int types = 0;
            int methods = 0;
            int bodies = 0;
            foreach (ModuleDefinition module in assembly.Modules)
            {
                CountMembers(module.Types, ref types, ref methods, ref bodies);
            }

            DeobfuscationReport report = DeobfuscationPipeline.Run(assembly, passes);

            long originalSize = new FileInfo(path).Length;
            long projectedSize = -1;
            string rewrite;
            try
            {
                using (MemoryStream stream = new MemoryStream())
                {
                    assembly.Write(stream, new WriterParameters { WriteSymbols = false });
                    projectedSize = stream.Length;
                }
                rewrite = "In-memory rewrite OK: " + FormatSize(projectedSize) +
                          " (was " + FormatSize(originalSize) + ").";
            }
            catch (Exception ex)
            {
                Log.Warn("The cleaned image cannot be written for '" + path + "'.", ex);
                rewrite = "In-memory rewrite FAILED: " + ex.Message;
            }

            watch.Stop();

            StringBuilder text = new StringBuilder();
            text.AppendLine("Dry run - the file on disk was not modified.");
            text.AppendLine("File     : " + path);
            text.AppendLine("Methods  : " + methods.ToString(CultureInfo.InvariantCulture) +
                            " (" + bodies.ToString(CultureInfo.InvariantCulture) + " with bodies)");
            text.AppendLine("Passes   : " + passes.Count.ToString(CultureInfo.InvariantCulture) + " selected");
            text.AppendLine(new string('-', 72));
            AppendResults(text, report);
            text.AppendLine(new string('-', 72));
            text.AppendLine(rewrite);
            text.AppendLine("Elapsed  : " + watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms");

            RunOutcome outcome = new RunOutcome();
            outcome.Report = text.ToString();
            outcome.Succeeded = projectedSize >= 0;
            outcome.Status = "Dry run finished in " +
                             watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) +
                             " ms - nothing was written.";
            return outcome;
        }

        /// <summary>Runs the passes on a fresh copy of the file and writes the result.</summary>
        private static RunOutcome RunApply(string path, IList<IIlPass> passes, string outputPath)
        {
            Stopwatch watch = Stopwatch.StartNew();
            AssemblyDefinition assembly = AssemblyLoader.Load(path).Assembly;
            DeobfuscationReport report = DeobfuscationPipeline.Run(assembly, passes);
            assembly.Write(outputPath, new WriterParameters { WriteSymbols = false });
            watch.Stop();

            long writtenSize = new FileInfo(outputPath).Length;

            StringBuilder text = new StringBuilder();
            text.AppendLine("Cleaned assembly written to:");
            text.AppendLine("  " + outputPath);
            text.AppendLine();
            text.AppendLine("Source   : " + path);
            text.AppendLine("Size     : " + FormatSize(writtenSize) +
                            " (original " + FormatSize(new FileInfo(path).Length) + ")");
            text.AppendLine("Elapsed  : " + watch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms");
            text.AppendLine(new string('-', 72));
            AppendResults(text, report);

            RunOutcome outcome = new RunOutcome();
            outcome.Report = text.ToString();
            outcome.Succeeded = true;
            outcome.Status = "Written: " + outputPath;
            return outcome;
        }

        /// <summary>Writes one "pass: N change(s)" line per pass plus the total.</summary>
        private static void AppendResults(StringBuilder text, DeobfuscationReport report)
        {
            int width = 24;
            foreach (KeyValuePair<string, int> pair in report.Results)
            {
                width = Math.Max(width, pair.Key.Length);
            }
            width = Math.Min(width, 40);

            foreach (KeyValuePair<string, int> pair in report.Results)
            {
                text.AppendLine("  " + pair.Key.PadRight(width) + "  " +
                                pair.Value.ToString(CultureInfo.InvariantCulture) + " change(s)");
            }

            text.AppendLine("  " + "total".PadRight(width) + "  " +
                            report.TotalChanges.ToString(CultureInfo.InvariantCulture) + " change(s)");
        }

        /// <summary>Short human readable file size for the report.</summary>
        private static string FormatSize(long bytes)
        {
            if (bytes < 1024)
            {
                return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            }
            if (bytes < 1024 * 1024)
            {
                return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            }
            return (bytes / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
        }
    }
}
