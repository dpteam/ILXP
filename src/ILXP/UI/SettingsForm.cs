using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using ILXP.Music;

namespace ILXP.UI
{
    /// <summary>
    /// Settings dialog. The layout follows the settings pages of ILSpy and dnSpy: a list of
    /// categories on the left, the options of the selected category on the right.
    ///
    /// Options are declared once (see <see cref="BuildOptions"/>) and rendered on demand, so
    /// adding a setting is a single entry. Values are applied to <see cref="AppSettings"/>
    /// when the dialog is confirmed.
    /// </summary>
    internal sealed class SettingsForm : Form
    {
        /// <summary>One option: it renders itself and reports how to apply its value.</summary>
        private sealed class Option
        {
            public string Category;
            public Func<Control> Create;
        }

        private readonly ListBox categories;
        private readonly Panel page;
        private readonly List<Option> options = new List<Option>();
        private readonly List<Action> pendingApplies = new List<Action>();

        // State of the Import page. The controls are recreated whenever the category is
        // rendered, so they are reset in RenderCategory.
        private SettingsMigrationReport lastPreview;
        private string lastPreviewFile;
        private List<string> lastPreviewSources;
        private CheckedListBox importSources;
        private ListView importRows;
        private Label importStatus;
        private Button importApply;

        public SettingsForm()
        {
            Text = "Settings";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(620, 430);

            categories = new ListBox
            {
                Location = new Point(12, 12),
                Size = new Size(170, 366),
                IntegralHeight = false,
                BorderStyle = BorderStyle.FixedSingle
            };
            categories.SelectedIndexChanged += delegate { RenderCategory(); };

            page = new Panel
            {
                Location = new Point(194, 12),
                Size = new Size(414, 366),
                AutoScroll = true,
                BorderStyle = BorderStyle.FixedSingle
            };

            Button ok = new Button
            {
                Location = new Point(452, 390),
                Size = new Size(75, 28),
                Text = "OK",
                DialogResult = DialogResult.OK
            };
            Button cancel = new Button
            {
                Location = new Point(533, 390),
                Size = new Size(75, 28),
                Text = "Cancel",
                DialogResult = DialogResult.Cancel
            };
            Button reset = new Button
            {
                Location = new Point(12, 390),
                Size = new Size(130, 28),
                Text = "Reset to defaults"
            };

            ok.Click += OnOk;
            reset.Click += OnReset;
            AcceptButton = ok;
            CancelButton = cancel;

            Controls.Add(categories);
            Controls.Add(page);
            Controls.Add(ok);
            Controls.Add(cancel);
            Controls.Add(reset);

            BuildOptions();
            foreach (string category in Categories)
            {
                categories.Items.Add(category);
            }
            if (categories.Items.Count > 0)
            {
                categories.SelectedIndex = 0;
            }
        }

        private static readonly string[] Categories =
        {
            "General", "Tree", "Output", "Music", "Advanced", "Import"
        };

        // ------------------------------------------------------------------
        // Option declarations
        // ------------------------------------------------------------------

