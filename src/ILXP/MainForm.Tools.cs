using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Mono.Cecil;
using ILXP.UI;

namespace ILXP
{
    /// <summary>
    /// Analysis tools that work on whole assemblies: version comparison, preservation
    /// bundle export and the "health" report entry point.
    /// </summary>
    public sealed partial class MainForm
    {
        // ------------------------------------------------------------------
        // Call graph
        // ------------------------------------------------------------------

        private void OnCallGraph(object sender, EventArgs e)
        {
            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item == null)
            {
                MessageBox.Show(this, "Open an assembly first.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                CallGraphReport report = CallGraph.Build(item.Assembly);
                string content = "assembly      : " + item.Assembly.Name.FullName + Environment.NewLine +
                                 CallGraph.Format(report, 15);
                using (HealthForm form = new HealthForm(item.Assembly.Name.Name + " (call graph)", content))
                {
                    form.ShowDialog(this);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Unable to build the call graph.", ex);
                MessageBox.Show(this, ex.Message, "Call graph", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                Cursor = previous;
            }
        }

        /// <summary>
        /// Exports the selected assembly as a decompiled project: a project file, one source
        /// file per type, AssemblyInfo, resources and a README that states the limitations.
        /// </summary>
        private void OnExportProject(object sender, EventArgs e)
        {
            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item == null)
            {
                MessageBox.Show(this, "Open an assembly first.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Select the folder for the exported project";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                Cursor previous = Cursor;
                Cursor = Cursors.WaitCursor;
                try
                {
                    ProjectExportResult result = ProjectExporter.Export(item, dialog.SelectedPath,
                        "cs", true, null);
                    MessageBox.Show(this,
                        "Project written to:" + Environment.NewLine + result.OutputDirectory +
                        Environment.NewLine + Environment.NewLine + result.Summary(),
                        AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to export the project.", ex);
                    MessageBox.Show(this, ex.Message, "Export project", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    Cursor = previous;
                }
            }
        }

        // ------------------------------------------------------------------
        // Version timeline
        // ------------------------------------------------------------------

        /// <summary>
        /// Opens the timeline for the folder of the selected assembly (or the current
        /// directory when nothing is loaded), pre-filtered to that assembly's name.
        /// </summary>
        private void OnVersionTimeline(object sender, EventArgs e)
        {
            string folder = Environment.CurrentDirectory;
            string assemblyName = null;

            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item != null && !string.IsNullOrEmpty(item.FilePath))
            {
                folder = Path.GetDirectoryName(item.FilePath);
                assemblyName = item.Assembly.Name.Name;
            }

            try
            {
                TimelineForm.ShowFor(this, folder, assemblyName);
            }
            catch (Exception ex)
            {
                Log.Error("Unable to open the version timeline.", ex);
                MessageBox.Show(this, ex.Message, "Version timeline", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Writes a generated fixture assembly to a path chosen by the user. The same engine
        /// backs <c>--gen-fixture</c>, so the GUI and the command line stay in sync.
        /// </summary>
        private void OnGenerateFixture(object sender, EventArgs e)
        {
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Generate test fixture";
                dialog.Filter = "Assembly (*.dll)|*.dll";
                dialog.FileName = "Fixture.dll";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                Cursor previous = Cursor;
                Cursor = Cursors.WaitCursor;
                try
                {
                    FixtureOptions options = new FixtureOptions();
                    options.AssemblyName = Path.GetFileNameWithoutExtension(dialog.FileName);
                    string path = TestAssemblyGenerator.Generate(options, dialog.FileName);
                    List<string> members = TestAssemblyGenerator.ExpectedMembers(options);

                    MessageBox.Show(this,
                        "Fixture written to:" + Environment.NewLine + path +
                        Environment.NewLine + Environment.NewLine +
                        members.Count + " expected members.",
                        AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to generate a test fixture.", ex);
                    MessageBox.Show(this, ex.Message, "Generate test fixture",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    Cursor = previous;
                }
            }
        }

        // ------------------------------------------------------------------
        // Batch decompile
        // ------------------------------------------------------------------

        /// <summary>
        /// Opens the batch dialog, pre-filled with the folder of the selected assembly
        /// (or the current directory when nothing is loaded).
        /// </summary>
        private void OnBatchDecompile(object sender, EventArgs e)
        {
            string folder = Environment.CurrentDirectory;

            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item != null && !string.IsNullOrEmpty(item.FilePath))
            {
                folder = Path.GetDirectoryName(item.FilePath);
            }

            try
            {
                using (BatchForm form = new BatchForm())
                {
                    form.SourceFolder = folder;
                    form.ShowDialog(this);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Unable to open the batch dialog.", ex);
                MessageBox.Show(this, ex.Message, "Batch decompile", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Opens the dependency map of the selected assembly: the reference graph with missing
        /// assemblies highlighted, plus a DOT export.
        /// </summary>
        private void OnDependencyMap(object sender, EventArgs e)
        {
            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item == null)
            {
                MessageBox.Show(this, "Open an assembly first.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                DependencyGraph graph = DependencyMap.Build(item.FilePath,
                    DependencyMap.DefaultMaxDepth, DependencyMap.DefaultMaxNodes);
                DependencyMapForm.ShowFor(this, graph);
            }
            catch (Exception ex)
            {
                Log.Error("Unable to build the dependency map.", ex);
                MessageBox.Show(this, ex.Message, "Dependency map", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                Cursor = previous;
            }
        }

        // ------------------------------------------------------------------
        // Collection catalog
        // ------------------------------------------------------------------

        /// <summary>
        /// Opens the collection catalog window. The catalog itself lives next to the
        /// settings (%APPDATA%\ILXP\catalog.tsv, or next to the exe in portable mode) and
        /// the folder box starts at the current directory.
        /// </summary>
        private void OnCollectionCatalog(object sender, EventArgs e)
        {
            try
            {
                CatalogForm.ShowFor(this);
            }
            catch (Exception ex)
            {
                Log.Error("Unable to open the collection catalog.", ex);
                MessageBox.Show(this, ex.Message, "Collection catalog", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // ------------------------------------------------------------------
        // Hex viewer
        // ------------------------------------------------------------------

        /// <summary>Opens the hex viewer for the selected assembly.</summary>
        private void OnHexViewer(object sender, EventArgs e)
        {
            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item == null || string.IsNullOrEmpty(item.FilePath))
            {
                MessageBox.Show(this, "Open an assembly first.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            HexViewForm.ShowFor(this, item.FilePath);
        }

        // ------------------------------------------------------------------
        // Explain this method
        // ------------------------------------------------------------------

        /// <summary>
        /// Explains the selected method: every IL instruction, a pseudocode sketch and a
        /// plain-English summary. A type node explains its first method with a body; a
        /// property or event node explains its first accessor.
        /// </summary>
        private void OnExplainMethod(object sender, EventArgs e)
        {
            MethodDefinition method = SelectedMethod();
            if (method == null)
            {
                MessageBox.Show(this, "Select a method, property, event or type first.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                MethodExplanation explanation = MethodExplainer.Explain(method);
                ExplainForm.ShowFor(this, explanation);
            }
            catch (Exception ex)
            {
                Log.Error("Unable to explain the selected method.", ex);
                MessageBox.Show(this, ex.Message, "Explain method", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                Cursor = previous;
            }
        }

        /// <summary>Resolves the selected tree node to a method that can be explained.</summary>
        private MethodDefinition SelectedMethod()
        {
            TreeNode node = treeView.SelectedNode;
            if (node == null)
            {
                return null;
            }

            MethodDefinition method = node.Tag as MethodDefinition;
            if (method != null)
            {
                return method;
            }

            TypeDefinition type = node.Tag as TypeDefinition;
            if (type != null)
            {
                return FirstMethodWithBody(type);
            }

            PropertyDefinition property = node.Tag as PropertyDefinition;
            if (property != null)
            {
                return property.GetMethod ?? property.SetMethod;
            }

            EventDefinition @event = node.Tag as EventDefinition;
            if (@event != null)
            {
                return @event.AddMethod ?? @event.RemoveMethod;
            }

            return null;
        }

        /// <summary>The first method of a type that has a body (compiler-generated names last).</summary>
        private static MethodDefinition FirstMethodWithBody(TypeDefinition type)
        {
            MethodDefinition fallback = null;
            foreach (MethodDefinition method in type.Methods)
            {
                if (fallback == null)
                {
                    fallback = method;
                }
                if (!method.HasBody || LanguageWriter.IsCompilerGeneratedName(method.Name))
                {
                    continue;
                }
                return method;
            }
            return fallback;
        }

        // ------------------------------------------------------------------
        // Clean assembly (pass selection dialog)
        // ------------------------------------------------------------------

        /// <summary>
        /// Opens the clean dialog for the selected assembly. The dialog re-reads the file for
        /// every run, so the assembly that is open in the tree is never modified in place and
        /// the original file is never written to.
        /// </summary>
        private void OnCleanAssemblyDialog(object sender, EventArgs e)
        {
            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item == null || string.IsNullOrEmpty(item.FilePath))
            {
                MessageBox.Show(this, "Open an assembly first.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                CleanAssemblyForm.ShowFor(this, item.FilePath);
            }
            catch (Exception ex)
            {
                Log.Error("Unable to open the clean assembly dialog.", ex);
                MessageBox.Show(this, ex.Message, "Clean assembly", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // ------------------------------------------------------------------
        // Compare two assemblies
        // ------------------------------------------------------------------

        private void OnCompareAssemblies(object sender, EventArgs e)
        {
            string leftPath = null;
            string rightPath = null;

            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "Select the OLD version";
                dialog.Filter = "Assemblies (*.exe;*.dll)|*.exe;*.dll|All files (*.*)|*.*";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                leftPath = dialog.FileName;

                dialog.Title = "Select the NEW version";
                dialog.FileName = string.Empty;
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }
                rightPath = dialog.FileName;
            }

            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                AssemblyDefinition left = AssemblyLoader.Load(leftPath).Assembly;
                AssemblyDefinition right = AssemblyLoader.Load(rightPath).Assembly;
                DiffReport report = AssemblyDiff.Compare(left, right);

                string content = AssemblyDiff.Format(report);
                if (!report.HasChanges)
                {
                    content = content.TrimEnd() + Environment.NewLine + Environment.NewLine +
                              "The two assemblies are metadata-identical.";
                }

                using (HealthForm form = new HealthForm(
                    Path.GetFileName(leftPath) + "  ->  " + Path.GetFileName(rightPath), content))
                {
                    form.ShowDialog(this);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Unable to compare the assemblies.", ex);
                MessageBox.Show(this, ex.Message, "Compare assemblies", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                Cursor = previous;
            }
        }

        // ------------------------------------------------------------------
        // Preservation bundle
        // ------------------------------------------------------------------

        /// <summary>
        /// Writes a self-describing folder with the original bytes, IL, resources, health
        /// report and a manifest. This is the "data hoarding" export: everything needed to
        /// analyse the assembly later without the original machine.
        /// </summary>
        private void OnExportBundle(object sender, EventArgs e)
        {
            TreeNode node = treeView.SelectedNode;
            while (node != null && node.Parent != null)
            {
                node = node.Parent;
            }

            AssemblyItem item = node == null ? null : node.Tag as AssemblyItem;
            if (item == null)
            {
                MessageBox.Show(this, "Open an assembly first.", AppInfo.ProductName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Select the folder for the preservation bundle";
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                Cursor previous = Cursor;
                Cursor = Cursors.WaitCursor;
                try
                {
                    PreservationBundle.Result result = PreservationBundle.Export(item, dialog.SelectedPath);
                    MessageBox.Show(this,
                        "Bundle written to:" + Environment.NewLine + result.Directory +
                        Environment.NewLine + Environment.NewLine +
                        result.Files + " files, " + result.Bytes / 1024 + " KB",
                        AppInfo.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    Log.Error("Unable to export the preservation bundle.", ex);
                    MessageBox.Show(this, ex.Message, "Export bundle", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                finally
                {
                    Cursor = previous;
                }
            }
        }
    }
}
