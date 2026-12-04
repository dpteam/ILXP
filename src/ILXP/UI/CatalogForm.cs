using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ILXP
{
    /// <summary>
    /// Collection catalog window: scans a folder (or a whole drive), shows every indexed
    /// assembly in a list and filters it live. The scan runs on a ThreadPool worker so the
    /// window stays responsive; a generation counter makes the result of an outdated scan
    /// harmless, and the Cancel button flips <see cref="AssemblyCatalog.CancelRequested"/>.
    /// </summary>
    internal sealed class CatalogForm : Form
    {
        private readonly AssemblyCatalog catalog;
        private readonly TextBox folderBox;
        private readonly Button browseButton;
        private readonly Button scanButton;
        private readonly Button cancelButton;
        private readonly CheckBox recursiveBox;
        private readonly TextBox searchBox;
        private readonly Button saveButton;
        private readonly Button openFolderButton;
        private readonly Button checksumButton;
        private readonly Button fingerprintButton;
        private readonly ListView list;
        private readonly TextBox details;
        private readonly Label status;
        private readonly System.Windows.Forms.Timer searchTimer;

        private int generation;
        private bool scanning;
        private bool filling;
        private int lastProgressTick;

        /// <summary>Creates the dialog around an existing (possibly empty) catalog.</summary>
        internal CatalogForm(AssemblyCatalog catalog)
        {
            this.catalog = catalog ?? new AssemblyCatalog(AssemblyCatalog.DefaultFilePath);

            Text = "Collection catalog";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(980, 660);
            MinimumSize = new Size(820, 480);
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.Sizable;
            KeyPreview = true;

            // The width has to be final before the children are added: anchoring is
            // resolved against the parent's current size, and a docked panel starts out
            // 200 px wide, which would push every Anchor.Right control off the screen.
            Panel top = new Panel { Dock = DockStyle.Top, Height = 76, Width = ClientSize.Width };

            Label folderLabel = new Label
            {
                Text = "Folder:",
                Location = new Point(8, 12),
                AutoSize = true
            };

            folderBox = new TextBox
            {
                Location = new Point(58, 9),
                Width = ClientSize.Width - 58 - 262,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Text = string.Empty
            };
            folderBox.KeyDown += OnFolderBoxKeyDown;

            browseButton = new Button
            {
                Text = "&Browse...",
                Location = new Point(ClientSize.Width - 254, 7),
                Size = new Size(80, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            browseButton.Click += delegate { Browse(); };

            scanButton = new Button
            {
                Text = "&Scan",
                Location = new Point(ClientSize.Width - 168, 7),
                Size = new Size(78, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            scanButton.Click += delegate { StartScan(); };

            cancelButton = new Button
            {
                Text = "&Cancel",
                Location = new Point(ClientSize.Width - 84, 7),
                Size = new Size(78, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System,
                Enabled = false
            };
            cancelButton.Click += delegate { CancelScan(); };

            recursiveBox = new CheckBox
            {
                Text = "Recursive",
                Location = new Point(58, 44),
                Size = new Size(90, 22),
                Checked = true
            };

            Label searchLabel = new Label
            {
                Text = "Search:",
                Location = new Point(160, 47),
                AutoSize = true
            };

            searchBox = new TextBox
            {
                Location = new Point(212, 44),
                Width = ClientSize.Width - 212 - 420,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            searchBox.TextChanged += delegate { RestartSearchTimer(); };
            searchBox.KeyDown += OnSearchBoxKeyDown;

            saveButton = new Button
            {
                Text = "&Save catalog",
                Location = new Point(ClientSize.Width - 410, 40),
                Size = new Size(110, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            saveButton.Click += delegate { SaveCatalog(); };

            openFolderButton = new Button
            {
                Text = "Open &folder",
                Location = new Point(ClientSize.Width - 292, 40),
                Size = new Size(96, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            openFolderButton.Click += delegate { OpenSelectedFolder(); };

            fingerprintButton = new Button
            {
                Text = "&Fingerprint",
                Location = new Point(ClientSize.Width - 188, 40),
                Size = new Size(86, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            fingerprintButton.Click += delegate { StartFingerprint(); };

            checksumButton = new Button
            {
                Text = "&SHA-256",
                Location = new Point(ClientSize.Width - 94, 40),
                Size = new Size(84, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            checksumButton.Click += delegate { ComputeChecksum(); };

            list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false
            };
            list.Columns.Add("Assembly", 190);
            list.Columns.Add("Version", 80);
            list.Columns.Add("Target", 100);
            list.Columns.Add("Size", 80, HorizontalAlignment.Right);
            list.Columns.Add("Types", 60, HorizontalAlignment.Right);
            list.Columns.Add("Obfuscation", 90, HorizontalAlignment.Right);
            list.Columns.Add("Path", 380);
            list.DoubleClick += delegate { RevealSelected(); };
            list.SelectedIndexChanged += delegate { OnSelectionChanged(); };
            list.KeyDown += OnListKeyDown;

            Panel detailsPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 160,
                Padding = new Padding(8, 4, 8, 4)
            };

            Label detailsLabel = new Label
            {
                Text = "Details",
                Dock = DockStyle.Top,
                Height = 18,
                ForeColor = SystemColors.GrayText
            };

            details = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9f),
                Dock = DockStyle.Fill,
                BackColor = SystemColors.Window
            };

            detailsPanel.Controls.Add(details);
            detailsPanel.Controls.Add(detailsLabel);

            status = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 20,
                ForeColor = SystemColors.GrayText,
                Text = "Choose a folder and press Scan."
            };

            top.Controls.Add(folderLabel);
            top.Controls.Add(folderBox);
            top.Controls.Add(browseButton);
            top.Controls.Add(scanButton);
            top.Controls.Add(cancelButton);
            top.Controls.Add(recursiveBox);
            top.Controls.Add(searchLabel);
            top.Controls.Add(searchBox);
            top.Controls.Add(saveButton);
            top.Controls.Add(openFolderButton);
            top.Controls.Add(fingerprintButton);
            top.Controls.Add(checksumButton);

            // Docking is applied from the last added control backwards, so adding the fill
            // control first leaves it between the top strip and the bottom panes.
            Controls.Add(list);
            Controls.Add(detailsPanel);
            Controls.Add(status);
            Controls.Add(top);

            searchTimer = new System.Windows.Forms.Timer();
            searchTimer.Interval = 220;
            searchTimer.Tick += delegate
            {
                searchTimer.Stop();
                ApplyFilter();
            };

            if (Directory.Exists(Environment.CurrentDirectory))
            {
                folderBox.Text = Environment.CurrentDirectory;
            }

            FillList(catalog.Entries);
            details.Text = catalog.FormatReport();
            UpdateIdleStatus();
        }

        /// <summary>
        /// Modeless entry point for the File menu: loads the default catalog (if it exists)
        /// and shows the window without starting a scan.
        /// </summary>
        internal static void ShowFor(IWin32Window owner)
        {
            AssemblyCatalog catalog = AssemblyCatalog.Load(AssemblyCatalog.DefaultFilePath);
            CatalogForm form = new CatalogForm(catalog);
            form.Show(owner);
        }

        /// <summary>
        /// Scans on the calling thread and fills the list. Used by <c>--screenshot</c> and
        /// by tests, which need the window fully populated before the first paint.
        /// </summary>
        internal void ScanForCapture(string folder)
        {
            string target = string.IsNullOrEmpty(folder)
                ? (folderBox.Text ?? string.Empty).Trim()
                : folder;
            folderBox.Text = target;

            if (!Directory.Exists(target))
            {
                status.Text = "Folder not found: " + target;
                return;
            }

            int token = ++generation;
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                catalog.Scan(target, recursiveBox.Checked, AssemblyCatalog.DefaultMaxFiles, null);
            }
            catch (Exception ex)
            {
                status.Text = "Scan failed: " + ex.Message;
                return;
            }
            watch.Stop();

            ApplyResults(token, target, watch.Elapsed);
        }

        /// <summary>Number of rows currently shown in the list (after the search filter).</summary>
        internal int VisibleRowCount
        {
            get { return list.Items.Count; }
        }

        /// <summary>
        /// Sets the search box and applies the filter immediately. Used by tests and the
        /// screenshot hook, where the debounce timer would never fire.
        /// </summary>
        internal void SearchForCapture(string query)
        {
            searchBox.Text = query ?? string.Empty;
            ApplyFilter();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Any worker still running will see a stale token and drop its result, and the
            // cancel flag stops the file loop at the next file.
            generation++;
            catalog.CancelRequested = true;
            base.OnFormClosing(e);
        }

        // ------------------------------------------------------------------
        // Commands
        // ------------------------------------------------------------------

        private void Browse()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Select the folder to index";
                if (Directory.Exists(folderBox.Text))
                {
                    dialog.SelectedPath = folderBox.Text;
                }

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    folderBox.Text = dialog.SelectedPath;
                    StartScan();
                }
            }
        }

        private void StartScan()
        {
            if (scanning)
            {
                return;
            }

            string folder = folderBox.Text == null ? string.Empty : folderBox.Text.Trim();
            if (!Directory.Exists(folder))
            {
                status.Text = "Folder not found: " + folder;
                return;
            }

            int token = ++generation;
            bool recursive = recursiveBox.Checked;
            Stopwatch watch = Stopwatch.StartNew();

            catalog.CancelRequested = false;
            scanning = true;
            lastProgressTick = Environment.TickCount;
            SetBusy(true);
            status.Text = "Scanning " + folder + "...";

            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                int added = 0;

                try
                {
                    added = catalog.Scan(folder, recursive, AssemblyCatalog.DefaultMaxFiles,
                        delegate(int seen, int managed)
                        {
                            PostProgress(token, folder, seen, managed, watch.Elapsed);
                        });
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                watch.Stop();
                TimeSpan elapsed = watch.Elapsed;
                Post(delegate { ApplyResults(token, folder, elapsed, added, error); });
            });
        }

        private void CancelScan()
        {
            catalog.CancelRequested = true;
            cancelButton.Enabled = false;
            status.Text = "Cancelling...";
        }

        private void SaveCatalog()
        {
            if (string.IsNullOrEmpty(catalog.FilePath))
            {
                status.Text = "No catalog path is configured.";
                return;
            }

            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                catalog.Save();
            }
            finally
            {
                Cursor = previous;
            }

            status.Text = string.Format(CultureInfo.InvariantCulture,
                "Saved {0} entries to {1}", catalog.Entries.Count, catalog.FilePath);
        }

        private void OpenSelectedFolder()
        {
            CatalogEntry entry = SelectedEntry();
            string folder = entry != null && !string.IsNullOrEmpty(entry.Path)
                ? Path.GetDirectoryName(entry.Path)
                : (folderBox.Text ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                status.Text = "Folder not found: " + (folder ?? string.Empty);
                return;
            }

            try
            {
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to open the folder '" + folder + "'.", ex);
            }
        }

        /// <summary>
        /// Runs the obfuscation fingerprint over the managed entries that do not have a
        /// score yet. This walks every method body, so it runs on a worker and reports
        /// progress; the result is written back into the list cells when it finishes.
        /// </summary>
        private void StartFingerprint()
        {
            if (scanning)
            {
                return;
            }

            int token = ++generation;
            Stopwatch watch = Stopwatch.StartNew();

            catalog.CancelRequested = false;
            scanning = true;
            SetBusy(true);
            status.Text = "Fingerprinting managed assemblies...";

            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                int scored = 0;

                try
                {
                    scored = catalog.ComputeObfuscationScores(0,
                        delegate(int examined, int done)
                        {
                            PostProgress(token, "fingerprint", examined, done, watch.Elapsed);
                        });
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                watch.Stop();
                TimeSpan elapsed = watch.Elapsed;
                int total = scored;
                Post(delegate { ApplyFingerprintResults(token, total, elapsed, error); });
            });
        }

        private void ApplyFingerprintResults(int token, int scored, TimeSpan elapsed, string error)
        {
            if (IsDisposed || token != generation)
            {
                return;
            }

            scanning = false;
            SetBusy(false);

            if (error != null)
            {
                status.Text = "Fingerprint failed: " + error;
                return;
            }

            ApplyFilter();
            status.Text = string.Format(CultureInfo.InvariantCulture,
                "Scored {0} assembly(ies) in {1:0.0} s", scored, elapsed.TotalSeconds);
        }

        private void ComputeChecksum()
        {
            CatalogEntry entry = SelectedEntry();
            if (entry == null)
            {
                status.Text = "Select an entry first.";
                return;
            }

            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                string digest = catalog.ComputeSha256(entry);
                if (digest == null)
                {
                    status.Text = "Unable to hash " + entry.Path;
                    return;
                }
                details.Text = Describe(entry);
                status.Text = "SHA-256: " + digest;
            }
            finally
            {
                Cursor = previous;
            }
        }

        // ------------------------------------------------------------------
        // Results and filtering
        // ------------------------------------------------------------------

        private void ApplyResults(int token, string folder, TimeSpan elapsed)
        {
            ApplyResults(token, folder, elapsed, -1, null);
        }

        private void ApplyResults(int token, string folder, TimeSpan elapsed, int added, string error)
        {
            if (IsDisposed || token != generation)
            {
                return;
            }

            scanning = false;
            SetBusy(false);

            if (error != null)
            {
                status.Text = "Scan failed: " + error;
                return;
            }

            ApplyFilter();
            details.Text = catalog.FormatReport();

            int managed = CountManaged(catalog.Entries);
            status.Text = string.Format(CultureInfo.InvariantCulture,
                "{0} file(s), {1} managed{2}  -  {3:0.0} s  -  {4}",
                catalog.Entries.Count, managed,
                added >= 0 ? " (+" + added.ToString(CultureInfo.InvariantCulture) + " this scan)" : string.Empty,
                elapsed.TotalSeconds, folder);

            if (list.Items.Count > 0)
            {
                list.Items[0].Selected = true;
                list.Items[0].Focused = true;
            }
        }

        private void ApplyFilter()
        {
            if (filling || scanning)
            {
                return;
            }

            string query = searchBox.Text == null ? string.Empty : searchBox.Text.Trim();
            List<CatalogEntry> matches = catalog.Search(query);
            FillList(matches);

            if (query.Length == 0)
            {
                UpdateIdleStatus();
            }
            else
            {
                status.Text = string.Format(CultureInfo.InvariantCulture,
                    "Showing {0} of {1} entries for '{2}'", matches.Count, catalog.Entries.Count, query);
            }

            if (matches.Count > 0)
            {
                list.Items[0].Selected = true;
                list.Items[0].Focused = true;
            }
            else
            {
                details.Text = catalog.FormatReport();
            }
        }

        private void UpdateIdleStatus()
        {
            int managed = CountManaged(catalog.Entries);
            status.Text = string.Format(CultureInfo.InvariantCulture,
                "{0} entries ({1} managed)  -  catalog: {2}",
                catalog.Entries.Count, managed,
                string.IsNullOrEmpty(catalog.FilePath) ? "(none)" : catalog.FilePath);
        }

        private static int CountManaged(List<CatalogEntry> source)
        {
            int managed = 0;
            if (source == null)
            {
                return managed;
            }

            foreach (CatalogEntry entry in source)
            {
                if (entry != null && entry.IsManaged)
                {
                    managed++;
                }
            }
            return managed;
        }

        private void FillList(List<CatalogEntry> source)
        {
            filling = true;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                if (source == null || source.Count == 0)
                {
                    return;
                }

                ListViewItem[] items = new ListViewItem[source.Count];
                int index = 0;
                foreach (CatalogEntry entry in source)
                {
                    if (entry == null)
                    {
                        continue;
                    }

                    ListViewItem item = new ListViewItem(entry.AssemblyName ?? string.Empty);
                    item.SubItems.Add(entry.Version ?? string.Empty);
                    item.SubItems.Add(string.IsNullOrEmpty(entry.TargetFramework) ? "-" : entry.TargetFramework);
                    item.SubItems.Add(VersionTimeline.FormatSize(entry.Size));
                    item.SubItems.Add(entry.TypeCount.ToString(CultureInfo.InvariantCulture));
                    item.SubItems.Add(entry.ObfuscationScore < 0
                        ? "-"
                        : entry.ObfuscationScore.ToString(CultureInfo.InvariantCulture));
                    item.SubItems.Add(entry.Path ?? string.Empty);
                    item.Tag = entry;
                    items[index++] = item;
                }

                if (index == items.Length)
                {
                    list.Items.AddRange(items);
                }
                else
                {
                    // A null entry slipped in: add the filled prefix only.
                    for (int i = 0; i < index; i++)
                    {
                        list.Items.Add(items[i]);
                    }
                }
            }
            finally
            {
                list.EndUpdate();
                filling = false;
            }
        }

        private void SetBusy(bool busy)
        {
            scanButton.Enabled = !busy;
            browseButton.Enabled = !busy;
            saveButton.Enabled = !busy;
            checksumButton.Enabled = !busy;
            fingerprintButton.Enabled = !busy;
            searchBox.Enabled = !busy;
            cancelButton.Enabled = busy;
        }

        private void RestartSearchTimer()
        {
            if (searchTimer == null)
            {
                return;
            }
            searchTimer.Stop();
            searchTimer.Start();
        }

        private void PostProgress(int token, string folder, int seen, int managed, TimeSpan elapsed)
        {
            // The scan reports every 100 files; the window only needs a handful of updates
            // per second, so the marshalling is throttled to avoid a flooded message queue.
            int now = Environment.TickCount;
            if (unchecked(now - lastProgressTick) < 120)
            {
                return;
            }
            lastProgressTick = now;

            Post(delegate
            {
                if (IsDisposed || token != generation)
                {
                    return;
                }
                status.Text = string.Format(CultureInfo.InvariantCulture,
                    "Scanning {0}: {1} file(s), {2} managed, {3:0.0} s...",
                    folder, seen, managed, elapsed.TotalSeconds);
            });
        }

        private void Post(MethodInvoker action)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(action);
                }
            }
            catch (Exception)
            {
                // The window was closed between the check and the marshal.
            }
        }

        // ------------------------------------------------------------------
        // Selection and details
        // ------------------------------------------------------------------

        private CatalogEntry SelectedEntry()
        {
            if (list.SelectedItems.Count == 0)
            {
                return null;
            }
            return list.SelectedItems[0].Tag as CatalogEntry;
        }

        private void OnSelectionChanged()
        {
            if (filling)
            {
                return;
            }

            CatalogEntry entry = SelectedEntry();
            details.Text = entry == null ? catalog.FormatReport() : Describe(entry);
        }

        private static string Describe(CatalogEntry entry)
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("path         : " + entry.Path);
            text.AppendLine("assembly     : " + entry.AssemblyName +
                            (string.IsNullOrEmpty(entry.Version) ? string.Empty : " " + entry.Version));
            text.AppendLine("target       : " + (string.IsNullOrEmpty(entry.TargetFramework) ? "unknown" : entry.TargetFramework));
            text.AppendLine("runtime      : " + (string.IsNullOrEmpty(entry.Runtime) ? "unknown" : entry.Runtime));
            text.AppendLine("culture      : " + (string.IsNullOrEmpty(entry.Culture) ? "neutral" : entry.Culture));
            text.AppendLine("public key   : " + (string.IsNullOrEmpty(entry.PublicKeyToken)
                ? (entry.IsSigned ? "(present)" : "none")
                : entry.PublicKeyToken));
            text.AppendLine("managed      : " + (entry.IsManaged ? "yes" : "no"));
            text.AppendLine("size         : " + VersionTimeline.FormatSize(entry.Size) +
                            " (" + entry.Size.ToString(CultureInfo.InvariantCulture) + " bytes)");
            text.AppendLine("modified     : " + (entry.Modified == DateTime.MinValue
                ? "unknown"
                : entry.Modified.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
            text.AppendLine("types        : " + entry.TypeCount.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("methods      : " + entry.MethodCount.ToString(CultureInfo.InvariantCulture));
            text.AppendLine("obfuscation  : " + (entry.ObfuscationScore < 0
                ? "not computed"
                : entry.ObfuscationScore.ToString(CultureInfo.InvariantCulture) + "/100"));
            text.AppendLine("sha256       : " + (string.IsNullOrEmpty(entry.Sha256)
                ? "not computed"
                : entry.Sha256));
            return text.ToString();
        }

        private void RevealSelected()
        {
            CatalogEntry entry = SelectedEntry();
            if (entry == null || string.IsNullOrEmpty(entry.Path))
            {
                return;
            }

            try
            {
                Process.Start("explorer.exe", "/select,\"" + entry.Path + "\"");
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to open Explorer for '" + entry.Path + "'.", ex);
            }
        }

        private void OnListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                RevealSelected();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                Close();
            }
        }

        private void OnFolderBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                StartScan();
            }
        }

        private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape && searchBox.Text.Length > 0)
            {
                e.SuppressKeyPress = true;
                searchBox.Text = string.Empty;
                ApplyFilter();
            }
        }
    }
}