        private void BuildOptions()
        {
            // ---------------- General ----------------
            AddCheck("General", "Recursive folders",
                "Load every subfolder when a folder is opened.",
                delegate { return AppSettings.Default.RecursiveFolders; },
                delegate(bool value) { AppSettings.Default.RecursiveFolders = value; });

            AddCheck("General", "Restore the last session",
                "Reopen the last assembly and select the last node on startup.",
                delegate { return true; },
                delegate(bool value) { /* always on: the session restore is part of the UX */ });

            AddStorage("General");

            // ---------------- Tree ----------------
            AddCheck("Tree", "Lazy references",
                "Resolve referenced assemblies only when a reference node is expanded. " +
                "Turning this off makes deep expansion much slower.",
                delegate { return AppSettings.Default.LazyReferences; },
                delegate(bool value) { AppSettings.Default.LazyReferences = value; });

            AddNumber("Tree", "Default expand depth (0-9)",
                "Used by View → Expand to depth. 0 collapses everything, 9 expands all levels.",
                0, 9,
                delegate { return Math.Max(0, Math.Min(9, AppSettings.Default.TreeExpandDepth)); },
                delegate(int value) { AppSettings.Default.TreeExpandDepth = value; });

            AddCheck("Tree", "Show the loading overlay",
                "Display the animated overlay while an assembly is being read.",
                delegate { return AppSettings.Default.ShowLoadingOverlay; },
                delegate(bool value) { AppSettings.Default.ShowLoadingOverlay = value; });

            // ---------------- Output ----------------
            AddChoice("Output", "Default language",
                "Writer used when an assembly is opened.",
                new[] { "IL", "C#", "Visual Basic" },
                delegate
                {
                    int index = AppSettings.Default.SelectedLanguage;
                    return index < 0 || index > 2 ? 0 : index;
                },
                delegate(int index) { AppSettings.Default.SelectedLanguage = index; });

            AddChoice("Output", "Output dialect",
                "Language / toolchain profile for generated source.",
                DialectNames(),
                delegate
                {
                    OutputDialect dialect = OutputDialect.FromId(AppSettings.Default.DecompilerTarget);
                    return dialect == null ? -1 : IndexOfDialect(dialect);
                },
                delegate(int index)
                {
                    OutputDialect dialect = index >= 0 && index < OutputDialect.All.Count
                        ? OutputDialect.All[index]
                        : null;
                    AppSettings.Default.DecompilerTarget = dialect == null ? "auto" : dialect.Id;
                });

            // ---------------- Music ----------------
            AddCheck("Music", "Play music in the About box",
                "Start the selected tune when the About box opens.",
                delegate { return AppSettings.Default.MusicEnabled; },
                delegate(bool value) { AppSettings.Default.MusicEnabled = value; });

            AddTrack("Music", "Default tune",
                "Tune played when the About box opens.");

            AddNumber("Music", "Volume (%)",
                "Playback volume, 0-100.",
                0, 100,
                delegate { return (int)Math.Round(AppSettings.Default.MusicVolume * 100); },
                delegate(int value) { AppSettings.Default.MusicVolume = value / 100f; });

            // ---------------- Advanced ----------------
            AddInfo("Advanced", "Settings file", AppSettings.Default.SettingsPath);
            AddInfo("Advanced", "Log file", DescribeLogFile());
            AddInfo("Advanced", "Import from ILSpy / dnSpy",
                "Handled by the Import category: it reads ILSpy.xml and the dnSpy *.xml " +
                "files, previews the mapping and applies only the options ILXP knows.");

            // ---------------- Import ----------------
            AddImport("Import");
        }

        /// <summary>Full path of the log file the logger writes, or a short note when there is none.</summary>
        private static string DescribeLogFile()
        {
            string directory = Log.CurrentLogDirectory;
            return string.IsNullOrEmpty(directory)
                ? "Logging is disabled (no writable folder)."
                : Path.Combine(directory, "ILXP.log");
        }

        private static string[] DialectNames()
        {
            List<string> names = new List<string>();
            foreach (OutputDialect dialect in OutputDialect.All)
            {
                names.Add(dialect.DisplayName);
            }
            return names.ToArray();
        }

        private static int IndexOfDialect(OutputDialect dialect)
        {
            for (int i = 0; i < OutputDialect.All.Count; i++)
            {
                if (OutputDialect.All[i].Id == dialect.Id)
                {
                    return i;
                }
            }
            return -1;
        }

        // ------------------------------------------------------------------
        // Declarative helpers
        // ------------------------------------------------------------------

        private void AddCheck(string category, string title, string description,
            Func<bool> get, Action<bool> set)
        {
            options.Add(new Option
            {
                Category = category,
                Create = delegate
                {
                    CheckBox box = new CheckBox
                    {
                        Text = title,
                        Checked = get(),
                        Location = new Point(12, 0),
                        Size = new Size(380, 22)
                    };
                    pendingApplies.Add(delegate { set(box.Checked); });
                    return Wrap(box, description);
                }
            });
        }

