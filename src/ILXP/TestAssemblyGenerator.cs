using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ILXP.Interop;
using Mono.Cecil;

namespace ILXP
{
    /// <summary>
    /// Constructs that a test fixture assembly can contain. Every flag maps to a group of
    /// types and members that a decompiler has to survive; the generator emits real code
    /// (a jump table, a real state machine, ...), not empty shells.
    /// </summary>
    [Flags]
    internal enum FixtureFeatures
    {
        None = 0,
        Classes = 1,
        Interfaces = 2,
        Generics = 4,
        Inheritance = 8,
        Properties = 16,
        Events = 32,
        Delegates = 64,
        Lambdas = 128,
        Iterators = 256,
        AsyncStateMachine = 512,
        StaticFields = 1024,
        ExceptionHandling = 2048,
        PInvoke = 4096,
        Strings = 8192,
        Switch = 16384,
        NestedTypes = 32768,
        Arrays = 65536,
        Boxing = 131072,
        Recursion = 262144,
        All = int.MaxValue
    }

    /// <summary>Options for <see cref="TestAssemblyGenerator"/>.</summary>
    internal sealed class FixtureOptions
    {
        /// <summary>Assembly (and module) name. Default "Fixture".</summary>
        public string AssemblyName;

        /// <summary>Namespace of the generated types. Empty means the global namespace.</summary>
        public string Namespace;

        /// <summary>Which constructs the fixture contains.</summary>
        public FixtureFeatures Features;

        /// <summary>Seed for the deterministic pseudo-random shapes.</summary>
        public int Seed;

        public FixtureOptions()
        {
            AssemblyName = "Fixture";
            Namespace = "Fixture";
            Features = FixtureFeatures.All;
            Seed = 1;
        }
    }

    /// <summary>
    /// Generates a test assembly from IL text and assembles it with
    /// <see cref="ManagedIlAssembler"/>. The fixture doubles as an assembler stress test:
    /// the IL uses the same subset that the disassembler emits, so the whole pipeline
    /// (list / health / ilverify / fixpoint / decompile / project export) can be regression
    /// tested on a file whose contents are known in advance.
    ///
    /// The output is deterministic: the same options produce byte-identical IL text and,
    /// because the module MVID and the PE timestamp are derived from the text, byte-identical
    /// assemblies.
    /// </summary>
    internal static class TestAssemblyGenerator
    {
        // ------------------------------------------------------------------
        // Feature table (shared by the generator, the parser and Describe)
        // ------------------------------------------------------------------

        /// <summary>One feature, its name and what the fixture emits for it.</summary>
        internal sealed class FeatureInfo
        {
            public FixtureFeatures Flag;
            public string Name;
            public string Detail;
            public string Note;

            public FeatureInfo(FixtureFeatures flag, string name, string detail, string note)
            {
                Flag = flag;
                Name = name;
                Detail = detail;
                Note = note;
            }
        }

        private static readonly FeatureInfo[] FeatureTable =
        {
            new FeatureInfo(FixtureFeatures.Classes, "Classes",
                "Simple (fields, ctor, static and instance methods)", null),
            new FeatureInfo(FixtureFeatures.Interfaces, "Interfaces",
                "ICalculator + Calculator (implicit implementation)", null),
            new FeatureInfo(FixtureFeatures.Generics, "Generics",
                "Container`1 (generic type, property, constraint) + Max<T> (generic method)", null),
            new FeatureInfo(FixtureFeatures.Inheritance, "Inheritance",
                "BaseThing + DerivedThing (virtual, override, .override)", null),
            new FeatureInfo(FixtureFeatures.Properties, "Properties",
                "PropertyBag (get/set, get-only, indexer)",
                "static properties are not emitted: the assembler ignores the static keyword on .property headers"),
            new FeatureInfo(FixtureFeatures.Events, "Events",
                "EventSource (add/remove/raise)", null),
            new FeatureInfo(FixtureFeatures.Delegates, "Delegates",
                "Callback (MulticastDelegate, runtime managed)", null),
            new FeatureInfo(FixtureFeatures.Lambdas, "Lambdas",
                "LambdaHolder + <>c__DisplayClass0 (captured closure, ldftn)", null),
            new FeatureInfo(FixtureFeatures.Iterators, "Iterators",
                "IteratorFactory + <GetNumbers>d__0 (MoveNext jump table)", null),
            new FeatureInfo(FixtureFeatures.AsyncStateMachine, "AsyncStateMachine",
                "AsyncRunner + <RunAsync>d__0 (builder, try/catch)", null),
            new FeatureInfo(FixtureFeatures.StaticFields, "StaticFields",
                "Counters (static, initonly, literal, .cctor)", null),
            new FeatureInfo(FixtureFeatures.ExceptionHandling, "ExceptionHandling",
                "Guarded (try/catch/finally, filter)", null),
            new FeatureInfo(FixtureFeatures.PInvoke, "PInvoke",
                "NativeMethods (kernel32.dll, user32.dll)", null),
            new FeatureInfo(FixtureFeatures.Strings, "Strings",
                "TextFactory (escapes, unicode, >1000 characters)", null),
            new FeatureInfo(FixtureFeatures.Switch, "Switch",
                "Branching (switch jump table)", null),
            new FeatureInfo(FixtureFeatures.NestedTypes, "NestedTypes",
                "Outer/Nested/Deep", null),
            new FeatureInfo(FixtureFeatures.Arrays, "Arrays",
                "Arrays (1-D, multi-dimensional, jagged)", null),
            new FeatureInfo(FixtureFeatures.Boxing, "Boxing",
                "Boxing (box, unbox.any, isinst, castclass)", null),
            new FeatureInfo(FixtureFeatures.Recursion, "Recursion",
                "Recursion (factorial, mutual recursion)", null)
        };

        // ------------------------------------------------------------------
        // Public API
        // ------------------------------------------------------------------

        /// <summary>Produces IL text (ILAsm syntax) for the requested features.</summary>
        internal static string GenerateIl(FixtureOptions options)
        {
            return new FixtureGenerator(options).Build();
        }

        /// <summary>
        /// Generates IL, assembles it and writes the manifest next to the assembly.
        /// Returns the full path of the written assembly.
        /// </summary>
        internal static string Generate(FixtureOptions options, string outputPath)
        {
            if (string.IsNullOrEmpty(outputPath))
            {
                throw new ArgumentException("an output path is required", "outputPath");
            }

            FixtureGenerator generator = new FixtureGenerator(options);
            string il = generator.Build();

            string fullPath = Path.GetFullPath(outputPath);
            string directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // The assembler takes the module name from the file name, so the temporary copy
            // must keep the final base name or the output would depend on the temp path.
            string baseName = Path.GetFileNameWithoutExtension(fullPath);
            string tempDirectory = Path.Combine(Path.GetTempPath(), "ilxp-fixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);
            string tempIl = Path.Combine(tempDirectory, baseName + ".il");
            string tempAssembly = Path.Combine(tempDirectory, baseName + ".dll");

            List<string> warnings;
            try
            {
                File.WriteAllText(tempIl, il, new UTF8Encoding(false));
                ManagedIlAssembler.AssembleFile(tempIl, tempAssembly, true);
                warnings = new List<string>(ManagedIlAssembler.LastWarnings);

                // Reopen only to pin the MVID: Cecil generates a fresh GUID for every
                // assembly, which would make two runs of the same seed differ.
                AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(tempAssembly);
                assembly.MainModule.Mvid = DeterministicMvid(il);
                assembly.Write(fullPath);
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDirectory, true);
                }
                catch (Exception)
                {
                    // A leftover temp directory must never fail the generation.
                }
            }

            NormalizePeTimestamp(fullPath);

            string manifest = generator.Describe(il);
            if (warnings.Count > 0)
            {
                StringBuilder text = new StringBuilder(manifest);
                text.AppendLine();
                text.AppendLine("assembler warnings:");
                foreach (string warning in warnings)
                {
                    text.AppendLine("  - " + warning);
                }
                manifest = text.ToString();
            }

            File.WriteAllText(ManifestPath(fullPath), manifest, new UTF8Encoding(false));
            return fullPath;
        }

        /// <summary>
        /// Names of the members the fixture is expected to contain. Type names are included
        /// as plain full names; members are written as "Type::member".
        /// </summary>
        internal static List<string> ExpectedMembers(FixtureOptions options)
        {
            FixtureGenerator generator = new FixtureGenerator(options);
            generator.Build();
            return new List<string>(generator.Members);
        }

        /// <summary>Manifest describing the fixture, also written as &lt;name&gt;.fixture.txt.</summary>
        internal static string Describe(FixtureOptions options)
        {
            FixtureGenerator generator = new FixtureGenerator(options);
            string il = generator.Build();
            return generator.Describe(il);
        }

