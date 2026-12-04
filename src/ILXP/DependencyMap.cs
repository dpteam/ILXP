using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Mono.Cecil;

namespace ILXP
{
    /// <summary>One assembly in the dependency graph.</summary>
    internal sealed class DependencyNode
    {
        public DependencyNode()
        {
            Outgoing = new List<DependencyEdge>();
            Incoming = new List<DependencyEdge>();
        }

        /// <summary>Simple assembly name, without version or culture.</summary>
        public string Name;

        /// <summary>Version of the resolved file, or the requested version when it is missing.</summary>
        public string Version;

        /// <summary>Full path of the resolved file; null when the assembly is missing.</summary>
        public string Path;

        /// <summary>True when no file could be found for this reference.</summary>
        public bool IsMissing;

        /// <summary>True for the assemblies the map was built from.</summary>
        public bool IsRoot;

        /// <summary>References made by this assembly.</summary>
        public List<DependencyEdge> Outgoing;

        /// <summary>References to this assembly.</summary>
        public List<DependencyEdge> Incoming;

        /// <summary>Distance from the nearest root; 0 for the roots themselves.</summary>
        public int Depth;

        /// <summary>Why the file could not be read; null when it was read successfully.</summary>
        public string Problem;

        /// <summary>True when at least one reference to this assembly asked for another version.</summary>
        public bool HasVersionMismatch;

        /// <summary>"name version" - the form used by the report and the list.</summary>
        public string Display
        {
            get { return string.IsNullOrEmpty(Version) ? Name : Name + " " + Version; }
        }

        /// <summary>Short status for the UI: ok, missing, version mismatch or unreadable.</summary>
        public string Status
        {
            get
            {
                if (IsMissing)
                {
                    return "missing";
                }
                if (Problem != null)
                {
                    return "unreadable";
                }
                if (HasVersionMismatch)
                {
                    return "version mismatch";
                }
                return "ok";
            }
        }

        public override string ToString()
        {
            return Display;
        }
    }

    /// <summary>One reference from one assembly to another.</summary>
    internal sealed class DependencyEdge
    {
        /// <summary>The referencing assembly.</summary>
        public DependencyNode From;

        /// <summary>The referenced assembly.</summary>
        public DependencyNode To;

        /// <summary>True when a file was found for the target.</summary>
        public bool Resolved;

        /// <summary>The version the referencing assembly asked for, as text.</summary>
        public string RequestedVersion;

        /// <summary>True when the file was found but its version differs from the request.</summary>
        public bool VersionMismatch;

        /// <summary>True when this reference closes a cycle (target can reach the source).</summary>
        public bool IsCycle;
    }

    /// <summary>
    /// Result of the dependency walk: every assembly reachable from the roots, the references
    /// between them and the problems found on the way.
    /// </summary>
    internal sealed class DependencyGraph
    {
        public DependencyGraph()
        {
            Nodes = new List<DependencyNode>();
            Roots = new List<DependencyNode>();
            Warnings = new List<string>();
            CycleGroups = new List<List<DependencyNode>>();
        }

        /// <summary>Every assembly in the graph, in discovery (breadth-first) order.</summary>
        public List<DependencyNode> Nodes;

        /// <summary>The assemblies the map was built from.</summary>
        public List<DependencyNode> Roots;

        /// <summary>Number of distinct assemblies that could not be resolved.</summary>
        public int MissingCount;

        /// <summary>Number of references that close a cycle.</summary>
        public int CycleCount;

        /// <summary>True when the node limit stopped the walk before it was complete.</summary>
        public bool Truncated;

        /// <summary>True when framework assemblies were expanded as well.</summary>
        public bool ExpandFramework;

        /// <summary>Depth limit that produced the graph.</summary>
        public int MaxDepth;

        /// <summary>Node limit that produced the graph.</summary>
        public int MaxNodes;

        /// <summary>The analysed file, or a summary of the files for a multi-root map.</summary>
        public string Source;

        /// <summary>Non-fatal notes collected while building the graph.</summary>
        public List<string> Warnings { get; private set; }

        /// <summary>Strongly connected groups (one entry per cycle); empty when acyclic.</summary>
        public List<List<DependencyNode>> CycleGroups { get; private set; }

        /// <summary>Total number of distinct references.</summary>
        public int EdgeCount
        {
            get
            {
                int count = 0;
                foreach (DependencyNode node in Nodes)
                {
                    count += node.Outgoing.Count;
                }
                return count;
            }
        }