        private void AddNumber(string category, string title, string description,
            int minimum, int maximum, Func<int> get, Action<int> set)
        {
            options.Add(new Option
            {
                Category = category,
                Create = delegate
                {
                    Label label = new Label
                    {
                        Text = title,
                        Location = new Point(12, 3),
                        Size = new Size(240, 20)
                    };
                    NumericUpDown numeric = new NumericUpDown
                    {
                        Location = new Point(260, 0),
                        Size = new Size(70, 24),
                        Minimum = minimum,
                        Maximum = maximum,
                        Value = Math.Max(minimum, Math.Min(maximum, get()))
                    };
                    pendingApplies.Add(delegate { set((int)numeric.Value); });

                    Panel container = Wrap(label, description);
                    numeric.Location = new Point(260, 0);
                    container.Controls.Add(numeric);
                    return container;
                }
            });
        }

        private void AddChoice(string category, string title, string description,
            string[] items, Func<int> get, Action<int> set)
        {
            options.Add(new Option
            {
                Category = category,
                Create = delegate
                {
                    Label label = new Label
                    {
                        Text = title,
                        Location = new Point(12, 3),
                        Size = new Size(240, 20)
                    };
                    ComboBox combo = new ComboBox
                    {
                        Location = new Point(260, 0),
                        Size = new Size(140, 24),
                        DropDownStyle = ComboBoxStyle.DropDownList
                    };
                    combo.Items.AddRange(items);
                    int index = get();
                    combo.SelectedIndex = index >= 0 && index < combo.Items.Count ? index : 0;
                    pendingApplies.Add(delegate { set(combo.SelectedIndex); });

                    Panel container = Wrap(label, description);
                    container.Controls.Add(combo);
                    return container;
                }
            });
        }

        private void AddTrack(string category, string title, string description)
        {
            options.Add(new Option
            {
                Category = category,
                Create = delegate
                {
                    Label label = new Label
                    {
                        Text = title,
                        Location = new Point(12, 3),
                        Size = new Size(240, 20)
                    };
                    ComboBox combo = new ComboBox
                    {
                        Location = new Point(260, 0),
                        Size = new Size(140, 24),
                        DropDownStyle = ComboBoxStyle.DropDownList
                    };
                    foreach (MusicTrack track in MusicLibrary.BuiltIn)
                    {
                        combo.Items.Add(track);
                    }
                    MusicTrack selected = MusicLibrary.Find(AppSettings.Default.MusicTrack);
                    if (selected != null)
                    {
                        combo.SelectedItem = selected;
                    }
                    else if (combo.Items.Count > 0)
                    {
                        combo.SelectedIndex = 0;
                    }

                    pendingApplies.Add(delegate
                    {
                        MusicTrack track = combo.SelectedItem as MusicTrack;
                        if (track != null)
                        {
                            AppSettings.Default.MusicTrack = track.Id;
                        }
                    });

                    Panel container = Wrap(label, description);
                    container.Controls.Add(combo);
                    return container;
                }
            });
        }

        private void AddInfo(string category, string title, string description)
        {
            options.Add(new Option
            {
                Category = category,
                Create = delegate
                {
                    Label label = new Label
                    {
                        Text = title,
                        Location = new Point(12, 0),
                        Size = new Size(380, 20),
                        Font = new Font(Font, FontStyle.Bold)
                    };
                    return Wrap(label, description);
                }
            });
        }

        /// <summary>
        /// Import page: detected ILSpy / dnSpy files, a preview of the mapped rows and the
        /// portable .ilxp-settings export/import buttons. Apply is enabled only after a
        /// preview, so a single click can never write an unseen value.
        /// </summary>
        private void AddImport(string category)
        {
            options.Add(new Option
            {
                Category = category,
                Create = delegate { return CreateImportPanel(); }
            });
        }

        /// <summary>
        /// Read-only block that shows where the application stores its files and offers to
        /// open that folder. The paths come from the same resolvers the writers use, so the
        /// block also explains portable mode.
        /// </summary>
        private void AddStorage(string category)
        {
            options.Add(new Option
            {
                Category = category,
                Create = delegate { return CreateStoragePanel(); }
            });
        }

