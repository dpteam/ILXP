using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace ILXP.UI
{
    /// <summary>
    /// Hex viewer for arbitrary files with a map of the PE, CLR and metadata structures.
    /// The dump is paged: only a few kilobytes around the cursor are ever put into the
    /// text box, so multi-megabyte assemblies open instantly.
    /// </summary>
    internal sealed class HexViewForm : Form
    {
        private const int PageRows = 256;

        private readonly HexDocument document;
        private readonly Panel topPanel;
        private readonly Panel hexPanel;
        private readonly Panel regionPanel;
        private readonly Panel detailsPanel;
        private readonly TextBox hexBox;
        private readonly VScrollBar scrollBar;
        private readonly ListView regionList;
        private readonly Label detailsLabel;
        private readonly TextBox offsetBox;
        private readonly CheckBox rvaBox;
        private readonly TextBox searchBox;
        private readonly Label statusLabel;

        private long cursorOffset;
        private long topRowShown = -1;
        private int rowsPerPage = PageRows;
        private long pendingOffset = -1;
        private bool updatingRegionList;

        /// <summary>Creates the viewer for an already parsed document.</summary>
        internal HexViewForm(HexDocument document)
        {
            this.document = document ?? HexDocument.FromBytes(new byte[0]);

            Text = "Hex viewer";
            if (!string.IsNullOrEmpty(this.document.SourcePath))
            {
                Text = Text + " - " + Path.GetFileName(this.document.SourcePath);
            }
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            KeyPreview = true;

            topPanel = new Panel { Height = 66 };
            hexPanel = new Panel();
            regionPanel = new Panel { Width = 320 };
            detailsPanel = new Panel { Height = 52 };

            Label offsetCaption = new Label
            {
                Text = "Go to offset",
                Location = new Point(8, 11),
                Size = new Size(76, 18)
            };

            offsetBox = new TextBox
            {
                Location = new Point(88, 8),
                Width = 110,
                Font = new Font("Consolas", 9.5f)
            };
            offsetBox.KeyDown += OnOffsetKeyDown;

            rvaBox = new CheckBox
            {
                Location = new Point(204, 9),
                Size = new Size(58, 22),
                Text = "RVA"
            };

            Button goButton = new Button
            {
                Location = new Point(264, 6),
                Size = new Size(66, 26),
                Text = "&Go",
                FlatStyle = FlatStyle.System
            };
            goButton.Click += delegate { GoFromBox(); };

            Label searchCaption = new Label
            {
                Text = "Search bytes",
                Location = new Point(348, 11),
                Size = new Size(82, 18)
            };

            searchBox = new TextBox
            {
                Location = new Point(432, 8),
                Width = 170,
                Font = new Font("Consolas", 9.5f)
            };
            searchBox.KeyDown += OnSearchKeyDown;

            Button searchButton = new Button
            {
                Location = new Point(608, 6),
                Size = new Size(70, 26),
                Text = "&Find",
                FlatStyle = FlatStyle.System
            };
            searchButton.Click += delegate { RunSearch(true); };

            Button nextButton = new Button
            {
                Location = new Point(684, 6),
                Size = new Size(70, 26),
                Text = "Find &next",
                FlatStyle = FlatStyle.System
            };
            nextButton.Click += delegate { RunSearch(true); };

            statusLabel = new Label
            {
                Location = new Point(8, 40),
                Size = new Size(900, 20),
                ForeColor = SystemColors.GrayText,
                Text = "Click a byte to inspect it, or jump to an offset, an RVA or a byte pattern."
            };

            topPanel.Controls.Add(offsetCaption);
            topPanel.Controls.Add(offsetBox);
            topPanel.Controls.Add(rvaBox);
            topPanel.Controls.Add(goButton);
            topPanel.Controls.Add(searchCaption);
            topPanel.Controls.Add(searchBox);
            topPanel.Controls.Add(searchButton);
            topPanel.Controls.Add(nextButton);
            topPanel.Controls.Add(statusLabel);

            hexBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                WordWrap = false,
                ScrollBars = ScrollBars.None,
                Font = new Font("Consolas", 9.5f),
                BackColor = SystemColors.Window,
                Dock = DockStyle.Fill,
                TabStop = true,
                ShortcutsEnabled = true
            };
            hexBox.MouseDown += OnHexMouseDown;
            hexBox.KeyDown += OnHexKeyDown;
            hexBox.MouseWheel += OnHexMouseWheel;

            scrollBar = new VScrollBar
            {
                Dock = DockStyle.Right,
                TabStop = false
            };
            scrollBar.Scroll += OnScroll;

            hexPanel.Controls.Add(hexBox);
            hexPanel.Controls.Add(scrollBar);

            Label regionCaption = new Label
            {
                Text = "Detected regions",
                Dock = DockStyle.Top,
                Height = 20,
                Padding = new Padding(4, 3, 0, 0)
            };

            regionList = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false,
                Font = new Font("Consolas", 9f)
            };
            regionList.Columns.Add("Region", 148);
            regionList.Columns.Add("Start", 74);
            regionList.Columns.Add("Size", 74);
            regionList.Resize += delegate { SizeRegionColumns(); };
            regionList.SelectedIndexChanged += OnRegionSelected;

            regionPanel.Controls.Add(regionList);
            regionPanel.Controls.Add(regionCaption);

            detailsLabel = new Label
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(6, 2, 6, 2),
                Font = new Font("Consolas", 9f),
                AutoEllipsis = true
            };
            detailsPanel.Controls.Add(detailsLabel);

            Controls.Add(topPanel);
            Controls.Add(hexPanel);
            Controls.Add(regionPanel);
            Controls.Add(detailsPanel);

            ClientSize = new Size(1120, 640);
            MinimumSize = new Size(820, 480);

            KeyDown += OnFormKeyDown;

            PopulateRegionList();
            LayoutChildren();
        }

        /// <summary>Opens the viewer for a file, reporting failures as a message box.</summary>
        internal static void ShowFor(IWin32Window owner, string path)
        {
            try
            {
                HexDocument document = HexDocument.Open(path);
                using (HexViewForm form = new HexViewForm(document))
                {
                    form.ShowDialog(owner);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Unable to open the hex viewer.", ex);
                MessageBox.Show(owner, ex.Message, "Hex viewer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>Moves the cursor; safe to call before the form is shown.</summary>
        internal void GoToOffsetForCapture(long offset)
        {
            if (IsHandleCreated)
            {
                GoToOffset(offset);
            }
            else
            {
                pendingOffset = offset;
            }
        }

        /// <summary>Cursor offset in the file.</summary>
        internal long CurrentOffset
        {
            get { return cursorOffset; }
        }

        /// <summary>Formatted dump row that contains the cursor.</summary>
        internal string CurrentRowText
        {
            get
            {
                if (document.Bytes == null || document.Bytes.Length == 0)
                {
                    return string.Empty;
                }
                int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
                long row = cursorOffset / rowBytes;
                return document.FormatRow(row * rowBytes);
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            LayoutChildren();
            EnsureRows();
            GoToOffset(pendingOffset >= 0 ? pendingOffset : 0);
            pendingOffset = -1;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (!IsHandleCreated)
            {
                return;
            }

            LayoutChildren();
            EnsureRows();
            AnchorToCursor();
        }

        private void LayoutChildren()
        {
            int width = ClientSize.Width;
            int height = ClientSize.Height;
            int topHeight = 66;
            int detailsHeight = 52;
            int regionWidth = Math.Min(360, Math.Max(220, width / 3));
            int middleHeight = Math.Max(120, height - topHeight - detailsHeight);

            topPanel.Bounds = new Rectangle(0, 0, width, topHeight);
            hexPanel.Bounds = new Rectangle(0, topHeight, Math.Max(160, width - regionWidth), middleHeight);
            regionPanel.Bounds = new Rectangle(width - regionWidth, topHeight, regionWidth, middleHeight);
            detailsPanel.Bounds = new Rectangle(0, height - detailsHeight, width, detailsHeight);
            SizeRegionColumns();
        }

        /// <summary>Keeps the region columns readable when the panel is resized.</summary>
        private void SizeRegionColumns()
        {
            int available = regionList.ClientSize.Width - 4;
            if (available <= 0)
            {
                return;
            }

            int start = 76;
            int size = 76;
            int label = available - start - size;
            if (label < 80)
            {
                label = 80;
            }
            if (regionList.Columns.Count == 3)
            {
                regionList.Columns[0].Width = label;
                regionList.Columns[1].Width = start;
                regionList.Columns[2].Width = size;
            }
        }

        private void EnsureRows()
        {
            int lineHeight = hexBox.Font.Height;
            if (lineHeight <= 0)
            {
                lineHeight = 16;
            }

            int available = hexBox.ClientSize.Height - 2;
            rowsPerPage = Math.Max(1, available / lineHeight);
            UpdateScrollBar();
        }

        private long TotalRows()
        {
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                return 0;
            }
            int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
            return (document.Bytes.Length + rowBytes - 1) / rowBytes;
        }

        private void UpdateScrollBar()
        {
            long totalRows = TotalRows();
            int maximum = totalRows > 0 ? (int)Math.Min(int.MaxValue - 1, totalRows - 1) : 0;
            scrollBar.Maximum = maximum;
            int large = Math.Max(1, rowsPerPage);
            if (large > maximum + 1)
            {
                large = maximum + 1;
            }
            scrollBar.LargeChange = large;
            scrollBar.SmallChange = 1;
            scrollBar.Enabled = totalRows > 1;
            if (scrollBar.Value > maximum)
            {
                scrollBar.Value = maximum;
            }
        }

        private void RenderPage()
        {
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                hexBox.Text = string.Empty;
                return;
            }

            int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
            long totalRows = TotalRows();
            long endRow = Math.Min(totalRows, topRowShown + rowsPerPage);
            StringBuilder text = new StringBuilder(rowsPerPage * (rowBytes * 4 + 24));

            for (long row = topRowShown; row < endRow; row++)
            {
                text.Append(document.FormatRow(row * rowBytes));
                text.Append("\r\n");
            }

            hexBox.Text = text.ToString();
        }

        private void GoToOffset(long offset)
        {
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                UpdateDetails();
                return;
            }

            if (offset < 0)
            {
                offset = 0;
            }
            if (offset >= document.Bytes.Length)
            {
                offset = document.Bytes.Length - 1;
            }

            cursorOffset = offset;
            int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
            long row = offset / rowBytes;
            int rows = Math.Max(1, rowsPerPage);
            long top = (row / rows) * rows;
            if (top != topRowShown || hexBox.TextLength == 0)
            {
                topRowShown = top;
                RenderPage();
            }

            int line = (int)(row - topRowShown);
            if (line >= 0 && line < rowsPerPage)
            {
                int lineStart = hexBox.GetFirstCharIndexFromLine(line);
                if (lineStart >= 0)
                {
                    int column = (int)(offset % rowBytes);
                    int index = lineStart + 10 + column * 3;
                    if (index + 2 <= hexBox.TextLength)
                    {
                        hexBox.SelectionStart = index;
                        hexBox.SelectionLength = 2;
                    }
                    else
                    {
                        hexBox.SelectionStart = lineStart;
                        hexBox.SelectionLength = 0;
                    }
                }
            }

            if (row <= int.MaxValue)
            {
                scrollBar.Value = (int)Math.Min(scrollBar.Maximum, Math.Max(scrollBar.Minimum, row));
            }
            UpdateDetails();
            SelectRegionAt(offset);
        }

        private void AnchorToCursor()
        {
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                RenderPage();
                return;
            }

            int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
            long row = cursorOffset / rowBytes;
            int rows = Math.Max(1, rowsPerPage);
            topRowShown = (row / rows) * rows;
            RenderPage();
            GoToOffset(cursorOffset);
        }

        private void ScrollToRow(long row)
        {
            long totalRows = TotalRows();
            if (totalRows <= 0)
            {
                return;
            }
            if (row < 0)
            {
                row = 0;
            }
            if (row > totalRows - 1)
            {
                row = totalRows - 1;
            }

            int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
            int rows = Math.Max(1, rowsPerPage);
            long top = (row / rows) * rows;
            if (top != topRowShown)
            {
                topRowShown = top;
                RenderPage();
            }

            cursorOffset = Math.Min(row * rowBytes, document.Bytes.Length - 1);
            GoToOffset(cursorOffset);
        }

        private void OnScroll(object sender, ScrollEventArgs e)
        {
            ScrollToRow(e.NewValue);
        }

        private void OnHexMouseWheel(object sender, MouseEventArgs e)
        {
            if (!scrollBar.Enabled)
            {
                return;
            }

            int step = Math.Max(1, rowsPerPage / 4) * Math.Sign(e.Delta);
            long row = cursorOffset / Math.Max(1, document.BytesPerRow);
            long next = row - step;
            if (next < 0)
            {
                next = 0;
            }
            ScrollToRow(next);
        }

        private void OnHexMouseDown(object sender, MouseEventArgs e)
        {
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                return;
            }

            hexBox.Focus();
            int charIndex = hexBox.GetCharIndexFromPosition(e.Location);
            int line = hexBox.GetLineFromCharIndex(charIndex);
            if (line < 0 || line >= rowsPerPage)
            {
                return;
            }

            int lineStart = hexBox.GetFirstCharIndexFromLine(line);
            int column = charIndex - lineStart;
            int byteColumn = 0;
            if (column >= 10)
            {
                byteColumn = (column - 10) / 3;
            }
            if (byteColumn < 0)
            {
                byteColumn = 0;
            }
            int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
            if (byteColumn > rowBytes - 1)
            {
                byteColumn = rowBytes - 1;
            }

            long offset = (topRowShown + line) * rowBytes + byteColumn;
            if (offset >= document.Bytes.Length)
            {
                offset = document.Bytes.Length - 1;
            }
            GoToOffset(offset);
        }

        private void OnHexKeyDown(object sender, KeyEventArgs e)
        {
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                return;
            }

            int rowBytes = document.BytesPerRow > 0 ? document.BytesPerRow : 16;
            long page = (long)Math.Max(1, rowsPerPage) * rowBytes;

            switch (e.KeyCode)
            {
                case Keys.Left:
                    GoToOffset(cursorOffset - 1);
                    e.SuppressKeyPress = true;
                    break;
                case Keys.Right:
                    GoToOffset(cursorOffset + 1);
                    e.SuppressKeyPress = true;
                    break;
                case Keys.Up:
                    GoToOffset(cursorOffset - rowBytes);
                    e.SuppressKeyPress = true;
                    break;
                case Keys.Down:
                    GoToOffset(cursorOffset + rowBytes);
                    e.SuppressKeyPress = true;
                    break;
                case Keys.PageUp:
                    GoToOffset(cursorOffset - page);
                    e.SuppressKeyPress = true;
                    break;
                case Keys.PageDown:
                    GoToOffset(cursorOffset + page);
                    e.SuppressKeyPress = true;
                    break;
                case Keys.Home:
                    GoToOffset(cursorOffset - (cursorOffset % rowBytes));
                    e.SuppressKeyPress = true;
                    break;
                case Keys.End:
                    GoToOffset(cursorOffset - (cursorOffset % rowBytes) + rowBytes - 1);
                    e.SuppressKeyPress = true;
                    break;
            }
        }

        private void OnFormKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.SuppressKeyPress = true;
                Close();
            }
            else if (e.KeyCode == Keys.F3)
            {
                e.SuppressKeyPress = true;
                RunSearch(true);
            }
        }

        private void OnOffsetKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                GoFromBox();
            }
        }

        private void OnSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                RunSearch(true);
            }
        }

        private void GoFromBox()
        {
            long value;
            if (!TryParseNumber(offsetBox.Text, out value))
            {
                statusLabel.Text = "Enter a decimal offset or a 0x hexadecimal offset.";
                return;
            }

            if (rvaBox.Checked)
            {
                if (value < 0 || value > uint.MaxValue)
                {
                    statusLabel.Text = "The RVA is out of range.";
                    return;
                }

                long mapped = document.RvaToFileOffset((uint)value);
                if (mapped < 0)
                {
                    statusLabel.Text = "RVA 0x" + value.ToString("X", CultureInfo.InvariantCulture) +
                                       " is not mapped to a file offset.";
                    return;
                }
                value = mapped;
            }

            GoToOffset(value);
            statusLabel.Text = "Went to 0x" + cursorOffset.ToString("X", CultureInfo.InvariantCulture) +
                               " (" + document.Describe(cursorOffset) + ")";
        }

        private void RunSearch(bool fromCursor)
        {
            byte[] pattern = HexDocument.ParsePattern(searchBox.Text);
            if (pattern == null || pattern.Length == 0)
            {
                statusLabel.Text = "Enter a byte pattern, for example 4D 5A, 4D5A or MZ.";
                return;
            }

            long start = fromCursor ? cursorOffset + 1 : 0;
            long found = document.FindNext(pattern, start);
            if (found < 0 && start > 0)
            {
                found = document.FindNext(pattern, 0);
            }

            if (found < 0)
            {
                statusLabel.Text = "The pattern was not found.";
                return;
            }

            statusLabel.Text = "Found " + pattern.Length + " byte(s) at 0x" +
                               found.ToString("X", CultureInfo.InvariantCulture) + ".";
            GoToOffset(found);
        }

        private void PopulateRegionList()
        {
            updatingRegionList = true;
            try
            {
                regionList.BeginUpdate();
                regionList.Items.Clear();
                for (int i = 0; i < document.Regions.Count; i++)
                {
                    HexRegion region = document.Regions[i];
                    ListViewItem item = new ListViewItem(region.Label);
                    item.SubItems.Add("0x" + region.Start.ToString("X", CultureInfo.InvariantCulture));
                    item.SubItems.Add("0x" + region.Length.ToString("X", CultureInfo.InvariantCulture));
                    item.Tag = region;
                    regionList.Items.Add(item);
                }
                regionList.EndUpdate();
            }
            finally
            {
                updatingRegionList = false;
            }
        }

        private void OnRegionSelected(object sender, EventArgs e)
        {
            if (updatingRegionList || regionList.SelectedItems.Count == 0)
            {
                return;
            }

            HexRegion region = regionList.SelectedItems[0].Tag as HexRegion;
            if (region != null)
            {
                GoToOffset(region.Start);
            }
        }

        private void SelectRegionAt(long offset)
        {
            if (updatingRegionList)
            {
                return;
            }

            int best = -1;
            long bestLength = long.MaxValue;
            for (int i = 0; i < regionList.Items.Count; i++)
            {
                HexRegion region = regionList.Items[i].Tag as HexRegion;
                if (region == null || !region.Contains(offset))
                {
                    continue;
                }
                if (region.Length < bestLength)
                {
                    bestLength = region.Length;
                    best = i;
                }
            }

            if (best < 0)
            {
                return;
            }

            updatingRegionList = true;
            try
            {
                regionList.Items[best].Selected = true;
                regionList.Items[best].Focused = true;
                regionList.EnsureVisible(best);
            }
            finally
            {
                updatingRegionList = false;
            }
        }

        private void UpdateDetails()
        {
            if (document.Bytes == null || document.Bytes.Length == 0)
            {
                detailsLabel.Text = "The file is empty.";
                return;
            }

            StringBuilder text = new StringBuilder();
            text.Append(document.Describe(cursorOffset));
            text.Append("    [offset 0x").Append(cursorOffset.ToString("X", CultureInfo.InvariantCulture));
            text.Append(" / ").Append(document.Bytes.Length).Append(" bytes]");

            HexRegion region = document.RegionAt(cursorOffset);
            if (region != null && !string.IsNullOrEmpty(region.Detail))
            {
                text.Append(Environment.NewLine);
                text.Append(region.Kind).Append(": ").Append(region.Detail);
            }

            detailsLabel.Text = text.ToString();
        }

        private static bool TryParseNumber(string text, out long value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            string body = text.Trim();
            bool hex = body.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (hex)
            {
                body = body.Substring(2);
            }
            if (body.Length == 0)
            {
                return false;
            }

            try
            {
                value = hex
                    ? long.Parse(body, NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : long.Parse(body, NumberStyles.Integer, CultureInfo.InvariantCulture);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