        /// <summary>Number of references whose resolved version differs from the request.</summary>
        public int MismatchCount
        {
            get
            {
                int count = 0;
                foreach (DependencyNode node in Nodes)
                {
                    foreach (DependencyEdge edge in node.Outgoing)
                    {
                        if (edge.VersionMismatch)
                        {
                            count++;
                        }
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// Renders the graph as an indented tree followed by the summary. Every assembly is
        /// expanded once; later occurrences are marked "(shown above)" so a diamond-shaped
        /// framework graph stays readable.
        /// </summary>
        public string FormatReport()
        {
            const int maxPrintDepth = 64;

            StringBuilder text = new StringBuilder();
            text.AppendLine("dependency map : " + (Source ?? "(unknown)"));
            text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "limits         : depth {0}, {1} nodes", MaxDepth, MaxNodes));
            text.AppendLine("scope          : " + (ExpandFramework
                ? "every assembly is expanded"
                : "framework assemblies are listed but not expanded (use --deep)"));
            text.AppendLine();

            HashSet<DependencyNode> expanded = new HashSet<DependencyNode>();
            foreach (DependencyNode root in Roots)
            {
                text.AppendLine(DescribeNode(root));
                if (!expanded.Add(root))
                {
                    continue;
                }
                foreach (DependencyEdge edge in root.Outgoing)
                {
                    AppendEdge(text, edge, "  ", expanded, 1, maxPrintDepth);
                }
            }
            text.AppendLine();

            text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "summary        : {0} {1}, {2} {3}, {4} missing, {5} {6}",
                Nodes.Count, Plural(Nodes.Count, "assembly", "assemblies"),
                EdgeCount, Plural(EdgeCount, "edge", "edges"),
                MissingCount,
                CycleCount, Plural(CycleCount, "cycle", "cycles")));
            List<DependencyNode> missing = new List<DependencyNode>();
            foreach (DependencyNode node in Nodes)
            {
                if (node.IsMissing)
                {
                    missing.Add(node);
                }
            }

            if (missing.Count > 0)
            {
                // Most-referenced first: the assembly everything else is waiting for is the
                // one worth fixing first.
                missing.Sort(delegate(DependencyNode a, DependencyNode b)
                {
                    int byCount = b.Incoming.Count.CompareTo(a.Incoming.Count);
                    if (byCount != 0)
                    {
                        return byCount;
                    }
                    return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });

                text.AppendLine();
                text.AppendLine("missing " + Plural(missing.Count, "assembly", "assemblies") + ":");
                foreach (DependencyNode node in missing)
                {
                    text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "  {0,4}  {1}", node.Incoming.Count, node.Display));
                }
            }

            List<string> warnings = CollectWarnings();
            if (warnings.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("warnings:");
                foreach (string warning in warnings)
                {
                    text.AppendLine("  ! " + warning);
                }
            }