        /// <summary>Path of the manifest that belongs to an assembly.</summary>
        internal static string ManifestPath(string assemblyPath)
        {
            string fullPath = Path.GetFullPath(assemblyPath);
            string directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
            {
                directory = ".";
            }
            return Path.Combine(directory, Path.GetFileNameWithoutExtension(fullPath) + ".fixture.txt");
        }

        /// <summary>
        /// Parses a feature list such as "Generics,Switch" or "4,16384". Unknown names are
        /// rejected so a typo cannot silently produce an empty fixture.
        /// </summary>
        internal static FixtureFeatures ParseFeatures(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return FixtureFeatures.None;
            }

            string[] parts = text.Split(new char[] { ',', ';', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            FixtureFeatures result = FixtureFeatures.None;
            foreach (string part in parts)
            {
                string token = part.Trim();
                if (token.Length == 0)
                {
                    continue;
                }

                if (string.Equals(token, "All", StringComparison.OrdinalIgnoreCase))
                {
                    result |= FixtureFeatures.All;
                    continue;
                }
                if (string.Equals(token, "None", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int number;
                if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
                {
                    result |= (FixtureFeatures)number;
                    continue;
                }

                bool matched = false;
                foreach (FeatureInfo info in FeatureTable)
                {
                    if (string.Equals(info.Name, token, StringComparison.OrdinalIgnoreCase))
                    {
                        result |= info.Flag;
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    throw new ArgumentException("unknown fixture feature '" + token + "'");
                }
            }

            return result;
        }

        /// <summary>Renders a feature set as a comma separated name list.</summary>
        internal static string FeaturesText(FixtureFeatures features)
        {
            if (features == FixtureFeatures.All)
            {
                return "All";
            }
            if (features == FixtureFeatures.None)
            {
                return "None";
            }

            StringBuilder text = new StringBuilder();
            foreach (FeatureInfo info in FeatureTable)
            {
                if ((features & info.Flag) != 0)
                {
                    if (text.Length > 0)
                    {
                        text.Append(", ");
                    }
                    text.Append(info.Name);
                }
            }
            return text.Length == 0 ? "None" : text.ToString();
        }

        // ------------------------------------------------------------------
        // Determinism helpers
        // ------------------------------------------------------------------

        /// <summary>Lower-case SHA-256 of the UTF-8 text.</summary>
        internal static string Sha256Hex(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                StringBuilder hex = new StringBuilder(hash.Length * 2);
                foreach (byte value in hash)
                {
                    hex.Append(value.ToString("x2", CultureInfo.InvariantCulture));
                }
                return hex.ToString();
            }
        }

        /// <summary>MVID derived from the IL text, so the same input writes the same bytes.</summary>
        private static Guid DeterministicMvid(string ilText)
        {
            byte[] bytes = new byte[16];
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(ilText));
                Array.Copy(hash, bytes, bytes.Length);
            }

            // Keep the GUID well-formed (RFC 4122 version 4 layout).
            bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
            return new Guid(bytes);
        }

        /// <summary>
        /// Cecil stamps the PE header with the current time, which would make two identical
        /// generations differ. The COFF timestamp carries no meaning for managed assemblies,
        /// so it is zeroed after the write.
        /// </summary>
        private static void NormalizePeTimestamp(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length < 0x40)
            {
                return;
            }

            int peOffset = BitConverter.ToInt32(bytes, 0x3C);
            int stamp = peOffset + 8; // "PE\0\0" + Machine (2) + NumberOfSections (2)
            if (peOffset <= 0 || stamp < 0 || stamp + 4 > bytes.Length)
            {
                return;
            }

            bytes[stamp] = 0;
            bytes[stamp + 1] = 0;
            bytes[stamp + 2] = 0;
            bytes[stamp + 3] = 0;
            File.WriteAllBytes(path, bytes);
        }

        // ------------------------------------------------------------------
        // Generator
        // ------------------------------------------------------------------

        /// <summary>
        /// One generation run. Building is a single pass: the IL text and the member list are
        /// produced together, so <see cref="ExpectedMembers"/> can never drift from the IL.
        /// </summary>
        private sealed class FixtureGenerator
        {
            private readonly FixtureOptions _options;
            private readonly IlWriter _il = new IlWriter();
            private readonly FixtureRandom _random;
            private readonly List<string> _members = new List<string>();
            private readonly List<string> _notes = new List<string>();
            private readonly string _assemblyName;
            private readonly string _namespace;
            private int _typeCount;
            private int _memberCount;
            private bool _built;

            public FixtureGenerator(FixtureOptions options)
            {
                _options = options ?? new FixtureOptions();

                string assemblyName = SanitizeAssemblyName(_options.AssemblyName);
                string namespaceName = SanitizeNamespace(_options.Namespace);
                if (!string.Equals(assemblyName, _options.AssemblyName, StringComparison.Ordinal))
                {
                    AddNote("assembly name '" + (_options.AssemblyName ?? string.Empty) + "' was sanitized to '" + assemblyName + "'");
                }
                if (!string.Equals(namespaceName, _options.Namespace ?? string.Empty, StringComparison.Ordinal))
                {
                    AddNote("namespace '" + (_options.Namespace ?? string.Empty) + "' was sanitized to '" + namespaceName + "'");
                }

                _assemblyName = assemblyName;
                _namespace = namespaceName;
                _random = new FixtureRandom(_options.Seed);
            }

            /// <summary>Type names and member keys in emission order.</summary>
            public List<string> Members
            {
                get { return _members; }
            }

            /// <summary>Builds the IL text once and returns it.</summary>
            public string Build()
            {
                if (_built)
                {
                    return _il.ToString();
                }
                _built = true;

                EmitHeader();

                if (Has(FixtureFeatures.Classes))
                {
                    EmitClasses();
                }
                if (Has(FixtureFeatures.Interfaces))
                {
                    EmitInterfaces();
                }
                if (Has(FixtureFeatures.Generics))
                {
                    EmitGenerics();
                }
                if (Has(FixtureFeatures.Inheritance))
                {
                    EmitInheritance();
                }
                if (Has(FixtureFeatures.Properties))
                {
                    EmitProperties();
                }
                if (Has(FixtureFeatures.Delegates) || Has(FixtureFeatures.Events))
                {
                    EmitDelegate();
                    if (Has(FixtureFeatures.Events) && !Has(FixtureFeatures.Delegates))
                    {
                        AddNote("Events needs a delegate type: the Callback delegate is emitted even though " +
                                "Delegates is off");
                    }
                }
                if (Has(FixtureFeatures.Events))
                {
                    EmitEvents();
                }
                if (Has(FixtureFeatures.Lambdas))
                {
                    EmitLambdas();
                }
                if (Has(FixtureFeatures.Iterators))
                {
                    EmitIterators();
                }
                if (Has(FixtureFeatures.AsyncStateMachine))
                {
                    EmitAsyncStateMachine();
                }
                if (Has(FixtureFeatures.StaticFields))
                {
                    EmitStaticFields();
                }
                if (Has(FixtureFeatures.ExceptionHandling))
                {
                    EmitExceptionHandling();
                }
                if (Has(FixtureFeatures.PInvoke))
                {
                    EmitPInvoke();
                }
                if (Has(FixtureFeatures.Strings))
                {
                    EmitStrings();
                }
                if (Has(FixtureFeatures.Switch))
                {
                    EmitSwitch();
                }
                if (Has(FixtureFeatures.NestedTypes))
                {
                    EmitNestedTypes();
                }
                if (Has(FixtureFeatures.Arrays))
                {
                    EmitArrays();
                }
                if (Has(FixtureFeatures.Boxing))
                {
                    EmitBoxing();
                }
                if (Has(FixtureFeatures.Recursion))
                {
                    EmitRecursion();
                }

                if (Has(FixtureFeatures.Lambdas) || Has(FixtureFeatures.Iterators) ||
                    Has(FixtureFeatures.AsyncStateMachine))
                {
                    AddNote("custom attributes (.custom) are not supported by the assembler: " +
                            "the closure, iterator and async state machine are emitted without them");
                }

                return _il.ToString();
            }

