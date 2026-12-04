using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace ILXP
{
    /// <summary>
    /// Read-only view of a <see cref="DependencyGraph"/>: a tree of the references, a flat
    /// list with the per-assembly counters and a details pane. Missing assemblies are red,
    /// version mismatches orange and cycle-closing references purple, in both panes.
    /// </summary>
    internal sealed class DependencyMapForm : Form
    {
        private static readonly Color MissingColor = Color.FromArgb(198, 40, 40);
        private static readonly Color MismatchColor = Color.FromArgb(239, 108, 0);
        private static readonly Color CycleColor = Color.FromArgb(106, 27, 154);
        private static readonly Color RootColor = Color.FromArgb(21, 101, 192);

        private const int MaxTreeDepth = 64;

        private readonly DependencyGraph graph;
        private readonly ListView list;
        private readonly TreeView tree;
        private readonly TextBox details;
        private readonly TextBox filterBox;
        private readonly Label status;

        private bool filling;

        /// <summary>Creates the dialog and fills every pane from the graph.</summary>
        internal DependencyMapForm(DependencyGraph graph)
        {
            this.graph = graph ?? new DependencyGraph();

            Text = "Dependency map" + DescribeRoots(this.graph);
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(980, 640);
            MinimumSize = new Size(780, 480);
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.Sizable;
            KeyPreview = true;

            // The width has to be final before anchored children are added: anchoring is
            // resolved against the parent's current size.
            Panel top = new Panel { Dock = DockStyle.Top, Height = 42, Width = ClientSize.Width };

            Label filterLabel = new Label
            {
                Text = "Filter:",
                Location = new Point(8, 13),
                AutoSize = true
            };

            filterBox = new TextBox
            {
                Location = new Point(58, 10),
                Width = ClientSize.Width - 58 - 260,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            filterBox.TextChanged += delegate { FillList(); };

            Button copyDot = new Button
            {
                Text = "Copy &DOT",
                Location = new Point(ClientSize.Width - 248, 8),
                Size = new Size(100, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            copyDot.Click += delegate { CopyDot(); };

            Button save = new Button
            {
                Text = "&Save report...",
                Location = new Point(ClientSize.Width - 140, 8),
                Size = new Size(132, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                FlatStyle = FlatStyle.System
            };
            save.Click += delegate { SaveReport(); };

            top.Controls.Add(filterLabel);
            top.Controls.Add(filterBox);
            top.Controls.Add(copyDot);
            top.Controls.Add(save);

            tree = new TreeView
            {
                Dock = DockStyle.Fill,
                HideSelection = false,
                ShowLines = true,
                ShowRootLines = true,
                Indent = 18,
                Font = new Font("Consolas", 9f)
            };
            tree.AfterSelect += delegate { OnTreeSelectionChanged(); };

            list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false
            };
            list.Columns.Add("Assembly", 165);
            list.Columns.Add("Version", 80);
            list.Columns.Add("Depth", 48, HorizontalAlignment.Right);
            list.Columns.Add("Outgoing", 62, HorizontalAlignment.Right);
            list.Columns.Add("Incoming", 62, HorizontalAlignment.Right);
            list.Columns.Add("Status", 108);
            list.SelectedIndexChanged += delegate { OnListSelectionChanged(); };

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

            Panel detailsPanel = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(6, 2, 6, 4)
            };
            detailsPanel.Controls.Add(details);
            detailsPanel.Controls.Add(detailsLabel);

            SplitContainer right = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                Size = new Size(520, 560),
                SplitterDistance = 300,
                SplitterWidth = 5
            };
            right.Panel1.Controls.Add(list);
            right.Panel2.Controls.Add(detailsPanel);

            SplitContainer main = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                Size = new Size(960, 560),
                SplitterDistance = 430,
                SplitterWidth = 5
            };
            main.Panel1.Controls.Add(tree);
            main.Panel2.Controls.Add(right);

            status = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 22,
                ForeColor = SystemColors.GrayText,
                Padding = new Padding(6, 3, 6, 0)
            };

            // Docking is applied from the last added control backwards, so the fill control
            // goes in first and stays between the top strip and the status line.
            Controls.Add(main);
            Controls.Add(status);
            Controls.Add(top);

            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    Close();
                }
            };

            FillList();
            FillTree();
            if (tree.Nodes.Count == 0)
            {
                ShowSummary();
            }
        }

        /// <summary>Modeless entry point for the menu.</summary>
        internal static void ShowFor(IWin32Window owner, DependencyGraph graph)
        {
            DependencyMapForm form = new DependencyMapForm(graph);
            form.Show(owner);
        }

        /// <summary>Selects an assembly by name; used by <c>--screenshot</c> and by tests.</summary>
        internal void SelectForCapture(string assemblyName)
        {
            if (string.IsNullOrEmpty(assemblyName))
            {
                if (list.Items.Count > 0)
                {
                    list.Items[0].Selected = true;
                    list.Items[0].Focused = true;
                }
                return;
            }

            ListViewItem exact = null;
            ListViewItem partial = null;
            foreach (ListViewItem item in list.Items)
            {
                string text = item.Text ?? string.Empty;
                if (string.Equals(text, assemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    exact = item;
                    break;
                }
                if (partial == null && text.IndexOf(assemblyName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    partial = item;
                }
            }

            ListViewItem selected = exact ?? partial;
            if (selected == null)
            {
                return;
            }

            selected.Selected = true;
            selected.Focused = true;
            selected.EnsureVisible();

            TreeNode node = FindTreeNode(tree.Nodes, selected.Tag as DependencyNode);
            if (node != null)
            {
                tree.SelectedNode = node;
                node.EnsureVisible();
            }
        }

        private static string DescribeRoots(DependencyGraph source)
        {
            if (source == null || source.Roots.Count == 0)
            {
                return string.Empty;
            }
            if (source.Roots.Count == 1)
            {
                return " - " + source.Roots[0].Display;
            }
            return " - " + source.Roots.Count.ToString(CultureInfo.InvariantCulture) + " roots";
        }

        // ------------------------------------------------------------------
        // Tree
        // ------------------------------------------------------------------

        private void FillTree()
        {
            filling = true;
            tree.BeginUpdate();
            try
            {
                tree.Nodes.Clear();
                HashSet<DependencyNode> expanded = new HashSet<DependencyNode>();
                foreach (DependencyNode root in graph.Roots)
                {
                    tree.Nodes.Add(CreateTreeNode(root, expanded, 0));
                }
            }
            finally
            {
                tree.EndUpdate();
                filling = false;
            }

            if (tree.Nodes.Count > 0)
            {
                tree.Nodes[0].Expand();
                // Two levels show the shape of a normal application map; on a huge framework
                // graph they would only produce a wall of nodes.
                if (graph.Nodes.Count <= 100)
                {
                    foreach (TreeNode child in tree.Nodes[0].Nodes)
                    {
                        child.Expand();
                    }
                }
                tree.SelectedNode = tree.Nodes[0];
            }
        }

        private TreeNode CreateTreeNode(DependencyNode node, HashSet<DependencyNode> expanded, int level)
        {
            TreeNode treeNode = new TreeNode(NodeText(node));
            treeNode.Tag = node;
            if (node.IsMissing)
            {
                treeNode.ForeColor = MissingColor;
            }
            else if (node.Problem != null)
            {
                treeNode.ForeColor = MismatchColor;
            }
            else if (node.IsRoot)
            {
                treeNode.ForeColor = RootColor;
            }

            if (level >= MaxTreeDepth || !expanded.Add(node))
            {
                if (node.Outgoing.Count > 0)
                {
                    treeNode.Nodes.Add(new TreeNode("(shown above)"));
                }
                return treeNode;
            }

            foreach (DependencyEdge edge in node.Outgoing)
            {
                TreeNode child = CreateTreeNode(edge.To, expanded, level + 1);
                if (edge.IsCycle)
                {
                    child.Text = child.Text + "  [cycle]";
                    child.ForeColor = CycleColor;
                }
                else if (edge.VersionMismatch)
                {
                    child.Text = child.Text + "  [v mismatch: requested " + edge.RequestedVersion + "]";
                    if (!edge.To.IsMissing)
                    {
                        child.ForeColor = MismatchColor;
                    }
                }
                treeNode.Nodes.Add(child);
            }

            return treeNode;
        }

        private static string NodeText(DependencyNode node)
        {
            StringBuilder text = new StringBuilder(node.Display);
            if (node.IsMissing)
            {
                text.Append("  [missing]");
            }
            else if (node.Problem != null)
            {
                text.Append("  [unreadable]");
            }
            return text.ToString();
        }

        private static TreeNode FindTreeNode(TreeNodeCollection nodes, DependencyNode node)
        {
            if (node == null)
            {
                return null;
            }

            foreach (TreeNode candidate in nodes)
            {
                if (ReferenceEquals(candidate.Tag, node))
                {
                    return candidate;
                }
                TreeNode nested = FindTreeNode(candidate.Nodes, node);
                if (nested != null)
                {
                    return nested;
                }
            }
            return null;
        }

        private void OnTreeSelectionChanged()
        {
            if (filling)
            {
                return;
            }

            DependencyNode node = tree.SelectedNode == null ? null : tree.SelectedNode.Tag as DependencyNode;
            if (node == null)
            {
                return;
            }

            SelectListItem(node);
            ShowDetails(node);
        }

        // ------------------------------------------------------------------
        // List
        // ------------------------------------------------------------------

        private void FillList()
        {
            string filter = filterBox.Text == null ? string.Empty : filterBox.Text.Trim();

            filling = true;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (DependencyNode node in graph.Nodes)
                {
                    if (filter.Length > 0 &&
                        node.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        (node.Path == null || node.Path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        continue;
                    }

                    ListViewItem item = new ListViewItem(node.Name ?? string.Empty);
                    item.SubItems.Add(string.IsNullOrEmpty(node.Version) ? "?" : node.Version);
                    item.SubItems.Add(node.Depth.ToString(CultureInfo.InvariantCulture));
                    item.SubItems.Add(node.Outgoing.Count.ToString(CultureInfo.InvariantCulture));
                    item.SubItems.Add(node.Incoming.Count.ToString(CultureInfo.InvariantCulture));
                    item.SubItems.Add(node.Status);
                    item.Tag = node;
                    item.ForeColor = node.IsMissing ? MissingColor : list.ForeColor;
                    list.Items.Add(item);
                }
            }
            finally
            {
                list.EndUpdate();
                filling = false;
            }

            UpdateStatus(filter);
        }

        private void SelectListItem(DependencyNode node)
        {
            if (node == null)
            {
                return;
            }

            filling = true;
            try
            {
                foreach (ListViewItem item in list.Items)
                {
                    if (ReferenceEquals(item.Tag, node))
                    {
                        item.Selected = true;
                        item.Focused = true;
                        item.EnsureVisible();
                        break;
                    }
                }
            }
            finally
            {
                filling = false;
            }
        }

        private void OnListSelectionChanged()
        {
            if (filling || list.SelectedItems.Count == 0)
            {
                return;
            }

            DependencyNode node = list.SelectedItems[0].Tag as DependencyNode;
            if (node == null)
            {
                return;
            }

            ShowDetails(node);
            TreeNode treeNode = FindTreeNode(tree.Nodes, node);
            if (treeNode != null)
            {
                tree.SelectedNode = treeNode;
            }
        }

        // ------------------------------------------------------------------
        // Details and status
        // ------------------------------------------------------------------

        private void ShowSummary()
        {
            details.Text =
                "graph     : " + (graph.Source ?? "(unknown)") + Environment.NewLine +
                string.Format(CultureInfo.InvariantCulture,
                    "limits    : depth {0}, {1} nodes", graph.MaxDepth, graph.MaxNodes) + Environment.NewLine +
                string.Format(CultureInfo.InvariantCulture,
                    "summary   : {0} {1}, {2} {3}, {4} missing, {5} {6}",
                    graph.Nodes.Count, graph.Nodes.Count == 1 ? "assembly" : "assemblies",
                    graph.EdgeCount, graph.EdgeCount == 1 ? "edge" : "edges",
                    graph.MissingCount,
                    graph.CycleCount, graph.CycleCount == 1 ? "cycle" : "cycles") +
                Environment.NewLine +
                "scope     : " + (graph.ExpandFramework
                    ? "framework assemblies expanded"
                    : "framework assemblies listed, not expanded") +
                Environment.NewLine + Environment.NewLine +
                "Select an assembly to see its references." + Environment.NewLine +
                "Red = missing, orange = version mismatch, purple = cycle.";
        }

        private void ShowDetails(DependencyNode node)
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("assembly  : " + node.Display);
            text.AppendLine("path      : " + (node.Path ?? "(not found)"));
            text.AppendLine("depth     : " + node.Depth.ToString(CultureInfo.InvariantCulture) +
                            (node.IsRoot ? "  (root)" : string.Empty));
            text.AppendLine("status    : " + node.Status);
            if (node.Problem != null)
            {
                text.AppendLine("problem   : " + node.Problem);
            }
            text.AppendLine();

            text.AppendLine("outgoing  : " + node.Outgoing.Count.ToString(CultureInfo.InvariantCulture));
            foreach (DependencyEdge edge in node.Outgoing)
            {
                text.Append("  -> ").Append(edge.To.Display);
                if (edge.VersionMismatch)
                {
                    text.Append("  [v mismatch: requested ").Append(edge.RequestedVersion).Append(']');
                }
                if (edge.IsCycle)
                {
                    text.Append("  [cycle]");
                }
                if (edge.To.IsMissing)
                {
                    text.Append("  [missing]");
                }
                text.AppendLine();
            }

            text.AppendLine();
            text.AppendLine("incoming  : " + node.Incoming.Count.ToString(CultureInfo.InvariantCulture));
            foreach (DependencyEdge edge in node.Incoming)
            {
                text.Append("  <- ").Append(edge.From.Display).AppendLine();
            }

            details.Text = text.ToString();
        }

        private void UpdateStatus(string filter)
        {
            string text = string.Format(CultureInfo.InvariantCulture,
                "{0} {1}, {2} {3}, {4} missing, {5} {6}",
                graph.Nodes.Count, graph.Nodes.Count == 1 ? "assembly" : "assemblies",
                graph.EdgeCount, graph.EdgeCount == 1 ? "edge" : "edges",
                graph.MissingCount,
                graph.CycleCount, graph.CycleCount == 1 ? "cycle" : "cycles");

            if (!string.IsNullOrEmpty(filter))
            {
                text += string.Format(CultureInfo.InvariantCulture,
                    "   -   {0} of {1} shown", list.Items.Count, graph.Nodes.Count);
            }
            if (graph.Truncated)
            {
                text += "   -   node limit reached, graph incomplete";
            }
            status.Text = text;
        }

        // ------------------------------------------------------------------
        // Commands
        // ------------------------------------------------------------------

        private void CopyDot()
        {
            try
            {
                Clipboard.SetText(graph.ToDot());
            }
            catch (Exception ex)
            {
                Log.Warn("Unable to copy the dependency map as DOT.", ex);
            }
        }

        private void SaveReport()
        {
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Save the dependency map";
                dialog.Filter = "Text report (*.txt)|*.txt|Graphviz DOT (*.dot)|*.dot|All files (*.*)|*.*";
                dialog.FileName = "dependencies.txt";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                try
                {
                    bool dot = dialog.FileName.EndsWith(".dot", StringComparison.OrdinalIgnoreCase);
                    File.WriteAllText(dialog.FileName, dot ? graph.ToDot() : graph.FormatReport());
                    status.Text = "saved " + dialog.FileName;
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to save the dependency map.", ex);
                    MessageBox.Show(this, ex.Message, "Save report",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }
    }
}
