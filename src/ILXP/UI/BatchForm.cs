using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace ILXP.UI
{
    /// <summary>
    /// "Batch decompile folder" dialog. Picks a source folder, an output folder, a
    /// language and the handful of switches the command line exposes, then runs
    /// <see cref="BatchDecompiler"/> on a worker thread: one line per assembly, a progress
    /// bar while it runs and the same summary the <c>--batch</c> command prints.
    /// </summary>
    internal sealed class BatchForm : Form
    {
        private readonly TextBox sourceBox;
        private readonly TextBox outputBox;
        private readonly ComboBox languageBox;
        private readonly CheckBox recursiveBox;
        private readonly CheckBox skipFrameworkBox;
        private readonly CheckBox bodiesBox;
        private readonly CheckBox projectBox;
        private readonly NumericUpDown maxBox;
        private readonly Button startButton;
        private readonly ProgressBar progress;
        private readonly ListBox log;

        private Thread worker;
        private volatile bool running;

        public BatchForm()
        {
            Text = "Batch decompile folder";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(760, 520);
            MinimumSize = new Size(640, 420);
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.Sizable;

            Label sourceLabel = new Label
            {
                Text = "Source folder:",
                Location = new Point(8, 12),
                Size = new Size(90, 18)
            };
            sourceBox = new TextBox
            {
                Location = new Point(100, 9),
                Size = new Size(520, 22),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            Button browseSource = new Button
            {
                Text = "Browse...",
                Location = new Point(628, 8),
                Size = new Size(120, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            browseSource.Click += delegate { BrowseInto(sourceBox); };

            Label outputLabel = new Label
            {
                Text = "Output folder:",
                Location = new Point(8, 44),
                Size = new Size(90, 18)
            };
            outputBox = new TextBox
            {
                Location = new Point(100, 41),
                Size = new Size(520, 22),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            Button browseOutput = new Button
            {
                Text = "Browse...",
                Location = new Point(628, 40),
                Size = new Size(120, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            browseOutput.Click += delegate { BrowseInto(outputBox); };

            Label hint = new Label
            {
                Text = "Leave the output folder empty to write <source>\\ilxp-batch-<language>.",
                Location = new Point(100, 66),
                Size = new Size(600, 18),
                ForeColor = SystemColors.GrayText
            };

            Label languageLabel = new Label
            {
                Text = "Language:",
                Location = new Point(8, 94),
                Size = new Size(90, 18)
            };
            languageBox = new ComboBox
            {
                Location = new Point(100, 91),
                Size = new Size(110, 22),
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            languageBox.Items.AddRange(new object[] { "IL", "C#", "VB" });
            languageBox.SelectedIndex = 0;
            languageBox.SelectedIndexChanged += delegate { UpdateProjectEnabled(); };

            recursiveBox = new CheckBox
            {
                Text = "Recursive",
                Location = new Point(230, 92),
                Size = new Size(100, 20),
                Checked = true
            };
            skipFrameworkBox = new CheckBox
            {
                Text = "Skip framework",
                Location = new Point(336, 92),
                Size = new Size(130, 20)
            };
            bodiesBox = new CheckBox
            {
                Text = "Bodies",
                Location = new Point(472, 92),
                Size = new Size(90, 20)
            };

            projectBox = new CheckBox
            {
                Text = "Export project tree (C#/VB)",
                Location = new Point(100, 118),
                Size = new Size(210, 20)
            };
            Label maxLabel = new Label
            {
                Text = "Max assemblies (0 = all):",
                Location = new Point(330, 120),
                Size = new Size(150, 18)
            };
            maxBox = new NumericUpDown
            {
                Location = new Point(480, 117),
                Size = new Size(70, 22),
                Minimum = 0,
                Maximum = 100000,
                Value = 0
            };

            startButton = new Button
            {
                Text = "Start",
                Location = new Point(560, 114),
                Size = new Size(90, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            startButton.Click += delegate { StartBatch(); };
            Button closeButton = new Button
            {
                Text = "Close",
                Location = new Point(656, 114),
                Size = new Size(92, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            closeButton.Click += delegate { Close(); };

            progress = new ProgressBar
            {
                Location = new Point(8, 150),
                Size = new Size(740, 14),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Style = ProgressBarStyle.Blocks,
                Maximum = 100
            };

            log = new ListBox
            {
                Location = new Point(8, 172),
                Size = new Size(740, 336),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                HorizontalScrollbar = true,
                IntegralHeight = false,
                Font = new Font("Consolas", 9f)
            };

            Controls.Add(sourceLabel);
            Controls.Add(sourceBox);
            Controls.Add(browseSource);
            Controls.Add(outputLabel);
            Controls.Add(outputBox);
            Controls.Add(browseOutput);
            Controls.Add(hint);
            Controls.Add(languageLabel);
            Controls.Add(languageBox);
            Controls.Add(recursiveBox);
            Controls.Add(skipFrameworkBox);
            Controls.Add(bodiesBox);
            Controls.Add(projectBox);
            Controls.Add(maxLabel);
            Controls.Add(maxBox);
            Controls.Add(startButton);
            Controls.Add(closeButton);
            Controls.Add(progress);
            Controls.Add(log);

            UpdateProjectEnabled();
        }

        /// <summary>Pre-fills the source folder (the folder of the selected assembly, if any).</summary>
        public string SourceFolder
        {
            get { return sourceBox.Text; }
            set { sourceBox.Text = value ?? string.Empty; }
        }

        /// <summary>Language preselection: <c>"il"</c>, <c>"cs"</c> or <c>"vb"</c>.</summary>
        public string Language
        {
            get { return SelectedLanguage(); }
            set
            {
                switch (value)
                {
                    case "cs":
                        languageBox.SelectedIndex = 1;
                        break;
                    case "vb":
                        languageBox.SelectedIndex = 2;
                        break;
                    default:
                        languageBox.SelectedIndex = 0;
                        break;
                }
            }
        }

        private void BrowseInto(TextBox target)
        {
            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Select a folder";
                if (Directory.Exists(target.Text))
                {
                    dialog.SelectedPath = target.Text;
                }
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    target.Text = dialog.SelectedPath;
                }
            }
        }

        private string SelectedLanguage()
        {
            switch (languageBox.SelectedIndex)
            {
                case 1:
                    return "cs";
                case 2:
                    return "vb";
                default:
                    return "il";
            }
        }

        private void UpdateProjectEnabled()
        {
            projectBox.Enabled = languageBox.SelectedIndex != 0;
            if (!projectBox.Enabled)
            {
                projectBox.Checked = false;
            }
        }

        private void StartBatch()
        {
            if (running)
            {
                return;
            }

            string source = sourceBox.Text.Trim();
            if (source.Length == 0 || !Directory.Exists(source))
            {
                MessageBox.Show(this, "Select a source folder that exists.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            BatchOptions options = new BatchOptions();
            options.SourceFolder = source;
            options.OutputFolder = outputBox.Text.Trim();
            options.Language = SelectedLanguage();
            options.Recursive = recursiveBox.Checked;
            options.SkipFramework = skipFrameworkBox.Checked;
            options.Bodies = bodiesBox.Checked;
            options.ProjectExport = projectBox.Checked;
            options.MaxAssemblies = (int)maxBox.Value;

            log.Items.Clear();
            startButton.Enabled = false;
            progress.Style = ProgressBarStyle.Marquee;
            running = true;

            worker = new Thread(delegate()
            {
                BatchReport report = null;
                string error = null;
                try
                {
                    report = BatchDecompiler.Run(options, delegate(BatchItem item)
                    {
                        PostItem(item, source);
                    });
                    BatchDecompiler.WriteIndex(report, options);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Log.Error("Batch decompile failed.", ex);
                }
                PostFinished(report, error);
            });
            worker.IsBackground = true;
            worker.Name = "ILXP batch decompile";
            worker.Start();
        }

        private void PostItem(BatchItem item, string sourceRoot)
        {
            string line = FormatLine(item, sourceRoot);
            Post(delegate { AppendLine(line); });
        }

        private void PostFinished(BatchReport report, string error)
        {
            Post(delegate
            {
                running = false;
                progress.Style = ProgressBarStyle.Blocks;
                progress.Value = 100;
                startButton.Enabled = true;

                if (error != null)
                {
                    AppendLine("error: " + error);
                    return;
                }
                if (report == null)
                {
                    return;
                }

                AppendLine(string.Empty);
                foreach (string line in report.Format().Replace("\r", string.Empty).Split('\n'))
                {
                    AppendLine(line);
                }
                if (!string.IsNullOrEmpty(report.OutputFolder))
                {
                    AppendLine("index: " + Path.Combine(report.OutputFolder, "index.md"));
                }
            });
        }

        /// <summary>Runs UI work posted from the worker; silently drops it when the form is gone.</summary>
        private void Post(MethodInvoker action)
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }
            try
            {
                BeginInvoke(action);
            }
            catch (Exception)
            {
                // The form was closed between the check and the call.
            }
        }

        private void AppendLine(string line)
        {
            if (IsDisposed)
            {
                return;
            }
            log.Items.Add(line);
            log.TopIndex = Math.Max(0, log.Items.Count - 1);
        }

        private static string FormatLine(BatchItem item, string sourceRoot)
        {
            string name = item.SourcePath ?? string.Empty;
            if (!string.IsNullOrEmpty(sourceRoot) &&
                name.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(sourceRoot.Length).TrimStart('\\', '/');
            }
            if (name.Length > 48)
            {
                name = "..." + name.Substring(name.Length - 45);
            }

            if (!item.Success)
            {
                return item.StatusText.PadRight(4) + "  " + name.PadRight(48) + " " + (item.Error ?? string.Empty);
            }

            return item.StatusText.PadRight(4) + "  " + name.PadRight(48) + " " +
                   item.Types.ToString(CultureInfo.InvariantCulture).PadLeft(5) + " types  " +
                   item.Methods.ToString(CultureInfo.InvariantCulture).PadLeft(6) + " methods  " +
                   item.Milliseconds.ToString(CultureInfo.InvariantCulture).PadLeft(6) + " ms";
        }
    }
}