        private Panel CreateStoragePanel()
        {
            string settingsPath = AppSettings.Default.SettingsPath;
            string logDirectory = Log.CurrentLogDirectory;

            Panel container = new Panel { Size = new Size(384, 194) };

            Label title = new Label
            {
                Text = "Storage",
                Location = new Point(12, 0),
                Size = new Size(360, 20),
                Font = new Font(Font, FontStyle.Bold)
            };
            container.Controls.Add(title);

            Label description = new Label
            {
                Text = "Files are written here. Portable mode keeps everything next to the executable.",
                Location = new Point(12, 22),
                Size = new Size(360, 32),
                ForeColor = SystemColors.GrayText
            };
            container.Controls.Add(description);

            AddStorageRow(container, "Settings file", settingsPath, 56);
            AddStorageRow(container, "Log folder", logDirectory, 92);
            AddStorageRow(container, "Mode", PortableMode.DescribeSource(), 128);

            Button open = new Button
            {
                Text = "Open folder",
                Location = new Point(12, 166),
                Size = new Size(100, 24)
            };

            string folder = SettingsFolder(settingsPath);
            if (string.IsNullOrEmpty(folder))
            {
                open.Enabled = false;
            }
            else
            {
                string target = folder;
                open.Click += delegate { OpenStorageFolder(open, target); };
            }
            container.Controls.Add(open);

            return container;
        }

        /// <summary>One read-only "caption above value" row of the storage block.</summary>
        private void AddStorageRow(Panel container, string caption, string value, int y)
        {
            Label captionLabel = new Label
            {
                Text = caption,
                Location = new Point(12, y),
                Size = new Size(360, 16),
                ForeColor = SystemColors.GrayText
            };
            container.Controls.Add(captionLabel);

            Label valueLabel = new Label
            {
                Text = string.IsNullOrEmpty(value) ? "(unavailable)" : value,
                Location = new Point(12, y + 16),
                Size = new Size(360, 18),
                AutoEllipsis = true
            };
            container.Controls.Add(valueLabel);
        }