            /// <summary>Manifest text for a built fixture.</summary>
            public string Describe(string ilText)
            {
                StringBuilder text = new StringBuilder();
                text.AppendLine("fixture      : " + _assemblyName);
                text.AppendLine("namespace    : " + (_namespace.Length == 0 ? "(global)" : _namespace));
                text.AppendLine("seed         : " + _options.Seed.ToString(CultureInfo.InvariantCulture));
                text.AppendLine("features     : " + FeaturesText(_options.Features));
                text.AppendLine("feature bits : " + ((int)_options.Features).ToString(CultureInfo.InvariantCulture));
                text.AppendLine("kind         : library (the fixture is always assembled as a DLL)");
                text.AppendLine("types        : " + _typeCount.ToString(CultureInfo.InvariantCulture));
                text.AppendLine("entries      : " + _members.Count.ToString(CultureInfo.InvariantCulture) +
                                " (" + _typeCount.ToString(CultureInfo.InvariantCulture) + " types, " +
                                _memberCount.ToString(CultureInfo.InvariantCulture) + " members)");
                text.AppendLine("il           : " + CountLines(ilText).ToString(CultureInfo.InvariantCulture) +
                                " lines, " + Encoding.UTF8.GetByteCount(ilText).ToString(CultureInfo.InvariantCulture) + " bytes");
                text.AppendLine("il sha256    : " + Sha256Hex(ilText));
                text.AppendLine();
                text.AppendLine("features:");

                foreach (FeatureInfo info in FeatureTable)
                {
                    bool on = Has(info.Flag);
                    string line = "  " + info.Name.PadRight(22) + ": " + (on ? "emitted" : "off");
                    if (on && !string.IsNullOrEmpty(info.Detail))
                    {
                        line += "  (" + info.Detail + ")";
                    }
                    text.AppendLine(line);
                    if (on && !string.IsNullOrEmpty(info.Note))
                    {
                        text.AppendLine("  " + new string(' ', 22) + "  note: " + info.Note);
                    }
                }

                if (_notes.Count > 0)
                {
                    text.AppendLine();
                    text.AppendLine("notes:");
                    foreach (string note in _notes)
                    {
                        text.AppendLine("  - " + note);
                    }
                }

                return text.ToString();
            }

            // --------------------------------------------------------------
            // Small helpers
            // --------------------------------------------------------------

            private bool Has(FixtureFeatures feature)
            {
                return (_options.Features & feature) == feature;
            }

            private void AddNote(string note)
            {
                foreach (string existing in _notes)
                {
                    if (string.Equals(existing, note, StringComparison.Ordinal))
                    {
                        return;
                    }
                }
                _notes.Add(note);
            }

            /// <summary>Full name of a top level type in the configured namespace.</summary>
            private string TypeName(string shortName)
            {
                return _namespace.Length == 0 ? shortName : _namespace + "." + shortName;
            }

            /// <summary>Full name of a nested type ("Outer/Inner").</summary>
            private string NestedName(string outer, string inner)
            {
                return TypeName(outer) + "/" + inner;
            }

            /// <summary>
            /// Reference to a type of this fixture. The assembler reads a quoted token in a
            /// type position as a TypeRef, and an unqualified one as a mscorlib type, so a
            /// local type has to be written the way the disassembler writes it:
            /// <c>[.module]Full.Name</c>, unquoted.
            /// </summary>
            private string Ref(string fullName)
            {
                return "[.module]" + fullName;
            }

            /// <summary>Reference to a top level type of this fixture.</summary>
            private string TypeRef(string shortName)
            {
                return Ref(TypeName(shortName));
            }

            /// <summary>Reference to a nested type of this fixture.</summary>
            private string NestedRef(string outer, string inner)
            {
                return Ref(NestedName(outer, inner));
            }

            private void AddType(string fullName)
            {
                _members.Add(fullName);
                _typeCount++;
            }

            private void AddMember(string owner, string member)
            {
                _members.Add(owner + "::" + member);
                _memberCount++;
            }

            private static int CountLines(string text)
            {
                int lines = 0;
                foreach (char c in text)
                {
                    if (c == '\n')
                    {
                        lines++;
                    }
                }
                return lines;
            }

            /// <summary>IL string literal in the single-quoted form the assembler reads.</summary>
            private static string Quote(string value)
            {
                if (value == null)
                {
                    return "''";
                }

                StringBuilder text = new StringBuilder(value.Length + 2);
                text.Append('\'');
                foreach (char c in value)
                {
                    if (c == '\'')
                    {
                        text.Append("\\'");
                    }
                    else if (c == '\\')
                    {
                        text.Append("\\\\");
                    }
                    else if (c < 32)
                    {
                        text.Append("\\0").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        text.Append(c);
                    }
                }
                text.Append('\'');
                return text.ToString();
            }

            private static string SanitizeAssemblyName(string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return "Fixture";
                }

                StringBuilder text = new StringBuilder(value.Length);
                foreach (char c in value)
                {
                    text.Append(char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-' ? c : '_');
                }

                string result = text.ToString().Trim('.');
                return result.Length == 0 ? "Fixture" : result;
            }

            private static string SanitizeNamespace(string value)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return string.Empty;
                }

                string[] parts = value.Split('.');
                List<string> kept = new List<string>();
                foreach (string part in parts)
                {
                    StringBuilder text = new StringBuilder(part.Length);
                    foreach (char c in part)
                    {
                        text.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
                    }

                    string cleaned = text.ToString();
                    if (cleaned.Length == 0)
                    {
                        continue;
                    }
                    if (char.IsDigit(cleaned[0]))
                    {
                        cleaned = "_" + cleaned;
                    }
                    kept.Add(cleaned);
                }