            if (CycleGroups.Count > 0)
            {
                text.AppendLine();
                text.AppendLine("cycle groups:");
                int shown = 0;
                foreach (List<DependencyNode> group in CycleGroups)
                {
                    if (shown >= 5)
                    {
                        text.AppendLine("  ... " + (CycleGroups.Count - shown) + " more");
                        break;
                    }

                    StringBuilder names = new StringBuilder();
                    for (int i = 0; i < group.Count && i < 8; i++)
                    {
                        if (i > 0)
                        {
                            names.Append(", ");
                        }
                        names.Append(group[i].Name);
                    }
                    if (group.Count > 8)
                    {
                        names.Append(", ...");
                    }
                    text.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "  {0,3} {1}: {2}", group.Count,
                        Plural(group.Count, "assembly", "assemblies"), names));
                    shown++;
                }
            }

            return text.ToString();
        }

        /// <summary>Singular or plural form, so "1 assembly" never reads "1 assemblies".</summary>
        private static string Plural(int count, string singular, string plural)
        {
            return count == 1 ? singular : plural;
        }

        /// <summary>Build notes plus one line per version mismatch, in a stable order.</summary>
        private List<string> CollectWarnings()
        {
            List<string> warnings = new List<string>();
            foreach (DependencyNode node in Nodes)
            {
                foreach (DependencyEdge edge in node.Outgoing)
                {
                    if (!edge.VersionMismatch)
                    {
                        continue;
                    }
                    warnings.Add(string.Format(CultureInfo.InvariantCulture,
                        "{0} requests {1} {2} but {3} was found",
                        edge.From.Display, edge.To.Name, edge.RequestedVersion, edge.To.Version));
                }
            }
            foreach (string warning in Warnings)
            {
                warnings.Add(warning);
            }
            return warnings;
        }

        private static string DescribeNode(DependencyNode node)
        {
            StringBuilder text = new StringBuilder();
            text.Append(node.Name);
            if (!string.IsNullOrEmpty(node.Version))
            {
                text.Append(' ').Append(node.Version);
            }
            if (node.Path != null)
            {
                text.Append("  (").Append(node.Path).Append(')');
            }
            return text.ToString();
        }

        private static string EdgeMarkers(DependencyEdge edge)
        {
            StringBuilder text = new StringBuilder();
            if (edge.To.IsMissing)
            {
                text.Append("  [missing]");
            }
            else if (edge.To.Problem != null)
            {
                text.Append("  [unreadable]");
            }
            if (edge.VersionMismatch)
            {
                text.Append("  [v mismatch: requested ").Append(edge.RequestedVersion).Append(']');
            }
            if (edge.IsCycle)
            {
                text.Append("  [cycle]");
            }
            return text.ToString();
        }

        private static void AppendEdge(StringBuilder text, DependencyEdge edge, string indent,
            HashSet<DependencyNode> expanded, int level, int maxPrintDepth)
        {
            text.Append(indent).Append(DescribeNode(edge.To)).Append(EdgeMarkers(edge));
            text.AppendLine();

            if (level >= maxPrintDepth)
            {
                text.AppendLine(indent + "  (depth limit reached)");
                return;
            }
            if (!expanded.Add(edge.To))
            {
                if (edge.IsCycle)
                {
                    text.AppendLine(indent + "  (cycle: already shown above)");
                }
                else if (edge.To.Outgoing.Count > 0)
                {
                    text.AppendLine(indent + "  (shown above)");
                }
                return;
            }
            foreach (DependencyEdge child in edge.To.Outgoing)
            {
                AppendEdge(text, child, indent + "  ", expanded, level + 1, maxPrintDepth);
            }
        }

        /// <summary>
        /// Graphviz DOT source. Missing assemblies are red, version mismatches orange and
        /// cycle-closing references dashed, so the same file works in any DOT viewer.
        /// </summary>
        public string ToDot()
        {
            StringBuilder dot = new StringBuilder();
            dot.AppendLine("// ILXP dependency map - " + (Source ?? "(unknown)"));
            dot.AppendLine("digraph dependencies {");
            dot.AppendLine("    graph [rankdir=LR, fontname=\"Consolas\", fontsize=10];");
            dot.AppendLine("    node [shape=box, style=\"rounded\", fontname=\"Consolas\", fontsize=9];");
            dot.AppendLine("    edge [fontname=\"Consolas\", fontsize=8];");
            dot.AppendLine();

            List<DependencyNode> sorted = new List<DependencyNode>(Nodes);
            sorted.Sort(delegate(DependencyNode a, DependencyNode b)
            {
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            foreach (DependencyNode node in sorted)
            {
                StringBuilder label = new StringBuilder();
                label.Append(EscapeDot(node.Name));
                if (!string.IsNullOrEmpty(node.Version))
                {
                    label.Append("\\n").Append(EscapeDot(node.Version));
                }
                if (node.IsMissing)
                {
                    label.Append("\\n[missing]");
                }
                else if (node.Problem != null)
                {
                    label.Append("\\n[unreadable]");
                }

                dot.Append("    \"").Append(EscapeDot(node.Name)).Append("\" [label=\"")
                   .Append(label).Append('"');

                if (node.IsMissing)
                {
                    dot.Append(", color=\"#c62828\", fontcolor=\"#c62828\", style=\"rounded,filled\", fillcolor=\"#ffebee\"");
                }
                else if (node.Problem != null)
                {
                    dot.Append(", color=\"#ef6c00\", fontcolor=\"#ef6c00\"");
                }
                else if (node.IsRoot)
                {
                    dot.Append(", color=\"#1565c0\", fontcolor=\"#1565c0\", penwidth=2");
                }

                dot.AppendLine("];");
            }

            dot.AppendLine();

            foreach (DependencyNode node in sorted)
            {
                List<DependencyEdge> outgoing = new List<DependencyEdge>(node.Outgoing);
                outgoing.Sort(delegate(DependencyEdge a, DependencyEdge b)
                {
                    return string.Compare(a.To.Name, b.To.Name, StringComparison.OrdinalIgnoreCase);
                });

                foreach (DependencyEdge edge in outgoing)
                {
                    dot.Append("    \"").Append(EscapeDot(edge.From.Name)).Append("\" -> \"")
                       .Append(EscapeDot(edge.To.Name)).Append('"');

                    StringBuilder attributes = new StringBuilder();
                    if (edge.IsCycle)
                    {
                        attributes.Append("style=dashed");
                    }
                    if (edge.VersionMismatch)
                    {
                        if (attributes.Length > 0)
                        {
                            attributes.Append(", ");
                        }
                        attributes.Append("color=\"#ef6c00\", label=\"requested ")
                                  .Append(EscapeDot(edge.RequestedVersion)).Append('"');
                    }
                    else if (edge.To.IsMissing)
                    {
                        if (attributes.Length > 0)
                        {
                            attributes.Append(", ");
                        }
                        attributes.Append("color=\"#c62828\"");
                    }

                    if (attributes.Length > 0)
                    {
                        dot.Append(" [").Append(attributes).Append(']');
                    }
                    dot.AppendLine(";");
                }
            }

            dot.AppendLine("}");
            return dot.ToString();
        }

        /// <summary>Escapes a value for a double-quoted DOT string.</summary>
        private static string EscapeDot(string value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            StringBuilder text = new StringBuilder(value.Length + 8);
            foreach (char character in value)
            {
                switch (character)
                {
                    case '"':
                        text.Append("\\\"");
                        break;
                    case '\\':
                        text.Append("\\\\");
                        break;
                    case '\r':
                        break;
                    case '\n':
                        text.Append("\\n");
                        break;
                    case '\t':
                        text.Append("\\t");
                        break;
                    default:
                        text.Append(character);
                        break;
                }
            }
            return text.ToString();
        }

        /// <summary>
        /// Shortest path between two assemblies. Follows references forward first; when that
        /// finds nothing, the reverse direction is tried so "how is A connected to B?" works
        /// for both ends. Returns an empty list when the assemblies are not connected.
        /// </summary>
        public List<string> FindPath(string fromName, string toName)
        {
            List<DependencyNode> path = FindPathDirected(fromName, toName, true);
            if (path == null)
            {
                path = FindPathDirected(fromName, toName, false);
            }

            List<string> names = new List<string>();
            if (path == null)
            {
                return names;
            }
            foreach (DependencyNode node in path)
            {
                names.Add(node.Name);
            }
            return names;
        }

        private List<DependencyNode> FindPathDirected(string fromName, string toName, bool forward)
        {
            DependencyNode start = FindNode(fromName);
            DependencyNode goal = FindNode(toName);
            if (start == null || goal == null)
            {
                return null;
            }
            if (ReferenceEquals(start, goal))
            {
                return new List<DependencyNode> { start };
            }

            Dictionary<DependencyNode, DependencyNode> previous =
                new Dictionary<DependencyNode, DependencyNode>();
            HashSet<DependencyNode> seen = new HashSet<DependencyNode>();
            Queue<DependencyNode> queue = new Queue<DependencyNode>();

            seen.Add(start);
            queue.Enqueue(start);

            while (queue.Count > 0)
            {
                DependencyNode node = queue.Dequeue();
                List<DependencyEdge> edges = forward ? node.Outgoing : node.Incoming;
                foreach (DependencyEdge edge in edges)
                {
                    DependencyNode next = forward ? edge.To : edge.From;
                    if (!seen.Add(next))
                    {
                        continue;
                    }
                    previous[next] = node;
                    if (ReferenceEquals(next, goal))
                    {
                        return BuildPath(previous, start, goal);
                    }
                    queue.Enqueue(next);
                }
            }
            return null;
        }

        private static List<DependencyNode> BuildPath(
            Dictionary<DependencyNode, DependencyNode> previous, DependencyNode start, DependencyNode goal)
        {
            List<DependencyNode> reversed = new List<DependencyNode>();
            DependencyNode current = goal;
            while (current != null)
            {
                reversed.Add(current);
                if (ReferenceEquals(current, start))
                {
                    break;
                }
                DependencyNode parent;
                if (!previous.TryGetValue(current, out parent))
                {
                    return null;
                }
                current = parent;
            }

            List<DependencyNode> path = new List<DependencyNode>(reversed.Count);
            for (int i = reversed.Count - 1; i >= 0; i--)
            {
                path.Add(reversed[i]);
            }
            return path;
        }

        /// <summary>Case-insensitive lookup by simple name; null when the node is absent.</summary>
        public DependencyNode FindNode(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }
            foreach (DependencyNode node in Nodes)
            {
                if (string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Builds the assembly dependency graph. The walk is breadth-first, resolves every
    /// reference through <see cref="AssemblyResolver"/> and never throws for a reference it
    /// cannot resolve: a missing assembly simply becomes a red node.
    /// </summary>
    internal static class DependencyMap
    {
        /// <summary>Default depth limit: enough for any real application, small enough to stop.</summary>
        internal const int DefaultMaxDepth = 8;

        /// <summary>Default node limit: a framework graph cannot grow past this.</summary>
        internal const int DefaultMaxNodes = 2000;

        /// <summary>Builds the map for one assembly.</summary>
        internal static DependencyGraph Build(string assemblyPath, int maxDepth, int maxNodes)
        {
            return Build(assemblyPath, maxDepth, maxNodes, false);
        }

        /// <summary>
        /// Builds the map for one assembly. When <paramref name="expandFramework"/> is false
        /// the framework assemblies are listed but their own references are not followed: a
        /// .NET Framework application would otherwise always end up as the same wall of
        /// System.* nodes.
        /// </summary>
        internal static DependencyGraph Build(string assemblyPath, int maxDepth, int maxNodes,
            bool expandFramework)
        {
            if (string.IsNullOrEmpty(assemblyPath))
            {
                throw new ArgumentException("assembly path is required", "assemblyPath");
            }

            List<string> paths = new List<string>();
            paths.Add(assemblyPath);
            return BuildFromFiles(paths, maxDepth, maxNodes, expandFramework);
        }

        /// <summary>Builds the map for several roots at once (one graph, several entry points).</summary>
        internal static DependencyGraph BuildFromFiles(IEnumerable<string> paths, int maxDepth, int maxNodes)
        {
            return BuildFromFiles(paths, maxDepth, maxNodes, false);
        }

        /// <summary>Builds the map for several roots at once (one graph, several entry points).</summary>
        internal static DependencyGraph BuildFromFiles(IEnumerable<string> paths, int maxDepth, int maxNodes,
            bool expandFramework)
        {
            if (paths == null)
            {
                throw new ArgumentNullException("paths");
            }

            int depth = maxDepth > 0 ? maxDepth : DefaultMaxDepth;
            int nodes = maxNodes > 0 ? maxNodes : DefaultMaxNodes;

            Walker walker = new Walker(depth, nodes, expandFramework);
            return walker.Run(paths);
        }

        /// <summary>State of one walk; kept out of the graph so the result stays a plain data object.</summary>
        private sealed class Walker
        {
            private readonly DependencyGraph graph;
            private readonly Dictionary<string, DependencyNode> byName;
            private readonly HashSet<string> edgeKeys;
            private readonly Dictionary<string, AssemblyDefinition> loaded;
            private readonly Dictionary<string, string> versions;
            private readonly List<string> searchPaths;
            private readonly Queue<DependencyNode> queue;
            private readonly int maxDepth;
            private readonly int maxNodes;
            private readonly bool expandFramework;

            internal Walker(int maxDepth, int maxNodes, bool expandFramework)
            {
                this.maxDepth = maxDepth;
                this.maxNodes = maxNodes;
                this.expandFramework = expandFramework;

                graph = new DependencyGraph();
                graph.MaxDepth = maxDepth;
                graph.MaxNodes = maxNodes;
                graph.ExpandFramework = expandFramework;

                byName = new Dictionary<string, DependencyNode>(StringComparer.OrdinalIgnoreCase);
                edgeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                loaded = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
                versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                searchPaths = new List<string>();
                queue = new Queue<DependencyNode>();
            }

            internal DependencyGraph Run(IEnumerable<string> paths)
            {
                List<string> roots = new List<string>();
                foreach (string path in paths)
                {
                    if (string.IsNullOrEmpty(path))
                    {
                        continue;
                    }

                    string full;
                    try
                    {
                        full = Path.GetFullPath(path);
                    }
                    catch (Exception ex)
                    {
                        graph.Warnings.Add("ignored '" + path + "': " + ex.Message);
                        continue;
                    }

                    if (!File.Exists(full))
                    {
                        graph.Warnings.Add("root not found: " + full);
                        continue;
                    }
                    if (!roots.Contains(full))
                    {
                        roots.Add(full);
                    }
                }

                if (roots.Count == 0)
                {
                    graph.Source = "(no assembly)";
                    return graph;
                }
                graph.Source = roots.Count == 1 ? roots[0] : roots.Count + " files";

                // Roots first: their names seed the graph, and their folders are the most
                // likely place to find a private dependency.
                foreach (string root in roots)
                {
                    AddSearchPath(Path.GetDirectoryName(root));
                }
                foreach (string root in roots)
                {
                    AddRoot(root);
                }

                while (queue.Count > 0)
                {
                    Expand(queue.Dequeue());
                }

                DetectCycles();
                return graph;
            }

            private void AddRoot(string path)
            {
                AssemblyDefinition assembly = ReadAssembly(path);
                DependencyNode node;
                if (assembly != null)
                {
                    node = GetOrCreate(assembly.Name.Name, assembly.Name.Version.ToString(), false, 0);
                    node.Path = path;
                    node.Version = assembly.Name.Version.ToString();
                    versions[path] = node.Version;
                }
                else
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    node = GetOrCreate(name, null, false, 0);
                    node.Path = path;
                    node.Problem = "cannot be read as a .NET assembly";
                    graph.Warnings.Add("root '" + path + "' cannot be read as a .NET assembly");
                }

                node.IsRoot = true;
                node.Depth = 0;
                if (node.IsMissing)
                {
                    // A root is by definition present, even when another root referenced it
                    // before this one was added.
                    node.IsMissing = false;
                    graph.MissingCount--;
                }

                if (!graph.Roots.Contains(node))
                {
                    graph.Roots.Add(node);
                    queue.Enqueue(node);
                }
            }

            private void Expand(DependencyNode node)
            {
                if (node.IsMissing || node.Path == null || node.Problem != null)
                {
                    return;
                }
                if (node.Depth >= maxDepth)
                {
                    return;
                }
                if (!expandFramework && node.Depth >= 1 && IsFrameworkPath(node.Path))
                {
                    // Framework assemblies reference most of the framework; following them
                    // turns every map into the same wall of System.* nodes.
                    return;
                }

                AssemblyDefinition assembly = ReadAssembly(node.Path);
                if (assembly == null)
                {
                    node.Problem = "cannot be read as a .NET assembly";
                    return;
                }

                foreach (ModuleDefinition module in assembly.Modules)
                {
                    foreach (AssemblyNameReference reference in module.AssemblyReferences)
                    {
                        if (reference == null || string.IsNullOrEmpty(reference.Name))
                        {
                            continue;
                        }
                        if (string.Equals(reference.Name, node.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string requested = reference.Version == null
                            ? null
                            : reference.Version.ToString();

                        DependencyNode target = GetOrCreate(reference.Name, requested, true, node.Depth + 1);
                        if (target == null)
                        {
                            continue;
                        }
                        AddEdge(node, target, requested);
                    }
                }
            }

            /// <summary>
            /// Returns the node for an assembly name, resolving it on first sight. A name is
            /// resolved once: the search paths only grow as the walk discovers folders, and
            /// re-resolving later would make the result depend on the walk order.
            /// </summary>
            private DependencyNode GetOrCreate(string name, string requestedVersion, bool resolve, int depth)
            {
                DependencyNode node;
                if (byName.TryGetValue(name, out node))
                {
                    return node;
                }

                if (graph.Nodes.Count >= maxNodes)
                {
                    if (!graph.Truncated)
                    {
                        graph.Truncated = true;
                        graph.Warnings.Add("node limit " + maxNodes.ToString(CultureInfo.InvariantCulture) +
                                           " reached; the graph is incomplete");
                    }
                    return null;
                }

                node = new DependencyNode();
                node.Name = name;
                node.Version = requestedVersion;
                node.Depth = depth;
                node.IsMissing = false;

                if (resolve)
                {
                    string resolved = Resolve(name, requestedVersion);
                    if (resolved == null)
                    {
                        node.IsMissing = true;
                        graph.MissingCount++;
                    }
                    else
                    {
                        node.Path = resolved;
                        string actual = GetVersion(resolved);
                        if (actual != null)
                        {
                            node.Version = actual;
                        }
                        AddSearchPath(Path.GetDirectoryName(resolved));
                    }
                }

                byName[name] = node;
                graph.Nodes.Add(node);
                queue.Enqueue(node);
                return node;
            }

            private void AddEdge(DependencyNode from, DependencyNode to, string requestedVersion)
            {
                bool mismatch = !to.IsMissing &&
                                !string.IsNullOrEmpty(requestedVersion) &&
                                !string.IsNullOrEmpty(to.Version) &&
                                !string.Equals(requestedVersion, to.Version, StringComparison.OrdinalIgnoreCase);

                string key = from.Name + "|" + to.Name;
                if (!edgeKeys.Add(key))
                {
                    // The same pair can be referenced twice with different versions. Keep one
                    // edge, but never lose the mismatch: the stricter request wins.
                    foreach (DependencyEdge existing in from.Outgoing)
                    {
                        if (ReferenceEquals(existing.To, to))
                        {
                            if (mismatch && !existing.VersionMismatch)
                            {
                                existing.VersionMismatch = true;
                                existing.RequestedVersion = requestedVersion;
                                to.HasVersionMismatch = true;
                            }
                            return;
                        }
                    }
                    return;
                }

                DependencyEdge edge = new DependencyEdge();
                edge.From = from;
                edge.To = to;
                edge.Resolved = !to.IsMissing;
                edge.RequestedVersion = requestedVersion;
                edge.VersionMismatch = mismatch;
                if (mismatch)
                {
                    to.HasVersionMismatch = true;
                }

                from.Outgoing.Add(edge);
                to.Incoming.Add(edge);
            }

            /// <summary>
            /// Resolves one reference with the same rules the health report uses. Any failure
            /// means "missing"; nothing escapes to the caller.
            /// </summary>
            private string Resolve(string name, string version)
            {
                string fullName = name;
                if (!string.IsNullOrEmpty(version))
                {
                    fullName = name + ", Version=" + version;
                }

                try
                {
                    return AssemblyResolver.Resolve(fullName, searchPaths);
                }
                catch (Exception ex)
                {
                    Log.Verbose("dependency '" + fullName + "' did not resolve: " + ex.Message);
                    return null;
                }
            }

            private AssemblyDefinition ReadAssembly(string path)
            {
                AssemblyDefinition cached;
                if (loaded.TryGetValue(path, out cached))
                {
                    return cached;
                }

                try
                {
                    AssemblyDefinition assembly = AssemblyLoader.Load(path).Assembly;
                    loaded[path] = assembly;
                    return assembly;
                }
                catch (Exception ex)
                {
                    Log.Warn("unable to read '" + path + "' while building the dependency map.", ex);
                    loaded[path] = null;
                    return null;
                }
            }

            /// <summary>Version of a file, read from its metadata; null when it is not readable.</summary>
            private string GetVersion(string path)
            {
                string cached;
                if (versions.TryGetValue(path, out cached))
                {
                    return cached;
                }

                string version = null;
                try
                {
                    System.Reflection.AssemblyName name = System.Reflection.AssemblyName.GetAssemblyName(path);
                    if (name != null && name.Version != null)
                    {
                        version = name.Version.ToString();
                    }
                }
                catch (Exception ex)
                {
                    Log.Verbose("unable to read the version of '" + path + "': " + ex.Message);
                }

                versions[path] = version;
                return version;
            }

            private void AddSearchPath(string directory)
            {
                if (string.IsNullOrEmpty(directory))
                {
                    return;
                }
                if (!searchPaths.Contains(directory))
                {
                    searchPaths.Add(directory);
                }
            }

            /// <summary>True when the file is part of the CLR or the global assembly cache.</summary>
            private static bool IsFrameworkPath(string path)
            {
                if (string.IsNullOrEmpty(path))
                {
                    return false;
                }

                string runtime = null;
                try
                {
                    runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                }
                catch (Exception)
                {
                    runtime = null;
                }
                if (string.IsNullOrEmpty(runtime))
                {
                    runtime = Path.GetDirectoryName(typeof(object).Module.FullyQualifiedName);
                }
                if (!string.IsNullOrEmpty(runtime) && IsUnder(path, runtime))
                {
                    return true;
                }

                string windows = Environment.GetEnvironmentVariable("WINDIR");
                if (!string.IsNullOrEmpty(windows))
                {
                    if (IsUnder(path, Path.Combine(windows, "assembly")))
                    {
                        return true;
                    }
                    if (IsUnder(path, Path.Combine(Path.Combine(windows, "Microsoft.NET"), "assembly")))
                    {
                        return true;
                    }
                }
                return false;
            }

            private static bool IsUnder(string path, string directory)
            {
                if (string.IsNullOrEmpty(directory))
                {
                    return false;
                }

                string prefix = directory.TrimEnd('\\') + "\\";
                return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }

            /// <summary>
            /// Marks every reference that closes a cycle. Kosaraju's algorithm: an edge is
            /// cyclic when both ends live in the same strongly connected component.
            /// </summary>
            private void DetectCycles()
            {
                Dictionary<DependencyNode, int> component = new Dictionary<DependencyNode, int>();
                List<DependencyNode> order = new List<DependencyNode>();
                HashSet<DependencyNode> visited = new HashSet<DependencyNode>();

                foreach (DependencyNode start in graph.Nodes)
                {
                    if (visited.Contains(start))
                    {
                        continue;
                    }

                    Stack<KeyValuePair<DependencyNode, int>> stack =
                        new Stack<KeyValuePair<DependencyNode, int>>();
                    visited.Add(start);
                    stack.Push(new KeyValuePair<DependencyNode, int>(start, 0));

                    while (stack.Count > 0)
                    {
                        KeyValuePair<DependencyNode, int> frame = stack.Pop();
                        DependencyNode node = frame.Key;
                        int index = frame.Value;

                        if (index < node.Outgoing.Count)
                        {
                            stack.Push(new KeyValuePair<DependencyNode, int>(node, index + 1));
                            DependencyNode next = node.Outgoing[index].To;
                            if (visited.Add(next))
                            {
                                stack.Push(new KeyValuePair<DependencyNode, int>(next, 0));
                            }
                        }
                        else
                        {
                            order.Add(node);
                        }
                    }
                }

                int nextComponent = 0;
                for (int i = order.Count - 1; i >= 0; i--)
                {
                    DependencyNode start = order[i];
                    if (component.ContainsKey(start))
                    {
                        continue;
                    }

                    Stack<DependencyNode> stack = new Stack<DependencyNode>();
                    component[start] = nextComponent;
                    stack.Push(start);

                    while (stack.Count > 0)
                    {
                        DependencyNode node = stack.Pop();
                        foreach (DependencyEdge edge in node.Incoming)
                        {
                            DependencyNode previous = edge.From;
                            if (!component.ContainsKey(previous))
                            {
                                component[previous] = nextComponent;
                                stack.Push(previous);
                            }
                        }
                    }
                    nextComponent++;
                }

                int cycles = 0;
                Dictionary<int, List<DependencyNode>> groups = new Dictionary<int, List<DependencyNode>>();
                foreach (DependencyNode node in graph.Nodes)
                {
                    int id;
                    if (!component.TryGetValue(node, out id))
                    {
                        continue;
                    }

                    List<DependencyNode> group;
                    if (!groups.TryGetValue(id, out group))
                    {
                        group = new List<DependencyNode>();
                        groups[id] = group;
                    }
                    group.Add(node);
                }

                foreach (DependencyNode node in graph.Nodes)
                {
                    foreach (DependencyEdge edge in node.Outgoing)
                    {
                        int left;
                        int right;
                        if (component.TryGetValue(edge.From, out left) &&
                            component.TryGetValue(edge.To, out right) &&
                            left == right)
                        {
                            edge.IsCycle = true;
                            cycles++;
                        }
                    }
                }
                graph.CycleCount = cycles;

                // A component of one node is only a cycle when it has a self-reference,
                // which the edge scan above already counted.
                List<List<DependencyNode>> ordered = new List<List<DependencyNode>>();
                foreach (KeyValuePair<int, List<DependencyNode>> entry in groups)
                {
                    if (entry.Value.Count > 1)
                    {
                        // Stable output: the same graph must print the same names in the same
                        // order on every run.
                        entry.Value.Sort(delegate(DependencyNode a, DependencyNode b)
                        {
                            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                        });
                        ordered.Add(entry.Value);
                    }
                }
                ordered.Sort(delegate(List<DependencyNode> a, List<DependencyNode> b)
                {
                    int byCount = b.Count.CompareTo(a.Count);
                    if (byCount != 0)
                    {
                        return byCount;
                    }
                    return string.Compare(a[0].Name, b[0].Name, StringComparison.OrdinalIgnoreCase);
                });
                graph.CycleGroups.Clear();
                graph.CycleGroups.AddRange(ordered);
            }
        }
    }
}