        /// <summary>Folder that holds the settings file, or null when the path is unusable.</summary>
        private static string SettingsFolder(string settingsPath)
        {
            try
            {
                return string.IsNullOrEmpty(settingsPath) ? null : Path.GetDirectoryName(settingsPath);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Opens the storage folder in Explorer. Any failure (locked-down shell, removed
        /// folder) disables the button instead of showing an error dialog.
        /// </summary>
        private static void OpenStorageFolder(Button button, string folder)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    Directory.CreateDirectory(folder);
                }
                using (Process.Start("explorer.exe", "\"" + folder + "\""))
                {
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to open the settings folder '" + folder + "'.", ex);
                try
                {
                    button.Enabled = false;
                }
                catch (Exception)
                {
                }
            }
        }

        // ------------------------------------------------------------------
        // Import page
        // ------------------------------------------------------------------

        private Panel CreateImportPanel()
        {
            Panel container = new Panel { Size = new Size(384, 334) };

            Label title = new Label
            {
                Text = "Import settings",
                Location = new Point(12, 0),
                Size = new Size(360, 20),
                Font = new Font(Font, FontStyle.Bold)
            };
            container.Controls.Add(title);

            Label description = new Label
            {
                Text = "Copy matching options from ILSpy or dnSpy, or move an ILXP settings " +
                    "file between machines. Nothing is written until Apply.",
                Location = new Point(12, 22),
                Size = new Size(360, 34),
                ForeColor = SystemColors.GrayText
            };
            container.Controls.Add(description);

            importSources = new CheckedListBox
            {
                Location = new Point(12, 60),
                Size = new Size(360, 62),
                CheckOnClick = true,
                IntegralHeight = false,
                BorderStyle = BorderStyle.FixedSingle
            };
            List<string> detected = SettingsMigration.DetectSources();
            for (int i = 0; i < detected.Count; i++)
            {
                importSources.Items.Add(detected[i], true);
            }
            container.Controls.Add(importSources);

            Button preview = new Button
            {
                Text = "Preview",
                Location = new Point(12, 128),
                Size = new Size(80, 26)
            };
            preview.Click += delegate { RunImportPreview(); };

            importApply = new Button
            {
                Text = "Apply",
                Location = new Point(98, 128),
                Size = new Size(80, 26),
                Enabled = false
            };
            importApply.Click += delegate { RunImportApply(); };

            Button export = new Button
            {
                Text = "Export settings...",
                Location = new Point(184, 128),
                Size = new Size(188, 26)
            };
            export.Click += delegate { RunExportSettings(); };

            Button import = new Button
            {
                Text = "Import settings...",
                Location = new Point(12, 160),
                Size = new Size(170, 26)
            };
            import.Click += delegate { RunImportSettingsFile(); };

            container.Controls.Add(preview);
            container.Controls.Add(importApply);
            container.Controls.Add(export);
            container.Controls.Add(import);

            importRows = new ListView
            {
                Location = new Point(12, 192),
                Size = new Size(360, 100),
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                MultiSelect = false,
                HideSelection = false
            };
            importRows.Columns.Add("Source", 56);
            importRows.Columns.Add("Key", 130);
            importRows.Columns.Add("Value", 80);
            importRows.Columns.Add("Mapped to", 90);
            container.Controls.Add(importRows);

            importStatus = new Label
            {
                Text = detected.Count == 0
                    ? "No ILSpy or dnSpy settings were found."
                    : "Check the files to read, then press Preview.",
                Location = new Point(12, 298),
                Size = new Size(360, 30),
                ForeColor = SystemColors.GrayText
            };
            container.Controls.Add(importStatus);

            return container;
        }

        /// <summary>Fills the read-only list with a preview of the checked source files.</summary>
        private void RunImportPreview()
        {
            if (importSources == null || importRows == null)
            {
                return;
            }

            List<string> selected = CheckedImportSources();
            if (selected.Count == 0)
            {
                SetImportStatus("No source file is selected.");
                return;
            }

            SettingsMigrationReport report = SettingsMigration.Import(AppSettings.Default, false, selected);
            ShowImportReport(report, null, selected);
            SetImportStatus("Preview: " + report.Mapped + " mapped, " + report.Skipped +
                " skipped. Nothing was written.");
        }

        /// <summary>Applies the values of the last preview after a confirmation.</summary>
        private void RunImportApply()
        {
            if (lastPreview == null)
            {
                SetImportStatus("Preview first.");
                return;
            }

            if (MessageBox.Show(this, "Apply the mapped settings now?", "Settings",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }

            SettingsMigrationReport report;
            if (lastPreviewFile != null)
            {
                report = SettingsMigration.ImportFile(AppSettings.Default, lastPreviewFile, true);
                ShowImportReport(report, lastPreviewFile, null);
            }
            else
            {
                List<string> selected = lastPreviewSources ?? CheckedImportSources();
                if (selected.Count == 0)
                {
                    SetImportStatus("No source file is selected.");
                    return;
                }
                report = SettingsMigration.Import(AppSettings.Default, true, selected);
                ShowImportReport(report, null, selected);
            }

            SetImportStatus("Applied " + report.Applied + " of " + report.Items.Count +
                " values; " + report.Skipped + " skipped.");
            lastPreview = null;
            if (importApply != null)
            {
                importApply.Enabled = false;
            }
        }

        /// <summary>Exports every ILXP setting to a portable .ilxp-settings file.</summary>
        private void RunExportSettings()
        {
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Export ILXP settings";
                dialog.Filter = "ILXP settings (*" + SettingsMigration.FileExtension + ")|*" +
                    SettingsMigration.FileExtension + "|All files (*.*)|*.*";
                dialog.FileName = "ILXP" + SettingsMigration.FileExtension;
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                string error;
                if (SettingsMigration.TryExport(AppSettings.Default, dialog.FileName, out error))
                {
                    SetImportStatus("Exported settings to " + dialog.FileName + ".");
                }
                else
                {
                    SetImportStatus("Export failed: " + error);
                }
            }
        }

        /// <summary>Previews a portable settings file; Apply then imports it.</summary>
        private void RunImportSettingsFile()
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Import ILXP settings";
                dialog.Filter = "ILXP settings (*" + SettingsMigration.FileExtension + ")|*" +
                    SettingsMigration.FileExtension + "|All files (*.*)|*.*";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                SettingsMigrationReport report =
                    SettingsMigration.ImportFile(AppSettings.Default, dialog.FileName, false);
                ShowImportReport(report, dialog.FileName, null);
                SetImportStatus("Preview: " + report.Mapped + " mapped, " + report.Skipped +
                    " skipped. Press Apply to write them.");
            }
        }