                return string.Join(".", kept.ToArray());
            }

            // --------------------------------------------------------------
            // Emission helpers
            // --------------------------------------------------------------

            private void EmitHeader()
            {
                _il.Line(".assembly extern mscorlib { .ver 4:0:0:0 }");
                _il.Line(".assembly '" + _assemblyName + "'");
                _il.Line("{");
                _il.Line("  .ver 1:0:0:0");
                _il.Line("}");
                _il.Line(".module '" + _assemblyName + ".dll'");
                _il.Line();
            }

            private void EmitField(string owner, string modifiers, string typeName, string name)
            {
                _il.Line(".field " + modifiers + " " + typeName + " " + name);
                AddMember(owner, name);
            }

            private void EmitLiteralField(string owner, string modifiers, string typeName, string name, string value)
            {
                _il.Line(".field " + modifiers + " " + typeName + " " + name + " = " + value);
                AddMember(owner, name);
            }

            /// <summary>Method with a body.</summary>
            private void Method(string owner, string header, string memberName, string[] locals,
                int maxStack, Action<BodyWriter> body)
            {
                Method(owner, header, memberName, locals, maxStack, null, body);
            }

            /// <summary>Method with a body and one extra directive (.override, .entrypoint).</summary>
            private void Method(string owner, string header, string memberName, string[] locals,
                int maxStack, string directive, Action<BodyWriter> body)
            {
                _il.Open(".method " + header);
                if (locals != null && locals.Length > 0)
                {
                    _il.Line(".locals init (" + string.Join(", ", locals) + ")");
                }
                _il.Line(".maxstack " + maxStack.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(directive))
                {
                    _il.Line(directive);
                }

                BodyWriter writer = new BodyWriter(_il);
                if (body != null)
                {
                    body(writer);
                }
                writer.Finish();
                _il.Close();
                _il.Line();
                AddMember(owner, memberName);
            }

            /// <summary>Abstract, runtime or P/Invoke method: no IL body.</summary>
            private void BodylessMethod(string owner, string header, string memberName)
            {
                _il.Open(".method " + header);
                _il.Close();
                _il.Line();
                AddMember(owner, memberName);
            }

            private void EmitProperty(string header, string getter, string setter, string owner, string memberName)
            {
                _il.Line(".property " + header);
                _il.Line("{");
                if (!string.IsNullOrEmpty(getter))
                {
                    _il.Line("  .get '" + getter + "'");
                }
                if (!string.IsNullOrEmpty(setter))
                {
                    _il.Line("  .set '" + setter + "'");
                }
                _il.Line("}");
                _il.Line();
                AddMember(owner, memberName);
            }

            private void EmitEvent(string header, string adder, string remover, string owner, string memberName)
            {
                _il.Line(".event " + header);
                _il.Line("{");
                _il.Line("  .addon '" + adder + "'");
                _il.Line("  .removeon '" + remover + "'");
                _il.Line("}");
                _il.Line();
                AddMember(owner, memberName);
            }

            private void EmitDefaultConstructor(string owner, string baseType)
            {
                Method(owner,
                    "public hidebysig specialname rtspecialname instance void '.ctor'() cil managed",
                    ".ctor()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void " + baseType + "::.ctor()");
                        body.Op("ret");
                    });
            }

            private static void Ldc(BodyWriter body, int value)
            {
                if (value == -1)
                {
                    body.Op("ldc.i4.m1");
                }
                else if (value >= 0 && value <= 8)
                {
                    body.Op("ldc.i4." + value.ToString(CultureInfo.InvariantCulture));
                }
                else if (value >= sbyte.MinValue && value <= sbyte.MaxValue)
                {
                    body.Op("ldc.i4.s", value.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    body.Op("ldc.i4", value.ToString(CultureInfo.InvariantCulture));
                }
            }

            private static void Ldarg(BodyWriter body, int index)
            {
                if (index >= 0 && index <= 3)
                {
                    body.Op("ldarg." + index.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    body.Op("ldarg", index.ToString(CultureInfo.InvariantCulture));
                }
            }

            private static void Ldloc(BodyWriter body, int index)
            {
                if (index >= 0 && index <= 3)
                {
                    body.Op("ldloc." + index.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    body.Op("ldloc", index.ToString(CultureInfo.InvariantCulture));
                }
            }

            private static void Stloc(BodyWriter body, int index)
            {
                if (index >= 0 && index <= 3)
                {
                    body.Op("stloc." + index.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    body.Op("stloc", index.ToString(CultureInfo.InvariantCulture));
                }
            }

            // --------------------------------------------------------------
            // Classes
            // --------------------------------------------------------------

            private void EmitClasses()
            {
                string typeName = TypeName("Simple");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public auto ansi beforefieldinit '" + typeName + "' extends [mscorlib]System.Object");
                EmitField(typeName, "private", "int32", "_counter");
                EmitField(typeName, "private", "string", "_label");
                _il.Line();

                Method(typeName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'() cil managed",
                    ".ctor()", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        Ldarg(body, 0);
                        body.Op("ldstr", Quote("simple"));
                        body.Op("stfld", "string " + type + "::_label");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static int32 'Add'(int32 left, int32 right) cil managed",
                    "Add(int32,int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("add");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig instance int32 'Next'() cil managed",
                    "Next()", null, 3,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("dup");
                        body.Op("ldfld", "int32 " + type + "::_counter");
                        Ldc(body, 1);
                        body.Op("add");
                        body.Op("stfld", "int32 " + type + "::_counter");
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + type + "::_counter");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig instance string 'Describe'() cil managed",
                    "Describe()", null, 2,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote("Simple(#"));
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + type + "::_counter");
                        body.Op("box", "int32");
                        body.Op("call", "string [mscorlib]System.String::Concat(object, object)");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Interfaces
            // --------------------------------------------------------------

            private void EmitInterfaces()
            {
                string ifaceName = TypeName("ICalculator");
                string iface = Ref(ifaceName);
                AddType(ifaceName);
                _il.Open(".class public interface abstract auto ansi '" + ifaceName + "'");

                BodylessMethod(ifaceName,
                    "public hidebysig abstract virtual newslot instance int32 'Compute'(int32 value) cil managed",
                    "Compute(int32)");
                BodylessMethod(ifaceName,
                    "public hidebysig specialname abstract virtual newslot instance int32 'get_Total'() cil managed",
                    "get_Total()");
                EmitProperty("instance int32 'Total'()", "get_Total", null, ifaceName, "Total");

                _il.Close();
                _il.Line();

                string calculatorName = TypeName("Calculator");
                string calculator = Ref(calculatorName);
                AddType(calculatorName);
                _il.Open(".class public auto ansi '" + calculatorName + "' extends [mscorlib]System.Object implements " + iface);
                EmitField(calculatorName, "private", "int32", "_total");
                _il.Line();

                Method(calculatorName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'() cil managed",
                    ".ctor()", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        Ldarg(body, 0);
                        Ldc(body, 0);
                        body.Op("stfld", "int32 " + calculator + "::_total");
                        body.Op("ret");
                    });

                Method(calculatorName,
                    "public hidebysig final virtual newslot instance int32 'Compute'(int32 value) cil managed",
                    "Compute(int32)", null, 4,
                    delegate(BodyWriter body)
                    {
                        // _total += value * 2; return _total;
                        Ldarg(body, 0);
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + calculator + "::_total");
                        Ldarg(body, 1);
                        Ldc(body, 2);
                        body.Op("mul");
                        body.Op("add");
                        body.Op("stfld", "int32 " + calculator + "::_total");
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + calculator + "::_total");
                        body.Op("ret");
                    });

                Method(calculatorName,
                    "public hidebysig specialname final virtual newslot instance int32 'get_Total'() cil managed",
                    "get_Total()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + calculator + "::_total");
                        body.Op("ret");
                    });

                EmitProperty("instance int32 'Total'()", "get_Total", null, calculatorName, "Total");

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Generics
            // --------------------------------------------------------------

            private void EmitGenerics()
            {
                string typeName = TypeName("Container`1");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public auto ansi beforefieldinit '" + typeName + "' extends [mscorlib]System.Object");
                _il.Line(".genericparams (T)");
                _il.Line(".constraint !0 = [mscorlib]System.IComparable");
                _il.Line(".gpflags !0 = reference");
                EmitField(typeName, "private", "!0", "_value");
                _il.Line();

                Method(typeName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'(!0 value) cil managed",
                    ".ctor(!0)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("stfld", "!0 " + type + "::_value");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig instance !0 'Get'() cil managed",
                    "Get()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldfld", "!0 " + type + "::_value");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig instance void 'Set'(!0 value) cil managed",
                    "Set(!0)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("stfld", "!0 " + type + "::_value");
                        body.Op("ret");
                    });

                EmitProperty("instance !0 'Value'()", "Get", "Set", typeName, "Value");

                Method(typeName,
                    "public hidebysig static !!0 'Max'(!!0 left, !!0 right) cil managed genericparams (T)",
                    "Max(!!0,!!0)",
                    new string[] { "!!0 V_0" }, 2, null,
                    delegate(BodyWriter body)
                    {
                        string keepRight = body.NewLabel();
                        string done = body.NewLabel();
                        _il.Line(".constraint !!0 = [mscorlib]System.IComparable");
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("box", "!!0");
                        body.Op("call", "instance int32 [mscorlib]System.IComparable::CompareTo(object)");
                        Ldc(body, 0);
                        body.Op("ble", keepRight);
                        Ldarg(body, 0);
                        body.Op("br", done);
                        body.Mark(keepRight);
                        Ldarg(body, 1);
                        body.Mark(done);
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Inheritance
            // --------------------------------------------------------------

            private void EmitInheritance()
            {
                string baseName = TypeName("BaseThing");
                string baseType = Ref(baseName);
                AddType(baseName);
                _il.Open(".class public auto ansi '" + baseName + "' extends [mscorlib]System.Object");
                EmitField(baseName, "family", "string", "_name");
                _il.Line();

                Method(baseName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'(string name) cil managed",
                    ".ctor(string)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("stfld", "string " + baseType + "::_name");
                        body.Op("ret");
                    });

                Method(baseName,
                    "public hidebysig virtual instance string 'Describe'() cil managed",
                    "Describe()", null, 2,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote("BaseThing("));
                        Ldarg(body, 0);
                        body.Op("ldfld", "string " + baseType + "::_name");
                        body.Op("ldstr", Quote(")"));
                        body.Op("call", "string [mscorlib]System.String::Concat(string, string, string)");
                        body.Op("ret");
                    });

                Method(baseName,
                    "public hidebysig newslot virtual instance int32 'Weight'() cil managed",
                    "Weight()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 10);
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();

                string derivedName = TypeName("DerivedThing");
                AddType(derivedName);
                _il.Open(".class public auto ansi '" + derivedName + "' extends " + baseType);

                Method(derivedName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'(string name) cil managed",
                    ".ctor(string)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("call", "instance void " + baseType + "::.ctor(string)");
                        body.Op("ret");
                    });

                Method(derivedName,
                    "public hidebysig virtual instance string 'Describe'() cil managed",
                    "Describe()", null, 1,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote("DerivedThing"));
                        body.Op("ret");
                    });

                // A real .override: the method has its own name but is wired into the base
                // slot through the MethodImpl table.
                Method(derivedName,
                    "public hidebysig virtual instance int32 'WeightCore'() cil managed",
                    "WeightCore()", null, 1,
                    ".override instance int32 " + baseType + "::Weight()",
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 42);
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Properties
            // --------------------------------------------------------------

            private void EmitProperties()
            {
                string typeName = TypeName("PropertyBag");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public auto ansi '" + typeName + "' extends [mscorlib]System.Object");
                EmitField(typeName, "private", "int32", "_count");
                EmitField(typeName, "private", "string", "_name");
                _il.Line();

                EmitDefaultConstructor(typeName, "[mscorlib]System.Object");

                Method(typeName,
                    "public hidebysig specialname instance int32 'get_Count'() cil managed",
                    "get_Count()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + type + "::_count");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig specialname instance void 'set_Count'(int32 value) cil managed",
                    "set_Count(int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("stfld", "int32 " + type + "::_count");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig specialname instance string 'get_Name'() cil managed",
                    "get_Name()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldfld", "string " + type + "::_name");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig specialname instance void 'set_Name'(string value) cil managed",
                    "set_Name(string)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("stfld", "string " + type + "::_name");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig specialname instance int32 'get_Item'(int32 index) cil managed",
                    "get_Item(int32)", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 1);
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig specialname instance void 'set_Item'(int32 index, int32 value) cil managed",
                    "set_Item(int32,int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 2);
                        body.Op("stfld", "int32 " + type + "::_count");
                        body.Op("ret");
                    });

                EmitProperty("instance int32 'Count'()", "get_Count", "set_Count", typeName, "Count");
                EmitProperty("instance string 'Name'()", "get_Name", "set_Name", typeName, "Name");
                EmitProperty("instance int32 'Item'(int32)", "get_Item", "set_Item", typeName, "Item(int32)");

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Delegates and events
            // --------------------------------------------------------------

            private void EmitDelegate()
            {
                string typeName = TypeName("Callback");
                AddType(typeName);
                _il.Open(".class public auto ansi sealed '" + typeName + "' extends [mscorlib]System.MulticastDelegate");

                BodylessMethod(typeName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'(object sender, native int method) runtime managed",
                    ".ctor(object,native int)");
                BodylessMethod(typeName,
                    "public hidebysig virtual instance void 'Invoke'(string message) runtime managed",
                    "Invoke(string)");

                _il.Close();
                _il.Line();
            }

            private void EmitEvents()
            {
                string callbackName = TypeName("Callback");
                string callback = Ref(callbackName);
                string typeName = TypeName("EventSource");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public auto ansi '" + typeName + "' extends [mscorlib]System.Object");
                EmitField(typeName, "private", callback, "_handlers");
                _il.Line();

                EmitDefaultConstructor(typeName, "[mscorlib]System.Object");

                Method(typeName,
                    "public hidebysig specialname instance void 'add_Changed'(" + callback + " value) cil managed",
                    "add_Changed(" + callbackName + ")", null, 3,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 0);
                        body.Op("ldfld", callback + " " + type + "::_handlers");
                        Ldarg(body, 1);
                        body.Op("call", "[mscorlib]System.Delegate [mscorlib]System.Delegate::Combine([mscorlib]System.Delegate, [mscorlib]System.Delegate)");
                        body.Op("castclass", callback);
                        body.Op("stfld", callback + " " + type + "::_handlers");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig specialname instance void 'remove_Changed'(" + callback + " value) cil managed",
                    "remove_Changed(" + callbackName + ")", null, 3,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        Ldarg(body, 0);
                        body.Op("ldfld", callback + " " + type + "::_handlers");
                        Ldarg(body, 1);
                        body.Op("call", "[mscorlib]System.Delegate [mscorlib]System.Delegate::Remove([mscorlib]System.Delegate, [mscorlib]System.Delegate)");
                        body.Op("castclass", callback);
                        body.Op("stfld", callback + " " + type + "::_handlers");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig instance void 'Raise'(string message) cil managed",
                    "Raise(string)", null, 2,
                    delegate(BodyWriter body)
                    {
                        string invoke = body.NewLabel();
                        Ldarg(body, 0);
                        body.Op("ldfld", callback + " " + type + "::_handlers");
                        body.Op("dup");
                        body.Op("brtrue", invoke);
                        body.Op("pop");
                        body.Op("ret");
                        body.Mark(invoke);
                        Ldarg(body, 1);
                        body.Op("callvirt", "instance void " + callback + "::Invoke(string)");
                        body.Op("ret");
                    });

                EmitEvent("specialname " + callback + " 'Changed'", "add_Changed", "remove_Changed", typeName, "Changed");

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Lambdas (captured closure)
            // --------------------------------------------------------------

            private void EmitLambdas()
            {
                string holderName = TypeName("LambdaHolder");
                string displayName = NestedName("LambdaHolder", "<>c__DisplayClass0");
                string display = Ref(displayName);
                AddType(holderName);
                AddType(displayName);

                _il.Open(".class public auto ansi '" + holderName + "' extends [mscorlib]System.Object");
                _il.Open(".class nested private sealed auto ansi '" + displayName + "' extends [mscorlib]System.Object");
                EmitField(displayName, "public", "int32", "offset");
                _il.Line();

                Method(displayName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'() cil managed",
                    ".ctor()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        body.Op("ret");
                    });

                Method(displayName,
                    "public hidebysig instance int32 '<Run>b__0'(int32 x) cil managed",
                    "<Run>b__0(int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 1);
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + display + "::offset");
                        body.Op("add");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();

                EmitDefaultConstructor(holderName, "[mscorlib]System.Object");

                Method(holderName,
                    "public hidebysig static [mscorlib]System.Func`2<int32, int32> 'Make'(int32 offset) cil managed",
                    "Make(int32)",
                    new string[] { display + " V_0" }, 3,
                    delegate(BodyWriter body)
                    {
                        body.Op("newobj", "instance void " + display + "::.ctor()");
                        Stloc(body, 0);
                        Ldloc(body, 0);
                        Ldarg(body, 0);
                        body.Op("stfld", "int32 " + display + "::offset");
                        Ldloc(body, 0);
                        body.Op("ldftn", "instance int32 " + display + "::<Run>b__0(int32)");
                        body.Op("newobj", "instance void [mscorlib]System.Func`2<int32, int32>::.ctor(object, native int)");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Iterators
            // --------------------------------------------------------------

            private void EmitIterators()
            {
                string factoryName = TypeName("IteratorFactory");
                string machineName = NestedName("IteratorFactory", "<GetNumbers>d__0");
                string machine = Ref(machineName);
                AddType(factoryName);
                AddType(machineName);

                _il.Open(".class public auto ansi '" + factoryName + "' extends [mscorlib]System.Object");
                _il.Open(".class nested private sealed auto ansi '" + machineName + "' implements " +
                         "[mscorlib]System.Collections.Generic.IEnumerator`1<object>, " +
                         "[mscorlib]System.Collections.IEnumerator, [mscorlib]System.IDisposable");

                EmitField(machineName, "private", "int32", "<>1__state");
                EmitField(machineName, "private", "object", "<>2__current");
                _il.Line();

                Method(machineName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'(int32 state) cil managed",
                    ".ctor(int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        body.Op("ret");
                    });

                Method(machineName,
                    "public final virtual newslot instance bool 'MoveNext'() cil managed",
                    "MoveNext()",
                    new string[] { "int32 V_0" }, 2,
                    delegate(BodyWriter body)
                    {
                        string first = body.NewLabel();
                        string second = body.NewLabel();
                        string finish = body.NewLabel();

                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + machine + "::<>1__state");
                        Ldc(body, 1);
                        body.Op("add");
                        Stloc(body, 0);
                        Ldloc(body, 0);
                        body.Op("switch", "(" + first + ", " + second + ", " + finish + ")");
                        body.Op("br", finish);

                        body.Mark(first);
                        Ldarg(body, 0);
                        Ldc(body, 0);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        Ldarg(body, 0);
                        body.Op("ldstr", Quote("one"));
                        body.Op("stfld", "object " + machine + "::<>2__current");
                        Ldc(body, 1);
                        body.Op("ret");

                        body.Mark(second);
                        Ldarg(body, 0);
                        Ldc(body, 1);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        Ldarg(body, 0);
                        body.Op("ldstr", Quote("two"));
                        body.Op("stfld", "object " + machine + "::<>2__current");
                        Ldc(body, 1);
                        body.Op("ret");

                        body.Mark(finish);
                        Ldarg(body, 0);
                        Ldc(body, -1);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        Ldc(body, 0);
                        body.Op("ret");
                    });

                Method(machineName,
                    "public final virtual newslot instance object 'get_Current'() cil managed",
                    "get_Current()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldfld", "object " + machine + "::<>2__current");
                        body.Op("ret");
                    });

                Method(machineName,
                    "public final virtual newslot instance void 'Reset'() cil managed",
                    "Reset()", null, 1,
                    delegate(BodyWriter body) { body.Op("ret"); });

                Method(machineName,
                    "public final virtual newslot instance void 'Dispose'() cil managed",
                    "Dispose()", null, 1,
                    delegate(BodyWriter body) { body.Op("ret"); });

                EmitProperty("instance object 'Current'()", "get_Current", null, machineName, "Current");

                _il.Close();
                _il.Line();

                EmitDefaultConstructor(factoryName, "[mscorlib]System.Object");

                Method(factoryName,
                    "public hidebysig static [mscorlib]System.Collections.Generic.IEnumerable`1<object> 'GetNumbers'() cil managed",
                    "GetNumbers()",
                    new string[] { machine + " V_0" }, 2,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, -1);
                        body.Op("newobj", "instance void " + machine + "::.ctor(int32)");
                        Stloc(body, 0);
                        Ldloc(body, 0);
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Async state machine
            // --------------------------------------------------------------

            private void EmitAsyncStateMachine()
            {
                string runnerName = TypeName("AsyncRunner");
                string machineName = NestedName("AsyncRunner", "<RunAsync>d__0");
                string machine = Ref(machineName);
                AddType(runnerName);
                AddType(machineName);

                _il.Open(".class public auto ansi '" + runnerName + "' extends [mscorlib]System.Object");
                _il.Open(".class nested private sealed auto ansi '" + machineName + "' implements " +
                         "[mscorlib]System.Runtime.CompilerServices.IAsyncStateMachine");

                EmitField(machineName, "public", "int32", "<>1__state");
                EmitField(machineName, "public", "[mscorlib]System.Runtime.CompilerServices.AsyncTaskMethodBuilder", "<>t__builder");
                EmitField(machineName, "private", "[mscorlib]System.Runtime.CompilerServices.TaskAwaiter", "<>u__1");
                _il.Line();

                Method(machineName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'(int32 state) cil managed",
                    ".ctor(int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        body.Op("ret");
                    });

                Method(machineName,
                    "public hidebysig instance [mscorlib]System.Threading.Tasks.Task 'get_Task'() cil managed",
                    "get_Task()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldflda", "[mscorlib]System.Runtime.CompilerServices.AsyncTaskMethodBuilder " + machine + "::<>t__builder");
                        body.Op("call", "instance [mscorlib]System.Threading.Tasks.Task [mscorlib]System.Runtime.CompilerServices.AsyncTaskMethodBuilder::get_Task()");
                        body.Op("ret");
                    });

                Method(machineName,
                    "public final virtual newslot instance void 'MoveNext'() cil managed",
                    "MoveNext()",
                    new string[] { "[mscorlib]System.Exception V_0" }, 3,
                    delegate(BodyWriter body)
                    {
                        string skip = body.NewLabel();
                        string success = body.NewLabel();
                        string fault = body.NewLabel();

                        _il.Line(".try");
                        _il.Line("{");
                        _il.Indent();
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + machine + "::<>1__state");
                        Ldc(body, -1);
                        body.Op("bne.un", skip);
                        Ldarg(body, 0);
                        Ldc(body, 0);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        // Every exit from a protected region must be a leave; a conditional
                        // branch may only target an instruction inside the same region.
                        body.Mark(skip);
                        body.Op("leave", success);
                        _il.Dedent();
                        _il.Line("}");
                        _il.Line("catch [mscorlib]System.Exception");
                        _il.Line("{");
                        _il.Indent();
                        Stloc(body, 0);
                        body.Op("leave", fault);
                        _il.Dedent();
                        _il.Line("}");

                        body.Mark(success);
                        Ldarg(body, 0);
                        body.Op("ldflda", "[mscorlib]System.Runtime.CompilerServices.AsyncTaskMethodBuilder " + machine + "::<>t__builder");
                        body.Op("call", "instance void [mscorlib]System.Runtime.CompilerServices.AsyncTaskMethodBuilder::SetResult()");
                        Ldarg(body, 0);
                        Ldc(body, -1);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        body.Op("ret");

                        body.Mark(fault);
                        Ldarg(body, 0);
                        body.Op("ldflda", "[mscorlib]System.Runtime.CompilerServices.AsyncTaskMethodBuilder " + machine + "::<>t__builder");
                        Ldloc(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Runtime.CompilerServices.AsyncTaskMethodBuilder::SetException([mscorlib]System.Exception)");
                        Ldarg(body, 0);
                        Ldc(body, -1);
                        body.Op("stfld", "int32 " + machine + "::<>1__state");
                        body.Op("ret");
                    });

                Method(machineName,
                    "public final virtual newslot instance void 'SetStateMachine'([mscorlib]System.Runtime.CompilerServices.IAsyncStateMachine stateMachine) cil managed",
                    "SetStateMachine(" + "[mscorlib]System.Runtime.CompilerServices.IAsyncStateMachine)", null, 1,
                    delegate(BodyWriter body) { body.Op("ret"); });

                _il.Close();
                _il.Line();

                EmitDefaultConstructor(runnerName, "[mscorlib]System.Object");

                Method(runnerName,
                    "public hidebysig static [mscorlib]System.Threading.Tasks.Task 'RunAsync'() cil managed",
                    "RunAsync()",
                    new string[] { machine + " V_0" }, 2,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, -1);
                        body.Op("newobj", "instance void " + machine + "::.ctor(int32)");
                        Stloc(body, 0);
                        // Run the machine once: the builder completes the task from MoveNext.
                        Ldloc(body, 0);
                        body.Op("call", "instance void " + machine + "::MoveNext()");
                        Ldloc(body, 0);
                        body.Op("call", "instance [mscorlib]System.Threading.Tasks.Task " + machine + "::get_Task()");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Static fields
            // --------------------------------------------------------------

            private void EmitStaticFields()
            {
                string typeName = TypeName("Counters");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public auto ansi beforefieldinit '" + typeName + "' extends [mscorlib]System.Object");
                EmitField(typeName, "public static", "int32", "Total");
                EmitField(typeName, "public static initonly", "string", "Name");
                EmitField(typeName, "private static", "int32", "Hits");
                EmitLiteralField(typeName, "public static literal", "int32", "Limit", "100");
                _il.Line();

                Method(typeName,
                    "private hidebysig specialname rtspecialname static void '.cctor'() cil managed",
                    ".cctor()", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 5);
                        body.Op("stsfld", "int32 " + type + "::Total");
                        body.Op("ldstr", Quote("fixture"));
                        body.Op("stsfld", "string " + type + "::Name");
                        Ldc(body, 0);
                        body.Op("stsfld", "int32 " + type + "::Hits");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static int32 'Bump'() cil managed",
                    "Bump()", null, 2,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldsfld", "int32 " + type + "::Hits");
                        Ldc(body, 1);
                        body.Op("add");
                        body.Op("dup");
                        body.Op("stsfld", "int32 " + type + "::Hits");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static string 'Describe'() cil managed",
                    "Describe()", null, 2,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote("Limit="));
                        Ldc(body, 100);
                        body.Op("box", "int32");
                        body.Op("call", "string [mscorlib]System.String::Concat(object, object)");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Exception handling
            // --------------------------------------------------------------

            private void EmitExceptionHandling()
            {
                string type = TypeName("Guarded");
                AddType(type);
                _il.Open(".class public auto ansi '" + type + "' extends [mscorlib]System.Object");

                Method(type,
                    "public hidebysig static int32 'Divide'(int32 left, int32 right) cil managed",
                    "Divide(int32,int32)",
                    new string[] { "int32 V_0", "[mscorlib]System.DivideByZeroException V_1" }, 2,
                    delegate(BodyWriter body)
                    {
                        string done = body.NewLabel();

                        // A protected region is either catch/filter clauses or a single
                        // finally/fault, never both (ECMA-335 II.19). The combination is
                        // therefore emitted as a nested try: the outer region owns the
                        // finally, the inner one the catch.
                        _il.Line(".try");
                        _il.Line("{");
                        _il.Indent();
                        _il.Line(".try");
                        _il.Line("{");
                        _il.Indent();
                        Ldarg(body, 0);
                        Ldarg(body, 1);
                        body.Op("div");
                        Stloc(body, 0);
                        body.Op("leave", done);
                        _il.Dedent();
                        _il.Line("}");
                        _il.Line("catch [mscorlib]System.DivideByZeroException");
                        _il.Line("{");
                        _il.Indent();
                        Stloc(body, 1);
                        Ldc(body, -1);
                        Stloc(body, 0);
                        body.Op("leave", done);
                        _il.Dedent();
                        _il.Line("}");
                        _il.Dedent();
                        _il.Line("}");
                        _il.Line("finally");
                        _il.Line("{");
                        _il.Indent();
                        body.Op("nop");
                        body.Op("endfinally");
                        _il.Dedent();
                        _il.Line("}");

                        body.Mark(done);
                        Ldloc(body, 0);
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static int32 'Filtered'(int32 value) cil managed",
                    "Filtered(int32)",
                    new string[] { "int32 V_0", "[mscorlib]System.Exception V_1" }, 2,
                    delegate(BodyWriter body)
                    {
                        string raise = body.NewLabel();
                        string done = body.NewLabel();

                        _il.Line(".try");
                        _il.Line("{");
                        _il.Indent();
                        Ldarg(body, 0);
                        Ldc(body, 0);
                        body.Op("blt", raise);
                        Ldarg(body, 0);
                        Stloc(body, 0);
                        body.Op("leave", done);
                        body.Mark(raise);
                        body.Op("newobj", "instance void [mscorlib]System.Exception::.ctor()");
                        body.Op("throw");
                        _il.Dedent();
                        _il.Line("}");
                        _il.Line("filter");
                        _il.Line("{");
                        _il.Indent();
                        Stloc(body, 1);
                        Ldc(body, 1);
                        body.Op("endfilter");
                        _il.Dedent();
                        _il.Line("}");
                        _il.Line("{");
                        _il.Indent();
                        Stloc(body, 1);
                        Ldc(body, -1);
                        Stloc(body, 0);
                        body.Op("leave", done);
                        _il.Dedent();
                        _il.Line("}");

                        body.Mark(done);
                        Ldloc(body, 0);
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // P/Invoke
            // --------------------------------------------------------------

            private void EmitPInvoke()
            {
                string typeName = TypeName("NativeMethods");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public abstract sealed auto ansi '" + typeName + "' extends [mscorlib]System.Object");

                BodylessMethod(typeName,
                    "public hidebysig static pinvokeimpl(\"kernel32.dll\" winapi) int32 'GetTickCount'() cil managed preservesig",
                    "GetTickCount()");
                BodylessMethod(typeName,
                    "public hidebysig static pinvokeimpl(\"kernel32.dll\" winapi) int32 'GetCurrentProcessId'() cil managed preservesig",
                    "GetCurrentProcessId()");
                BodylessMethod(typeName,
                    "public hidebysig static pinvokeimpl(\"user32.dll\" winapi) int32 'MessageBox'(native int hWnd, string text, string caption, int32 flags) cil managed preservesig",
                    "MessageBox(native int,string,string,int32)");

                Method(typeName,
                    "public hidebysig static int32 'Tick'() cil managed",
                    "Tick()", null, 1,
                    delegate(BodyWriter body)
                    {
                        body.Op("call", "int32 " + type + "::GetTickCount()");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Strings
            // --------------------------------------------------------------

            private void EmitStrings()
            {
                string typeName = TypeName("TextFactory");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public auto ansi '" + typeName + "' extends [mscorlib]System.Object");

                string unicode = "\u041F\u0440\u0438\u0432\u0435\u0442, \u043C\u0438\u0440" +
                                 " / \u03B1\u03B2\u03B3\u03B4 / \u65E5\u672C\u8A9E / \uD83D\uDE00";
                string escapes = "tab:\tquote:'slash:\\ newline:\n//not a comment";

                Method(typeName,
                    "public hidebysig static string 'Unicode'() cil managed",
                    "Unicode()", null, 1,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote(unicode));
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static string 'Escapes'() cil managed",
                    "Escapes()", null, 1,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote(escapes));
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static string 'LongText'() cil managed",
                    "LongText()", null, 1,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote(BuildLongText()));
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static string 'Combine'() cil managed",
                    "Combine()", null, 2,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote("unicode="));
                        body.Op("call", "string " + type + "::Unicode()");
                        body.Op("call", "string [mscorlib]System.String::Concat(string, string)");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            private string BuildLongText()
            {
                StringBuilder text = new StringBuilder(1200);
                text.Append("0123456789abcdef");
                int target = 1024 + _random.Next(256);
                while (text.Length < target)
                {
                    char value = (char)('a' + _random.Next(26));
                    text.Append(value);
                }
                return text.ToString();
            }

            // --------------------------------------------------------------
            // Switch
            // --------------------------------------------------------------

            private void EmitSwitch()
            {
                string type = TypeName("Branching");
                AddType(type);
                _il.Open(".class public auto ansi '" + type + "' extends [mscorlib]System.Object");

                int cases = 3 + _random.Next(4);

                Method(type,
                    "public hidebysig static int32 'Classify'(int32 value) cil managed",
                    "Classify(int32)",
                    new string[] { "int32 V_0" }, 2,
                    delegate(BodyWriter body)
                    {
                        string done = body.NewLabel();
                        string[] labels = new string[cases];
                        for (int i = 0; i < labels.Length; i++)
                        {
                            labels[i] = body.NewLabel();
                        }

                        Ldarg(body, 0);
                        StringBuilder table = new StringBuilder("(");
                        for (int i = 0; i < labels.Length; i++)
                        {
                            if (i > 0)
                            {
                                table.Append(", ");
                            }
                            table.Append(labels[i]);
                        }
                        table.Append(")");
                        body.Op("switch", table.ToString());
                        Ldc(body, -1);
                        Stloc(body, 0);
                        body.Op("br", done);

                        for (int i = 0; i < labels.Length; i++)
                        {
                            body.Mark(labels[i]);
                            Ldc(body, 10 * (i + 1) + _options.Seed % 7);
                            Stloc(body, 0);
                            body.Op("br", done);
                        }

                        body.Mark(done);
                        Ldloc(body, 0);
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static int32 'Sign'(int32 value) cil managed",
                    "Sign(int32)", null, 1,
                    delegate(BodyWriter body)
                    {
                        string negative = body.NewLabel();
                        string positive = body.NewLabel();
                        Ldarg(body, 0);
                        Ldc(body, 0);
                        body.Op("blt", negative);
                        Ldarg(body, 0);
                        Ldc(body, 0);
                        body.Op("bgt", positive);
                        Ldc(body, 0);
                        body.Op("ret");
                        body.Mark(negative);
                        Ldc(body, -1);
                        body.Op("ret");
                        body.Mark(positive);
                        Ldc(body, 1);
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Nested types
            // --------------------------------------------------------------

            private void EmitNestedTypes()
            {
                string outerName = TypeName("Outer");
                string nestedName = NestedName("Outer", "Nested");
                string deepName = nestedName + "/Deep";
                string outer = Ref(outerName);
                string nested = Ref(nestedName);
                AddType(outerName);
                AddType(nestedName);
                AddType(deepName);

                _il.Open(".class public auto ansi '" + outerName + "' extends [mscorlib]System.Object");
                EmitField(outerName, "private", "int32", "_value");
                _il.Line();

                EmitDefaultConstructor(outerName, "[mscorlib]System.Object");

                Method(outerName,
                    "public hidebysig instance int32 'Get'() cil managed",
                    "Get()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + outer + "::_value");
                        body.Op("ret");
                    });

                _il.Open(".class nested public auto ansi '" + nestedName + "' extends [mscorlib]System.Object");
                EmitField(nestedName, "public", "int32", "Value");
                _il.Line();

                Method(nestedName,
                    "public hidebysig specialname rtspecialname instance void '.ctor'() cil managed",
                    ".ctor()", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("call", "instance void [mscorlib]System.Object::.ctor()");
                        Ldarg(body, 0);
                        Ldc(body, 3);
                        body.Op("stfld", "int32 " + nested + "::Value");
                        body.Op("ret");
                    });

                Method(nestedName,
                    "public hidebysig instance int32 'Twice'() cil managed",
                    "Twice()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("ldfld", "int32 " + nested + "::Value");
                        Ldc(body, 2);
                        body.Op("mul");
                        body.Op("ret");
                    });

                _il.Open(".class nested public auto ansi '" + deepName + "' extends [mscorlib]System.Object");
                EmitDefaultConstructor(deepName, "[mscorlib]System.Object");
                Method(deepName,
                    "public hidebysig static string 'Name'() cil managed",
                    "Name()", null, 1,
                    delegate(BodyWriter body)
                    {
                        body.Op("ldstr", Quote("deep"));
                        body.Op("ret");
                    });
                _il.Close();
                _il.Line();

                _il.Close();
                _il.Line();

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Arrays
            // --------------------------------------------------------------

            private void EmitArrays()
            {
                string type = TypeName("Arrays");
                AddType(type);
                _il.Open(".class public auto ansi '" + type + "' extends [mscorlib]System.Object");

                Method(type,
                    "public hidebysig static int32 'Sum'() cil managed",
                    "Sum()",
                    new string[] { "int32[] V_0" }, 4,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 3);
                        body.Op("newarr", "int32");
                        Stloc(body, 0);

                        for (int i = 0; i < 3; i++)
                        {
                            Ldloc(body, 0);
                            Ldc(body, i);
                            Ldc(body, (i + 1) * 5);
                            body.Op("stelem.i4");
                        }

                        Ldloc(body, 0);
                        Ldc(body, 0);
                        body.Op("ldelem.i4");
                        Ldloc(body, 0);
                        Ldc(body, 1);
                        body.Op("ldelem.i4");
                        body.Op("add");
                        Ldloc(body, 0);
                        Ldc(body, 2);
                        body.Op("ldelem.i4");
                        body.Op("add");
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static int32 'Matrix'() cil managed",
                    "Matrix()",
                    new string[] { "int32[,] V_0" }, 4,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 2);
                        Ldc(body, 3);
                        body.Op("newobj", "instance void int32[,]::.ctor(int32, int32)");
                        Stloc(body, 0);

                        // The direct accessors are what the C# and VB compilers emit for a
                        // rectangular array; they also avoid the object boxing round trip.
                        Ldloc(body, 0);
                        Ldc(body, 0);
                        Ldc(body, 1);
                        Ldc(body, 42);
                        body.Op("call", "instance void int32[,]::Set(int32, int32, int32)");

                        Ldloc(body, 0);
                        Ldc(body, 0);
                        Ldc(body, 1);
                        body.Op("call", "instance int32 int32[,]::Get(int32, int32)");
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static int32 'Jagged'() cil managed",
                    "Jagged()",
                    new string[] { "int32[][] V_0" }, 3,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 2);
                        body.Op("newarr", "int32[]");
                        Stloc(body, 0);

                        Ldloc(body, 0);
                        Ldc(body, 0);
                        Ldc(body, 3);
                        body.Op("newarr", "int32");
                        body.Op("stelem.ref");

                        Ldloc(body, 0);
                        Ldc(body, 0);
                        body.Op("ldelem.ref");
                        body.Op("ldlen");
                        body.Op("conv.i4");
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static string 'Names'() cil managed",
                    "Names()",
                    new string[] { "string[] V_0" }, 3,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 2);
                        body.Op("newarr", "string");
                        Stloc(body, 0);

                        Ldloc(body, 0);
                        Ldc(body, 0);
                        body.Op("ldstr", Quote("alpha"));
                        body.Op("stelem.ref");
                        Ldloc(body, 0);
                        Ldc(body, 1);
                        body.Op("ldstr", Quote("beta"));
                        body.Op("stelem.ref");

                        Ldloc(body, 0);
                        Ldc(body, 1);
                        body.Op("ldelem.ref");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Boxing
            // --------------------------------------------------------------

            private void EmitBoxing()
            {
                string type = TypeName("Boxing");
                AddType(type);
                _il.Open(".class public auto ansi '" + type + "' extends [mscorlib]System.Object");

                Method(type,
                    "public hidebysig static object 'ToObject'(int32 value) cil managed",
                    "ToObject(int32)", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("box", "int32");
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static int32 'FromObject'(object value) cil managed",
                    "FromObject(object)", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("unbox.any", "int32");
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static bool 'IsText'(object value) cil managed",
                    "IsText(object)", null, 2,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("isinst", "string");
                        body.Op("ldnull");
                        body.Op("cgt.un");
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static string 'AsText'(object value) cil managed",
                    "AsText(object)", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldarg(body, 0);
                        body.Op("castclass", "string");
                        body.Op("ret");
                    });

                Method(type,
                    "public hidebysig static string 'Boxed'() cil managed",
                    "Boxed()", null, 1,
                    delegate(BodyWriter body)
                    {
                        Ldc(body, 42);
                        body.Op("box", "int32");
                        body.Op("callvirt", "instance string [mscorlib]System.Object::ToString()");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }

            // --------------------------------------------------------------
            // Recursion
            // --------------------------------------------------------------

            private void EmitRecursion()
            {
                string typeName = TypeName("Recursion");
                string type = Ref(typeName);
                AddType(typeName);
                _il.Open(".class public auto ansi '" + typeName + "' extends [mscorlib]System.Object");

                Method(typeName,
                    "public hidebysig static int32 'Factorial'(int32 n) cil managed",
                    "Factorial(int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        string baseCase = body.NewLabel();
                        Ldarg(body, 0);
                        Ldc(body, 1);
                        body.Op("ble", baseCase);
                        Ldarg(body, 0);
                        Ldarg(body, 0);
                        Ldc(body, 1);
                        body.Op("sub");
                        body.Op("call", "int32 " + type + "::Factorial(int32)");
                        body.Op("mul");
                        body.Op("ret");
                        body.Mark(baseCase);
                        Ldc(body, 1);
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static int32 'Fibonacci'(int32 n) cil managed",
                    "Fibonacci(int32)", null, 2,
                    delegate(BodyWriter body)
                    {
                        string baseCase = body.NewLabel();
                        Ldarg(body, 0);
                        Ldc(body, 2);
                        body.Op("blt", baseCase);
                        Ldarg(body, 0);
                        Ldc(body, 1);
                        body.Op("sub");
                        body.Op("call", "int32 " + type + "::Fibonacci(int32)");
                        Ldarg(body, 0);
                        Ldc(body, 2);
                        body.Op("sub");
                        body.Op("call", "int32 " + type + "::Fibonacci(int32)");
                        body.Op("add");
                        body.Op("ret");
                        body.Mark(baseCase);
                        Ldarg(body, 0);
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static bool 'Even'(int32 n) cil managed",
                    "Even(int32)", null, 1,
                    delegate(BodyWriter body)
                    {
                        string odd = body.NewLabel();
                        Ldarg(body, 0);
                        body.Op("brtrue", odd);
                        Ldc(body, 1);
                        body.Op("ret");
                        body.Mark(odd);
                        Ldarg(body, 0);
                        Ldc(body, 1);
                        body.Op("sub");
                        body.Op("call", "bool " + type + "::Odd(int32)");
                        body.Op("ret");
                    });

                Method(typeName,
                    "public hidebysig static bool 'Odd'(int32 n) cil managed",
                    "Odd(int32)", null, 1,
                    delegate(BodyWriter body)
                    {
                        string even = body.NewLabel();
                        Ldarg(body, 0);
                        body.Op("brtrue", even);
                        Ldc(body, 0);
                        body.Op("ret");
                        body.Mark(even);
                        Ldarg(body, 0);
                        Ldc(body, 1);
                        body.Op("sub");
                        body.Op("call", "bool " + type + "::Even(int32)");
                        body.Op("ret");
                    });

                _il.Close();
                _il.Line();
            }
        }

        // ------------------------------------------------------------------
        // Low level writers
        // ------------------------------------------------------------------

        /// <summary>Line oriented IL writer with block indentation.</summary>
        private sealed class IlWriter
        {
            private readonly StringBuilder _text = new StringBuilder(16 * 1024);
            private int _indent;

            public void Line(string text)
            {
                for (int i = 0; i < _indent; i++)
                {
                    _text.Append("  ");
                }
                _text.Append(text).Append('\n');
            }

            public void Line()
            {
                _text.Append('\n');
            }

            public void Open(string header)
            {
                Line(header);
                Line("{");
                _indent++;
            }

            public void Close()
            {
                _indent--;
                Line("}");
            }

            public void Indent()
            {
                _indent++;
            }

            public void Dedent()
            {
                _indent--;
            }

            public override string ToString()
            {
                return _text.ToString();
            }
        }

        /// <summary>
        /// Emits the instruction stream of one method. Labels are allocated on demand, so a
        /// branch can target a label that is only defined later.
        /// </summary>
        private sealed class BodyWriter
        {
            private readonly IlWriter _il;
            private int _label;
            private string _pending;

            public BodyWriter(IlWriter il)
            {
                _il = il;
            }

            /// <summary>Allocates a fresh label name.</summary>
            public string NewLabel()
            {
                string label = "IL_" + _label.ToString("x4", CultureInfo.InvariantCulture);
                _label++;
                return label;
            }

            /// <summary>Attaches a label to the next instruction.</summary>
            public void Mark(string label)
            {
                if (_pending != null)
                {
                    Flush();
                }
                _pending = label;
            }

            public void Op(string opcode)
            {
                Emit(opcode, null);
            }

            public void Op(string opcode, string operand)
            {
                Emit(opcode, operand);
            }

            /// <summary>Emits a pending label that never got an instruction (end of body).</summary>
            public void Finish()
            {
                if (_pending != null)
                {
                    Flush();
                }
            }

            private void Emit(string opcode, string operand)
            {
                string label = _pending;
                _pending = null;
                if (label == null)
                {
                    label = NewLabel();
                }

                string text = label + ": " + opcode;
                if (!string.IsNullOrEmpty(operand))
                {
                    text += " " + operand;
                }
                _il.Line(text);
            }

            private void Flush()
            {
                string label = _pending;
                _pending = null;
                _il.Line(label + ": nop");
            }
        }

        /// <summary>
        /// Small xorshift generator. <see cref="System.Random"/> is not used because the
        /// sequence must be identical on every runtime, not just on one implementation.
        /// </summary>
        private sealed class FixtureRandom
        {
            private uint _state;

            public FixtureRandom(int seed)
            {
                _state = (uint)seed;
                if (_state == 0)
                {
                    _state = 0x9E3779B9u;
                }
            }

            public int Next(int maximum)
            {
                if (maximum <= 0)
                {
                    return 0;
                }

                return (int)(NextValue() % (uint)maximum);
            }

            private uint NextValue()
            {
                _state ^= _state << 13;
                _state ^= _state >> 17;
                _state ^= _state << 5;
                return _state;
            }
        }
    }
}
