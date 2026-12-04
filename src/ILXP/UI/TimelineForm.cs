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
    /// Folder view of assembly versions: scans a tree, groups same-named assemblies and shows
    /// every version side by side. The scan runs on a ThreadPool worker so the window stays
    /// responsive; the generation counter makes a result from an outdated scan harmless.
    /// </summary>
    internal sealed class TimelineForm : Form
    {
        private readonly TextBox folderBox;
        private readonly Button browseButton;
        private readonly Button scanButton;
        private readonly CheckBox singlesBox;
        private readonly Button compareButton;
        private readonly Button openFolderButton;
        private readonly ListView list;
        private readonly TextBox details;
        private readonly Label status;
        private readonly string assemblyName;

        private List<List<TimelineEntry>> groups;
        private int generation;
        private bool filling;

        /// <summary>Creates the dialog without scanning; call <see cref="LoadSynchronously"/> or show it.</summary>
        internal TimelineForm(string folder, string assemblyName)
        {
            this.assemblyName = assemblyName ?? string.Empty;

            Text = "Version timeline";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(900, 620);
            MinimumSize = new Size(760, 460);
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.Sizable;
            KeyPreview = true;

            // The width has to be final before the children are added: anchoring is
            // resolved against the parent's current size, and a docked panel starts out
            // 200 px wide, which would push every Anchor.Right control off the screen.
            Panel top = new Panel { Dock = DockStyle.Top, Height = 74, Width = ClientSize.Width };

            Label folderLabel = new Label
            {
                Text = "Folder:",
                Location = new Point(8, 12),
                AutoSize = true
            };

            folderBox = new TextBox
            {
                Location = new Point(58, 9),
                Width = ClientSize.Width - 58 - 180,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Text = folder ?? string.Empty
            };

            browseButton = new Button
            {
                Text = "&Browse...",
                Location = new Point(ClientSize.Width - 172, 7),
                Size = new Size(80, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            browseButton.Click += delegate { Browse(); };

            scanButton = new Button
            {
                Text = "&Scan",
                Location = new Point(ClientSize.Width - 86, 7),
                Size = new Size(78, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            scanButton.Click += delegate { StartScan(); };

            singlesBox = new CheckBox
            {
                Text = "Include single-version names",
                Location = new Point(58, 44),
                Size = new Size(190, 22)
            };

            compareButton = new Button
            {
                Text = "Compare with previous",
                Location = new Point(258, 40),
                Size = new Size(170, 26),
                Enabled = false
            };
            compareButton.Click += delegate { CompareSelected(); };

            openFolderButton = new Button
            {
                Text = "Open folder",
                Location = new Point(436, 40),
                Size = new Size(110, 26)
            };
            openFolderButton.Click += delegate { OpenFolder(); };

            list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false
            };
            list.Columns.Add("Assembly", 190);
            list.Columns.Add("Version", 90);
            list.Columns.Add("Target", 130);
            list.Columns.Add("Modified", 130);
            list.Columns.Add("Size", 80, HorizontalAlignment.Right);
            list.Columns.Add("Obfuscation", 90, HorizontalAlignment.Right);
            list.DoubleClick += delegate { RevealSelected(); };
            list.SelectedIndexChanged += delegate { OnSelectionChanged(); };
            list.KeyDown += OnListKeyDown;

            Panel detailsPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 170,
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
            top.Controls.Add(singlesBox);
            top.Controls.Add(compareButton);
            top.Controls.Add(openFolderButton);

            // Docking is applied from the last added control backwards, so adding the fill
            // control first leaves it between the top strip and the bottom panes.
            Controls.Add(list);
            Controls.Add(detailsPanel);
            Controls.Add(status);
            Controls.Add(top);
        }

        /// <summary>
        /// Modeless entry point for the menu: shows the window and scans in the background.
        /// </summary>
        internal static void ShowFor(IWin32Window owner, string folder, string assemblyName)
        {
            TimelineForm form = new TimelineForm(folder, assemblyName);
            form.Show(owner);
            form.StartScan();
        }

        /// <summary>Scans on the calling thread (used by <c>--screenshot</c> and tests).</summary>
        internal void LoadSynchronously()
        {
            string folder = folderBox.Text == null ? string.Empty : folderBox.Text.Trim();
            if (!Directory.Exists(folder))
            {
                status.Text = "Folder not found: " + folder;
                return;
            }

            int token = ++generation;
            scanButton.Enabled = false;
            try
            {
                List<List<TimelineEntry>> result =
                    VersionTimeline.Scan(folder, singlesBox.Checked, VersionTimeline.DefaultMaxFiles);
                ApplyResults(token, folder, result, null);
            }
            catch (Exception ex)
            {
                ApplyResults(token, folder, null, ex.Message);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Any worker still running will see a stale token and drop its result.
            generation++;
            base.OnFormClosing(e);
        }

        private void Browse()
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Select the folder to scan for assembly versions";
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
            string folder = folderBox.Text == null ? string.Empty : folderBox.Text.Trim();
            if (!Directory.Exists(folder))
            {
                status.Text = "Folder not found: " + folder;
                return;
            }

            int token = ++generation;
            bool includeSingles = singlesBox.Checked;

            groups = null;
            filling = true;
            list.Items.Clear();
            filling = false;
            details.Text = string.Empty;
            compareButton.Enabled = false;
            scanButton.Enabled = false;
            status.Text = "Scanning " + folder + "...";

            ThreadPool.QueueUserWorkItem(delegate
            {
                List<List<TimelineEntry>> result = null;
                string error = null;
                try
                {
                    result = VersionTimeline.Scan(folder, includeSingles, VersionTimeline.DefaultMaxFiles);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                try
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke((MethodInvoker)delegate { ApplyResults(token, folder, result, error); });
                    }
                }
                catch (Exception)
                {
                    // The window was closed between the check and the marshal.
                }
            });
        }

        private void ApplyResults(int token, string folder, List<List<TimelineEntry>> result, string error)
        {
            if (IsDisposed || token != generation)
            {
                return;
            }

            scanButton.Enabled = true;

            if (error != null)
            {
                status.Text = "Scan failed: " + error;
                return;
            }

            if (result == null)
            {
                result = new List<List<TimelineEntry>>();
            }

            groups = Filter(result);
            FillList(groups);

            int entries = 0;
            int multiple = 0;
            foreach (List<TimelineEntry> group in groups)
            {
                entries += group.Count;
                if (VersionTimeline.DistinctVersionCount(group) > 1)
                {
                    multiple++;
                }
            }

            status.Text = string.Format(CultureInfo.InvariantCulture,
                "{0} name(s), {1} file(s), {2} with more than one version  \u2014  {3}",
                groups.Count, entries, multiple, folder);

            if (list.Items.Count > 0)
            {
                list.Items[0].Selected = true;
                list.Items[0].Focused = true;
            }
        }

        /// <summary>
        /// Keeps only groups that match the assembly name passed by the caller; falls back to a
        /// substring match and finally to the whole result when nothing matches.
        /// </summary>
        private List<List<TimelineEntry>> Filter(List<List<TimelineEntry>> source)
        {
            if (string.IsNullOrEmpty(assemblyName))
            {
                return source;
            }

            List<List<TimelineEntry>> exact = new List<List<TimelineEntry>>();
            List<List<TimelineEntry>> partial = new List<List<TimelineEntry>>();

            foreach (List<TimelineEntry> group in source)
            {
                if (group.Count == 0)
                {
                    continue;
                }

                string name = group[0].Name ?? string.Empty;
                if (string.Equals(name, assemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    exact.Add(group);
                }
                else if (name.IndexOf(assemblyName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    partial.Add(group);
                }
            }

            if (exact.Count > 0)
            {
                return exact;
            }
            if (partial.Count > 0)
            {
                return partial;
            }
            return source;
        }

        private void FillList(List<List<TimelineEntry>> source)
        {
            filling = true;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (List<TimelineEntry> group in source)
                {
                    foreach (TimelineEntry entry in group)
                    {
                        ListViewItem item = new ListViewItem(entry.Name ?? string.Empty);
                        item.SubItems.Add(entry.Version == null ? "?" : entry.Version.ToString());
                        item.SubItems.Add(string.IsNullOrEmpty(entry.TargetFramework) ? "-" : entry.TargetFramework);
                        item.SubItems.Add(entry.Modified == DateTime.MinValue
                            ? "-"
                            : entry.Modified.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                        item.SubItems.Add(VersionTimeline.FormatSize(entry.Size));
                        item.SubItems.Add(entry.ObfuscationScore < 0
                            ? "-"
                            : entry.ObfuscationScore.ToString(CultureInfo.InvariantCulture));
                        item.Tag = entry;
                        list.Items.Add(item);
                    }
                }
            }
            finally
            {
                list.EndUpdate();
                filling = false;
            }
        }

        private void OnSelectionChanged()
        {
            if (filling)
            {
                return;
            }

            TimelineEntry entry = SelectedEntry();
            if (entry == null)
            {
                details.Text = groups == null ? string.Empty : VersionTimeline.FormatReport(groups);
                compareButton.Enabled = false;
                return;
            }

            if (entry.ObfuscationScore < 0)
            {
                int score = VersionTimeline.ComputeObfuscationScore(entry);
                if (score >= 0)
                {
                    UpdateObfuscationCell(entry, score);
                }
            }

            details.Text = Describe(entry);
            compareButton.Enabled = FindPrevious(entry) != null;
        }

        private void UpdateObfuscationCell(TimelineEntry entry, int score)
        {
            foreach (ListViewItem item in list.Items)
            {
                if (ReferenceEquals(item.Tag, entry))
                {
                    item.SubItems[5].Text = score.ToString(CultureInfo.InvariantCulture);
                    break;
                }
            }
        }

        private string Describe(TimelineEntry entry)
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("path        : " + entry.Path);
            text.AppendLine("assembly    : " + entry.Name +
                            (entry.Version == null ? string.Empty : " " + entry.Version));
            text.AppendLine("target      : " + (string.IsNullOrEmpty(entry.TargetFramework)
                ? "unknown"
                : entry.TargetFramework));
            text.AppendLine("modified    : " + (entry.Modified == DateTime.MinValue
                ? "unknown"
                : entry.Modified.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)));
            text.AppendLine("size        : " + VersionTimeline.FormatSize(entry.Size) +
                            " (" + entry.Size.ToString(CultureInfo.InvariantCulture) + " bytes)");
            text.AppendLine("obfuscation : " + (entry.ObfuscationScore < 0
                ? "not computed"
                : entry.ObfuscationScore.ToString(CultureInfo.InvariantCulture) + "/100"));
            return text.ToString();
        }

        private TimelineEntry SelectedEntry()
        {
            if (list.SelectedItems.Count == 0)
            {
                return null;
            }
            return list.SelectedItems[0].Tag as TimelineEntry;
        }

        /// <summary>Previous version of the same assembly, or null for the oldest entry.</summary>
        private TimelineEntry FindPrevious(TimelineEntry entry)
        {
            if (entry == null || groups == null)
            {
                return null;
            }

            foreach (List<TimelineEntry> group in groups)
            {
                int index = group.IndexOf(entry);
                if (index > 0)
                {
                    return group[index - 1];
                }
                if (index == 0)
                {
                    return null;
                }
            }
            return null;
        }

        private void CompareSelected()
        {
            TimelineEntry right = SelectedEntry();
            TimelineEntry left = FindPrevious(right);
            if (left == null || right == null)
            {
                return;
            }

            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                string summary = VersionTimeline.Compare(left, right);
                details.Text =
                    "comparing " + left.Path + Environment.NewLine +
                    "     with " + right.Path + Environment.NewLine + Environment.NewLine +
                    (summary == null
                        ? "Comparison is not available for these files."
                        : summary);
            }
            finally
            {
                Cursor = previous;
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

        private void RevealSelected()
        {
            TimelineEntry entry = SelectedEntry();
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

        private void OpenFolder()
        {
            string folder = folderBox.Text == null ? string.Empty : folderBox.Text.Trim();
            if (!Directory.Exists(folder))
            {
                status.Text = "Folder not found: " + folder;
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
    }
}