        /// <summary>Replaces the list contents with the rows of a report.</summary>
        private void ShowImportReport(SettingsMigrationReport report, string file, List<string> sources)
        {
            lastPreview = report;
            lastPreviewFile = file;
            lastPreviewSources = sources;

            if (importRows != null)
            {
                importRows.BeginUpdate();
                try
                {
                    importRows.Items.Clear();
                    for (int i = 0; i < report.Items.Count; i++)
                    {
                        ImportedSetting item = report.Items[i];
                        ListViewItem row = new ListViewItem(item.Source ?? string.Empty);
                        row.SubItems.Add(item.Key ?? string.Empty);
                        row.SubItems.Add(item.Value ?? string.Empty);
                        row.SubItems.Add(item.MappedTo ?? "(unmapped)");
                        if (item.MappedTo == null)
                        {
                            row.ForeColor = SystemColors.GrayText;
                        }
                        importRows.Items.Add(row);
                    }
                }
                finally
                {
                    importRows.EndUpdate();
                }
            }

            if (importApply != null)
            {
                importApply.Enabled = report.Mapped > 0;
            }
        }

        private List<string> CheckedImportSources()
        {
            List<string> selected = new List<string>();
            if (importSources == null)
            {
                return selected;
            }
            for (int i = 0; i < importSources.Items.Count; i++)
            {
                if (importSources.GetItemChecked(i))
                {
                    string path = importSources.Items[i] as string;
                    if (!string.IsNullOrEmpty(path))
                    {
                        selected.Add(path);
                    }
                }
            }
            return selected;
        }

        private void SetImportStatus(string text)
        {
            if (importStatus != null)
            {
                importStatus.Text = text;
            }
        }

        /// <summary>Selects a category by name; used by the headless screenshot mode.</summary>
        internal void SelectCategoryForCapture(string category)
        {
            for (int i = 0; i < categories.Items.Count; i++)
            {
                if (string.Equals(categories.Items[i] as string, category, StringComparison.OrdinalIgnoreCase))
                {
                    categories.SelectedIndex = i;
                    return;
                }
            }
        }

        /// <summary>Runs the preview on the Import page and returns the number of rows.</summary>
        internal int PreviewForCapture()
        {
            if (importRows == null)
            {
                return 0;
            }
            RunImportPreview();
            return importRows.Items.Count;
        }

        /// <summary>Builds a fixed-height container with a title control and a description.</summary>
        private Panel Wrap(Control titleControl, string description)
        {
            Panel container = new Panel { Size = new Size(384, 58) };
            titleControl.Location = new Point(0, 0);
            container.Controls.Add(titleControl);

            Label descriptionLabel = new Label
            {
                Text = description,
                Location = new Point(12, 24),
                Size = new Size(360, 32),
                ForeColor = SystemColors.GrayText
            };
            container.Controls.Add(descriptionLabel);
            return container;
        }

        // ------------------------------------------------------------------
        // Rendering and applying
        // ------------------------------------------------------------------

        private void RenderCategory()
        {
            string category = categories.SelectedItem as string;
            page.SuspendLayout();
            try
            {
                page.Controls.Clear();
                pendingApplies.Clear();

                // The Import controls belong to the page that is about to be rebuilt.
                lastPreview = null;
                lastPreviewFile = null;
                lastPreviewSources = null;
                importSources = null;
                importRows = null;
                importStatus = null;
                importApply = null;

                int y = 10;
                foreach (Option option in options)
                {
                    if (option.Category != category)
                    {
                        continue;
                    }

                    Control control = option.Create();
                    control.Location = new Point(10, y);
                    page.Controls.Add(control);
                    y += control.Height + 6;
                }
            }
            finally
            {
                page.ResumeLayout();
            }
        }

        private void OnOk(object sender, EventArgs e)
        {
            foreach (Action apply in pendingApplies)
            {
                try
                {
                    apply();
                }
                catch (Exception ex)
                {
                    Log.Warn("Unable to apply a setting.", ex);
                }
            }
            AppSettings.Default.Save();
        }

        private void OnReset(object sender, EventArgs e)
        {
            if (MessageBox.Show(this, "Reset every setting to its default value?", "Settings",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                return;
            }

            AppSettings.Default.ResetToDefaults();
            AppSettings.Default.Save();
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
