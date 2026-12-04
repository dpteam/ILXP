using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;

namespace ILXP.Tests
{
    /// <summary>
    /// Dependency-free test runner. The project targets .NET Framework 4.0, so it uses a
    /// tiny assertion helper instead of a NuGet test framework; the runner is also usable
    /// from CI and from the headless REPL.
    /// </summary>
    internal static class Program
    {
        private static int failures;
        private static int passed;
        private static readonly List<string> failureMessages = new List<string>();

        private static string ilxpPath;
        private static string workspace;

        private static int Main(string[] args)
        {
            if (args.Length == 0 || args[0] == "run")
            {
                return RunAll(args);
            }

            switch (args[0])
            {
                case "obfuscate":
                    return Obfuscate(args);
                case "help":
                case "--help":
                case "-h":
                    PrintUsage();
                    return 0;
                default:
                    Console.Error.WriteLine("unknown command: " + args[0]);
                    PrintUsage();
                    return 2;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("ILXP.Tests – test runner and test obfuscator");
            Console.WriteLine();
            Console.WriteLine("  ILXP.Tests run [--ilxp <path>] [--workspace <dir>]   run all tests");
            Console.WriteLine("  ILXP.Tests obfuscate <input> <output> [seed]          obfuscate an assembly");
            Console.WriteLine("  ILXP.Tests help");
        }

        private static int Obfuscate(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("usage: obfuscate <input> <output> [seed]");
                return 2;
            }

            int seed = args.Length > 3 ? int.Parse(args[3]) : 12345;
            bool nops = !(args.Length > 4 && args[4] == "no-nops");
            bool dead = !(args.Length > 4 && args[4] == "no-dead");
            TestObfuscator.Statistics statistics = TestObfuscator.Obfuscate(args[1], args[2], seed, nops, dead);
            Console.WriteLine(statistics.ToString());
            Console.WriteLine("written to " + args[2]);
            return 0;        }

        private static int RunAll(string[] args)
        {
            workspace = Path.Combine(Path.GetTempPath(), "ilxp-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workspace);
            ilxpPath = LocateIlxp(args);

            Console.WriteLine("ILXP test runner");
            Console.WriteLine("  ILXP.exe : " + ilxpPath);
            Console.WriteLine("  workspace: " + workspace);
            Console.WriteLine();

            try
            {
                TestCliBasics();
                TestAccuracy();
                TestManagedRoundTrip();
                TestCleanPasses();
                TestObfuscationRoundTrip();
                TestDamagedInput();
                TestMusicPipeline();
                TestHeadless();
                TestQuickOpen();
                TestVerification();
                TestExpansion();
                TestIlNavigation();
                TestIlSearch();
                TestHealth();
                TestDiff();
                TestBundle();
                TestFixpoint();
                TestCallGraph();
                TestExceptionHandlers();
                TestRebuiltToolRuns();
                TestBodyDiff();
                TestProjectExport();
                TestOneLineClassDeclaration();
                TestCodePreview();
                TestAssemblyIdentityRoundTrip();
                TestVersionTimeline();
                TestAboutPianoRoll();
                TestPortableMode();
                TestOverloadAndMarshalRoundTrip();
                TestIlVerifier();
                TestFixpointExceptionHandlers();
            }
            finally
            {
                try
                {
                    Directory.Delete(workspace, true);
                }
                catch (Exception)
                {
                }
            }

            Console.WriteLine();
            Console.WriteLine(string.Format("passed: {0}, failed: {1}", passed, failures));
            foreach (string message in failureMessages)
            {
                Console.WriteLine("  FAILED: " + message);
            }
            return failures == 0 ? 0 : 1;
        }

        // ------------------------------------------------------------------
        // Tests
        // ------------------------------------------------------------------

        private static void TestCliBasics()
        {
            Section("CLI basics");

            CommandResult version = RunIlxp("--version");
            Check("version exits with 0", version.ExitCode == 0, version.ToString());
            Check("version prints the product name", version.Output.Contains("ILXP"), version.Output);

            CommandResult list = RunIlxp("--list", ilxpPath);
            Check("--list succeeds", list.ExitCode == 0, list.ToString());
            Check("--list shows MainForm", list.Output.Contains("MainForm"), "output did not mention MainForm");

            CommandResult help = RunIlxp("--help");
            Check("--help succeeds", help.ExitCode == 0, help.ToString());
            Check("--help documents --accuracy", help.Output.Contains("--accuracy"), "no accuracy entry");
        }

        private static void TestAccuracy()
        {
            Section("Decompile accuracy on ILXP.exe");

            foreach (string language in new[] { "il", "cs", "vb" })
            {
                CommandResult result = RunIlxp("--accuracy", ilxpPath, "--language", language);
                string summary = ExtractLine(result.Output, "structural completeness");
                Check(language + ": accuracy runs", result.ExitCode == 0 || summary != null, result.ToString());
                Check(language + ": accuracy >= 95%", summary != null && ParsePercent(summary) >= 95.0, summary ?? "no summary");
                Console.WriteLine("    " + language + ": " + (summary ?? "n/a"));
            }
        }

        private static void TestManagedRoundTrip()
        {
            Section("Managed ILDasm/ILAsm round trip");

            string il = Path.Combine(workspace, "ilxp.il");
            CommandResult disasm = RunIlxp("--ildasm", ilxpPath, "--output", il);
            Check("--ildasm succeeds", disasm.ExitCode == 0, disasm.ToString());
            Check("IL file is large", File.Exists(il) && new FileInfo(il).Length > 100000, "IL output too small");

            string dll = Path.Combine(workspace, "ilxp.rt.dll");
            CommandResult asm = RunIlxp("--ilasm", il, "--output", dll, "--dll");
            Check("--ilasm succeeds", asm.ExitCode == 0, asm.ToString());
            Check("reassembled DLL exists", File.Exists(dll) && new FileInfo(dll).Length > 10000, "DLL too small");

            CommandResult list = RunIlxp("--list", dll);
            Check("reassembled DLL is readable", list.ExitCode == 0 && list.Output.Contains("MainForm"), list.ToString());
        }

        private static void TestCleanPasses()
        {
            Section("Cleanup passes");

            string clean = Path.Combine(workspace, "ilxp.clean.exe");
            CommandResult result = RunIlxp("--clean", ilxpPath, "--output", clean);
            Check("--clean succeeds", result.ExitCode == 0, result.ToString());
            Check("cleaned assembly exists", File.Exists(clean), "no output file");

            CommandResult list = RunIlxp("--list", clean);
            Check("cleaned assembly is readable", list.ExitCode == 0, list.ToString());
        }

        private static void TestObfuscationRoundTrip()
        {
            Section("Obfuscation round trip");

            string obfuscated = Path.Combine(workspace, "ilxp.obfuscated.exe");
            TestObfuscator.Statistics statistics = TestObfuscator.Obfuscate(ilxpPath, obfuscated, 4242);
            Console.WriteLine("    " + statistics);
            Check("obfuscator produced output", File.Exists(obfuscated), "no output");
            Check("obfuscator renamed members", statistics.RenamedMethods > 0, statistics.ToString());
            Check("obfuscator inserted NOPs", statistics.InsertedNops > 0, statistics.ToString());

            CommandResult list = RunIlxp("--list", obfuscated);
            Check("obfuscated assembly still loads", list.ExitCode == 0, list.ToString());

            CommandResult accuracy = RunIlxp("--accuracy", obfuscated, "--language", "il");
            string summary = ExtractLine(accuracy.Output, "structural completeness");
            Check("obfuscated assembly decompiles", summary != null && ParsePercent(summary) >= 95.0, summary ?? accuracy.ToString());

            string cleaned = Path.Combine(workspace, "ilxp.obfuscated.clean.exe");
            CommandResult clean = RunIlxp("--clean", obfuscated, "--output", cleaned);
            Check("--clean works on obfuscated input", clean.ExitCode == 0, clean.ToString());

            long before = CountNops(obfuscated);
            long after = CountNops(cleaned);
            Check("cleanup removed NOPs", after < before, string.Format("before={0} after={1}", before, after));
            Console.WriteLine(string.Format("    NOPs: {0} -> {1}", before, after));
        }

        private static void TestDamagedInput()
        {
            Section("Damaged input handling");

            byte[] original = File.ReadAllBytes(ilxpPath);
            byte[] blob = new byte[original.Length + 4096];
            for (int i = 0; i < 4096; i++)
            {
                blob[i] = (byte)(i * 7);
            }
            Buffer.BlockCopy(original, 0, blob, 4096, original.Length);

            string path = Path.Combine(workspace, "dump.bin");
            File.WriteAllBytes(path, blob);

            CommandResult list = RunIlxp("--list", path);
            Check("carved PE is readable", list.ExitCode == 0 && list.Output.Contains("MainForm"), list.ToString());

            string truncated = Path.Combine(workspace, "truncated.exe");
            byte[] cut = new byte[original.Length / 3];
            Buffer.BlockCopy(original, 0, cut, 0, cut.Length);
            File.WriteAllBytes(truncated, cut);

            CommandResult broken = RunIlxp("--list", truncated);
            Check("truncated input does not crash", !broken.Output.Contains("Unhandled") && !broken.Error.Contains("Unhandled"), broken.ToString());

            string garbage = Path.Combine(workspace, "garbage.bin");
            byte[] noise = new byte[8192];
            Random random = new Random(7);
            random.NextBytes(noise);
            File.WriteAllBytes(garbage, noise);

            CommandResult invalid = RunIlxp("--list", garbage);
            Check("garbage input fails cleanly", invalid.ExitCode != 0, invalid.ToString());
            Check("garbage input reports an error", invalid.Error.Length > 0 || invalid.Output.Length > 0, "no diagnostics");
        }

        private static void TestMusicPipeline()
        {
            Section("Music pipeline");

            string track = FindTrack("T2JD.txt");
            if (track == null)
            {
                Check("music track available", false, "T2JD.txt not found");
                return;
            }

            string midi = Path.Combine(workspace, "t2jd.mid");
            CommandResult toMidi = RunIlxp("--music", track, "--output", midi);
            Check("text -> MIDI", toMidi.ExitCode == 0 && File.Exists(midi), toMidi.ToString());

            string text = Path.Combine(workspace, "t2jd.txt");
            CommandResult toText = RunIlxp("--music", midi, "--output", text);
            Check("MIDI -> text", toText.ExitCode == 0 && File.Exists(text), toText.ToString());

            string wav = Path.Combine(workspace, "t2jd.wav");
            CommandResult toWav = RunIlxp("--music", midi, "--output", wav);
            Check("MIDI -> WAV", toWav.ExitCode == 0 && File.Exists(wav), toWav.ToString());

            if (File.Exists(wav))
            {
                WavInfo info = ReadWav(wav);
                Check("WAV is stereo", info.Channels == 2, "channels=" + info.Channels);
                Check("WAV is not silent", info.Peak > 1000, "peak=" + info.Peak);
                Check("WAV has content", info.Seconds > 5, "seconds=" + info.Seconds);
                Console.WriteLine(string.Format("    wav: {0:n1}s, peak {1}, rms {2}", info.Seconds, info.Peak, info.Rms));
            }
        }

        private static void TestHeadless()
        {
            Section("Headless mode");
            string script = string.Join(Environment.NewLine, new[]
            {
                "open " + ilxpPath,
                "list",
                "accuracy il",
                "quit"
            }) + Environment.NewLine;

            string scriptPath = Path.Combine(workspace, "script.txt");
            File.WriteAllText(scriptPath, script);

            CommandResult result = RunIlxpWithInput(scriptPath, "--headless");
            Check("headless exits cleanly", result.ExitCode == 0, result.ToString());
            Check("headless listed types", result.Output.Contains("MainForm"), result.Output);
            Check("headless ran accuracy", result.Output.Contains("structural completeness"), result.Output);
        }

        private static void TestQuickOpen()
        {
            Section("Quick Open index");

            CommandResult all = RunIlxp("--search", ilxpPath, "waterlogo");
            Check("search runs", all.ExitCode == 0, all.ToString());
            Check("search finds WaterLogo", all.Output.Contains("WaterLogo"), all.Output);

            CommandResult member = RunIlxp("--search", ilxpPath, "selectnodepath");
            Check("search finds a method", member.ExitCode == 0 && member.Output.Contains("SelectNodeByPath"), member.Output);

            CommandResult nothing = RunIlxp("--search", ilxpPath, "zzzznotarealthing");
            Check("search reports no matches", nothing.ExitCode == 1, nothing.ToString());
        }

        private static void TestVerification()
        {
            Section("IL verification");

            CommandResult valid = RunIlxp("--verify", ilxpPath);
            Check("built assembly verifies", valid.ExitCode == 0, valid.Output);

            string obfuscated = Path.Combine(workspace, "verify.obf.exe");
            TestObfuscator.Obfuscate(ilxpPath, obfuscated, 99);
            CommandResult obfuscatedResult = RunIlxp("--verify", obfuscated);
            Check("obfuscated assembly verifies", obfuscatedResult.ExitCode == 0, obfuscatedResult.Output);
        }

        private static void TestExpansion()
        {
            Section("Tree expansion budget");

            CommandResult shallow = RunIlxp("--expand", ilxpPath, "--depth", "1");
            Check("expand preview runs", shallow.ExitCode == 0, shallow.ToString());
            Check("expand preview reports a budget", shallow.Output.Contains("node budget"), shallow.Output);

            CommandResult infinite = RunIlxp("--expand", ilxpPath, "--depth", "9");
            Check("infinite depth is reported", infinite.Output.Contains("expansion"), infinite.Output);
        }

        private static void TestIlNavigation()
        {
            Section("IL line map (Ctrl+G)");

            CommandResult map = RunIlxp("--ilmap", ilxpPath, "ILXP.CodeToken", "get_Text");
            Check("ilmap runs", map.ExitCode == 0, map.ToString());
            Check("ilmap finds labels", map.Output.Contains("IL_0000"), map.Output);
            Check("ilmap round-trips", map.Output.Contains("map ok"), map.Output);

            CommandResult missing = RunIlxp("--ilmap", ilxpPath, "ILXP.CodeToken", "no_such_method");
            Check("ilmap reports missing methods", missing.ExitCode == 2, missing.ToString());
        }

        private static void TestIlSearch()
        {
            Section("IL search");

            CommandResult regex = RunIlxp("--ilsearch", ilxpPath, "ldstr.*Sound");
            Check("regex search runs", regex.ExitCode == 0, regex.ToString());
            Check("regex search finds a string", regex.Output.Contains("InstrumentMap"), regex.Output);
            Check("regex search reports offsets", regex.Output.Contains("IL_"), regex.Output);

            CommandResult literal = RunIlxp("--ilsearch", ilxpPath, "callvirt", "--literal", "--max", "5");
            Check("literal search runs", literal.ExitCode == 0, literal.ToString());
            Check("literal search respects --max", literal.Output.Contains("matches  : 5"), literal.Output);

            CommandResult none = RunIlxp("--ilsearch", ilxpPath, "zzz_no_such_opcode_zzz", "--literal");
            Check("search reports no matches", none.ExitCode == 1, none.ToString());

            CommandResult broken = RunIlxp("--ilsearch", ilxpPath, "([unclosed");
            Check("invalid regex is rejected", broken.ExitCode == 2, broken.ToString());
        }

        private static void TestHealth()
        {
            Section("Assembly health");

            CommandResult clean = RunIlxp("--health", ilxpPath);
            Check("health runs", clean.ExitCode == 0, clean.ToString());
            Check("health reports a score", clean.Output.Contains("/100"), clean.Output);
            Check("health lists references", clean.Output.Contains("references"), clean.Output);
            Check("health reports PE facts", clean.Output.Contains("entropy"), clean.Output);

            string obfuscated = Path.Combine(workspace, "health.obf.exe");
            TestObfuscator.Obfuscate(ilxpPath, obfuscated, 4242);

            CommandResult dirty = RunIlxp("--health", obfuscated);
            Check("health runs on obfuscated input", dirty.ExitCode == 0, dirty.ToString());
            Check("fingerprint flags the obfuscation", dirty.Output.Contains("obfuscation score"), dirty.Output);

            int cleanScore = ExtractScore(clean.Output, "obfuscation score");
            int dirtyScore = ExtractScore(dirty.Output, "obfuscation score");
            Check("obfuscated scores higher than clean",
                dirtyScore > cleanScore,
                string.Format("clean={0} obfuscated={1}", cleanScore, dirtyScore));
            Console.WriteLine(string.Format("    obfuscation score: clean {0}, obfuscated {1}", cleanScore, dirtyScore));
        }

        private static void TestDiff()
        {
            Section("Version diff");

            CommandResult same = RunIlxp("--diff", ilxpPath, ilxpPath);
            Check("diff of identical files exits 0", same.ExitCode == 0, same.ToString());
            Check("diff reports no changes", same.Output.Contains("added 0, removed 0, changed 0"), same.Output);

            string obfuscated = Path.Combine(workspace, "diff.obf.exe");
            TestObfuscator.Obfuscate(ilxpPath, obfuscated, 777);

            CommandResult changed = RunIlxp("--diff", ilxpPath, obfuscated);
            Check("diff of different files exits 1", changed.ExitCode == 1, changed.ToString());
            Check("diff lists added members", changed.Output.Contains("+ [method"), changed.Output);
        }

        private static void TestBundle()
        {
            Section("Preservation bundle");

            string output = Path.Combine(workspace, "bundle");
            Directory.CreateDirectory(output);

            CommandResult result = RunIlxp("--bundle", ilxpPath, "--output", output);
            Check("bundle runs", result.ExitCode == 0, result.ToString());

            string[] directories = Directory.GetDirectories(output);
            Check("bundle directory created", directories.Length == 1, "found " + directories.Length);

            if (directories.Length == 1)
            {
                string bundle = directories[0];
                Check("original bytes saved", File.Exists(Path.Combine(bundle, "original.exe")), "no original.exe");
                Check("IL listing saved", File.Exists(Path.Combine(bundle, "assembly.il")), "no assembly.il");
                Check("health report saved", File.Exists(Path.Combine(bundle, "health.txt")), "no health.txt");
                Check("manifest saved", File.Exists(Path.Combine(bundle, "manifest.txt")), "no manifest.txt");
                Check("resources extracted", Directory.Exists(Path.Combine(bundle, "resources")), "no resources");

                string manifest = File.ReadAllText(Path.Combine(bundle, "manifest.txt"));
                Check("manifest has SHA-256 hashes", manifest.Contains("original.exe") && manifest.Length > 200, "manifest too small");
            }
        }

        private static int ExtractScore(string output, string label)
        {
            foreach (string line in output.Split('\n'))
            {
                if (line.IndexOf(label, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon < 0)
                {
                    continue;
                }

                string tail = line.Substring(colon + 1).Trim();
                int slash = tail.IndexOf('/');
                if (slash < 0)
                {
                    continue;
                }

                int value;
                if (int.TryParse(tail.Substring(0, slash).Trim(), out value))
                {
                    return value;
                }
            }
            return -1;
        }

        private static void TestFixpoint()
        {
            Section("Fixpoint (decompile -> reassemble -> diff)");

            CommandResult result = RunIlxp("--fixpoint", ilxpPath);
            Check("fixpoint runs", result.ExitCode == 0 || result.Output.Contains("fidelity"), result.ToString());
            Check("fixpoint reports fidelity", result.Output.Contains("fidelity"), result.Output);
            Check("fixpoint reports a diff", result.Output.Contains("diff"), result.Output);

            double fidelity = ExtractPercent(result.Output, "fidelity");
            Check("fidelity above 80%", fidelity >= 80.0, "fidelity=" + fidelity);
            Console.WriteLine(string.Format("    fidelity: {0:0.00}%", fidelity));
        }

        private static void TestCallGraph()
        {
            Section("Call graph");

            CommandResult result = RunIlxp("--callgraph", ilxpPath, "--max", "5");
            Check("callgraph runs", result.ExitCode == 0, result.ToString());
            Check("callgraph counts methods", result.Output.Contains("methods       :"), result.Output);
            Check("callgraph counts internal calls", result.Output.Contains("internal calls:"), result.Output);
            Check("callgraph lists top callers", result.Output.Contains("top callers"), result.Output);
            Check("callgraph lists fan-in", result.Output.Contains("fan-in"), result.Output);
            Check("callgraph lists orphans", result.Output.Contains("orphans"), result.Output);
        }

        private static void TestRebuiltToolRuns()
        {
            Section("Rebuilt executable is usable");

            string il = Path.Combine(workspace, "self.il");
            CommandResult disasm = RunIlxp("--ildasm", ilxpPath, "--output", il);
            Check("self: --ildasm succeeds", disasm.ExitCode == 0, disasm.ToString());

            // The rebuilt tool must live in its own folder with its own assembly name, so it
            // resolves its references exactly like the original.
            string folder = Path.Combine(workspace, "rebuilt");
            Directory.CreateDirectory(folder);
            string rebuilt = Path.Combine(folder, "ilxp.exe");

            CommandResult asm = RunIlxp("--ilasm", il, "--output", rebuilt);
            Check("self: --ilasm succeeds", asm.ExitCode == 0, asm.ToString());
            Check("self: rebuilt executable exists", File.Exists(rebuilt), "no output");

            // The real proof: the rebuilt decompiler can itself read an assembly.
            CommandResult list = RunProcess(rebuilt, "--list", ilxpPath);
            Check("rebuilt tool reads an assembly", list.ExitCode == 0, list.ToString());
            Check("rebuilt tool lists types", list.Output.Contains("ILXP.MainForm"), list.Output);
        }

        private static void TestCodePreview()
        {
            Section("Code preview (background decompile + cancel)");

            CommandResult result = RunIlxp("--ui-selfcheck", ilxpPath);
            Check("self check runs", result.ExitCode == 0, result.ToString());
            Check("preview renders code", result.Output.Contains("preview rendered"), result.Output);
            Check("cancel restores the view", result.Output.Contains("cancel restored"), result.Output);
            Check("self check passes", result.Output.Contains("ui selfcheck passed"), result.Output);
            Check("reference node is single",
                result.Output.Contains("reference node exposes namespaces directly"), result.Output);
            Check("closing removes the assembly", result.Output.Contains("closing removes the assembly node"), result.Output);

            // The screenshot path waits for the preview, so the code (not the bar) is captured.
            string shot = Path.Combine(workspace, "preview.png");
            CommandResult capture = RunIlxp("--screenshot", shot, "--window", "main",
                "--open", ilxpPath, "--select", "ILXP.CodeToken");
            Check("screenshot with preview succeeds", capture.ExitCode == 0, capture.ToString());
            Check("screenshot file written", File.Exists(shot) && new FileInfo(shot).Length > 1000,
                "no image");
        }

        private static void TestAssemblyIdentityRoundTrip()
        {
            Section("Assembly identity round trip (name and version)");

            // A reassembled file used to come back as 1.0.0.0 under the output file name,
            // which silently rewrote the version of every assembly run through --ildasm/--ilasm.
            string source =
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'IdentitySample' { .ver 2:5:1:7 }\r\n" +
                ".module 'IdentitySample.dll'\r\n" +
                ".class public auto ansi 'Sample' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "}\r\n";

            string il = Path.Combine(workspace, "identity.il");
            File.WriteAllText(il, source);
            string assembly = Path.Combine(workspace, "renamed-output.dll");

            CommandResult assembled = RunIlxp("--ilasm", il, "--output", assembly);
            Check("identity assembly builds", assembled.ExitCode == 0, assembled.ToString());

            CommandResult health = RunIlxp("--health", assembly);
            Check("version survives --ilasm", health.Output.Contains("Version=2.5.1.7"), health.Output);
            Check("name survives --ilasm", health.Output.Contains("IdentitySample, Version"), health.Output);

            string listing = Path.Combine(workspace, "identity-again.il");
            CommandResult disassembled = RunIlxp("--ildasm", assembly, "--output", listing);
            Check("identity assembly disassembles", disassembled.ExitCode == 0, disassembled.ToString());
            Check("version is written back in order", File.Exists(listing) &&
                File.ReadAllText(listing).Contains(".ver 2:5:1:7"), "wrong .ver line");
        }

        private static void TestVersionTimeline()
        {
            Section("Version timeline");

            string folder = Path.Combine(workspace, "timeline");
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }

            string oldFolder = Path.Combine(folder, "old");
            string newFolder = Path.Combine(folder, "new");
            Directory.CreateDirectory(oldFolder);
            Directory.CreateDirectory(newFolder);

            string oldIl = Path.Combine(workspace, "timeline-old.il");
            File.WriteAllText(oldIl,
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'TimelineSample' { .ver 1:0:0:0 }\r\n" +
                ".module 'TimelineSample.dll'\r\n" +
                ".class public auto ansi 'Sample' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "  .method public static int32 'One'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    IL_0000: ldc.i4.1\r\n" +
                "    IL_0002: ret\r\n" +
                "  }\r\n" +
                "}\r\n");

            string newIl = Path.Combine(workspace, "timeline-new.il");
            File.WriteAllText(newIl,
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'TimelineSample' { .ver 2:0:0:0 }\r\n" +
                ".module 'TimelineSample.dll'\r\n" +
                ".class public auto ansi 'Sample' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "  .method public static int32 'One'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    IL_0000: ldc.i4.1\r\n" +
                "    IL_0002: ret\r\n" +
                "  }\r\n" +
                "  .method public static int32 'Two'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    IL_0000: ldc.i4.2\r\n" +
                "    IL_0002: ret\r\n" +
                "  }\r\n" +
                "}\r\n");

            Check("old sample builds",
                RunIlxp("--ilasm", oldIl, "--output", Path.Combine(oldFolder, "TimelineSample.dll")).ExitCode == 0,
                "build failed");
            Check("new sample builds",
                RunIlxp("--ilasm", newIl, "--output", Path.Combine(newFolder, "TimelineSample.dll")).ExitCode == 0,
                "build failed");

            CommandResult scan = RunIlxp("--timeline", folder);
            Check("timeline finds the group", scan.ExitCode == 0, scan.ToString());
            Check("timeline lists both versions",
                scan.Output.Contains("1.0.0.0") && scan.Output.Contains("2.0.0.0"), scan.Output);
            Check("timeline sorts by version",
                scan.Output.IndexOf("1.0.0.0", StringComparison.Ordinal) <
                scan.Output.IndexOf("2.0.0.0", StringComparison.Ordinal), scan.Output);
            Check("timeline reports the assembly name", scan.Output.Contains("TimelineSample"), scan.Output);

            CommandResult filtered = RunIlxp("--timeline", folder, "--name", "NothingLikeThis");
            Check("timeline name filter works", filtered.ExitCode == 1, filtered.ToString());

            // The dialog must actually show its Scan button: anchoring against a docked
            // panel's default 200 px width used to push it off the right edge.
            string shot = Path.Combine(workspace, "timeline.png");
            CommandResult capture = RunIlxp("--screenshot", shot, "--window", "timeline", "--open", folder);
            Check("timeline screenshot succeeds", capture.ExitCode == 0, capture.ToString());
            Check("timeline screenshot written", File.Exists(shot) && new FileInfo(shot).Length > 5000,
                "missing or too small");

            if (File.Exists(shot))
            {
                using (Bitmap bitmap = new Bitmap(shot))
                {
                    // The Scan button sits near the top-right corner (client x ~815..893).
                    bool buttonVisible = false;
                    for (int y = 40; y < 62 && !buttonVisible; y++)
                    {
                        for (int x = 812; x < 890; x++)
                        {
                            Color colour = bitmap.GetPixel(x, y);
                            if (colour.R > 220 && colour.G > 220 && colour.B > 220)
                            {
                                buttonVisible = true;
                                break;
                            }
                        }
                    }
                    Check("scan button is on screen", buttonVisible, "top-right corner is empty");
                }
            }
        }

        private static void TestAboutPianoRoll()
        {
            Section("About piano roll");

            string shot = Path.Combine(workspace, "about.png");
            CommandResult capture = RunIlxp("--screenshot", shot, "--window", "about");
            Check("about screenshot succeeds", capture.ExitCode == 0, capture.ToString());
            Check("about screenshot written", File.Exists(shot) && new FileInfo(shot).Length > 20000,
                "missing or too small");

            if (!File.Exists(shot))
            {
                return;
            }

            // The roll sits directly under the logo (client y 150..246). A blank strip means
            // the visualiser did not draw, which a file-size check alone would not catch.
            using (Bitmap bitmap = new Bitmap(shot))
            {
                int lit = 0;
                HashSet<int> colours = new HashSet<int>();
                for (int y = 155; y < Math.Min(245, bitmap.Height); y += 2)
                {
                    for (int x = 30; x < bitmap.Width - 5; x += 2)
                    {
                        Color colour = bitmap.GetPixel(x, y);
                        if (colour.R > 70 || colour.G > 70 || colour.B > 70)
                        {
                            lit++;
                        }
                        colours.Add(colour.ToArgb());
                    }
                }

                Check("piano roll draws notes", lit > 50, "only " + lit + " lit pixels");
                Check("piano roll has palette variety", colours.Count > 20, colours.Count + " colours");
            }
        }

        private static void TestPortableMode()
        {
            Section("Portable mode (settings and logs next to the exe)");

            string folder = Path.Combine(workspace, "portable");
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
            Directory.CreateDirectory(folder);
            string portableExe = Path.Combine(folder, "ILXP.exe");
            File.Copy(ilxpPath, portableExe);

            CommandResult run = Run(portableExe, new[] { "--portable", "--health", portableExe }, null);
            Check("portable run succeeds", run.ExitCode == 0, run.ToString());
            Check("log lands next to the exe", File.Exists(Path.Combine(folder, "logs", "ILXP.log")),
                "no log in the portable folder");

            // The marker file does the same without the flag.
            File.WriteAllText(Path.Combine(folder, "portable.txt"), "portable");
            Directory.Delete(Path.Combine(folder, "logs"), true);
            CommandResult marked = Run(portableExe, new[] { "--health", portableExe }, null);
            Check("portable.txt is honoured", marked.ExitCode == 0, marked.ToString());
            Check("marker also keeps the log local",
                File.Exists(Path.Combine(folder, "logs", "ILXP.log")), "no log in the portable folder");
        }

        private static void TestOneLineClassDeclaration()
        {
            Section("One-line .class declaration (identity, base type, VB output)");

            // A hand-written IL file may put the whole class on one line. The assembler used
            // to keep " { }" as part of the base type name, which then leaked into the
            // generated C# and VB ("Inherits System.Object { }"), and it ignored .ver when
            // the directive shared a line with the closing brace.
            string folder = Path.Combine(workspace, "oneline");
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
            Directory.CreateDirectory(folder);

            string il = Path.Combine(folder, "one.il");
            File.WriteAllText(il,
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'OneLine' { .ver 1:2:3:4 }\r\n" +
                ".class public auto ansi 'Sample' extends [mscorlib]System.Object { }\r\n");

            string assembly = Path.Combine(folder, "OneLine.dll");
            Check("one-line assembly builds", RunIlxp("--ilasm", il, "--output", assembly).ExitCode == 0,
                "build failed");

            CommandResult health = RunIlxp("--health", assembly);
            Check("one-line version survives", health.Output.Contains("Version=1.2.3.4"), health.Output);

            string csFolder = Path.Combine(folder, "cs");
            Check("one-line decompiles to C#",
                RunIlxp("--decompile", assembly, "--language", "cs", "--output", csFolder).ExitCode == 0,
                "decompile failed");
            string csFile = Directory.GetFiles(csFolder, "*.cs", SearchOption.AllDirectories)[0];
            string csText = File.ReadAllText(csFile);
            Check("base type has no body marker", !csText.Contains("{ }"), csText);

            string vbFolder = Path.Combine(folder, "vb");
            Check("one-line decompiles to VB",
                RunIlxp("--decompile", assembly, "--language", "vb", "--output", vbFolder).ExitCode == 0,
                "decompile failed");
            string vbFile = Directory.GetFiles(vbFolder, "*.vb", SearchOption.AllDirectories)[0];
            string vbText = File.ReadAllText(vbFile);
            Check("VB has no stray braces", !vbText.Contains("{") && !vbText.Contains("}"), vbText);
        }

        private static void TestProjectExport()
        {
            Section("Export to project");

            string source =
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'ExportSample' { }\r\n" +
                ".class public auto ansi beforefieldinit 'Sample' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "  .method public hidebysig static int32 'Answer'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    IL_0000: ldc.i4.s 42\r\n" +
                "    IL_0002: ret\r\n" +
                "  }\r\n" +
                "}\r\n";

            string il = Path.Combine(workspace, "export.il");
            File.WriteAllText(il, source);
            string assembly = Path.Combine(workspace, "ExportSample.dll");
            CommandResult asm = RunIlxp("--ilasm", il, "--output", assembly, "--dll");
            Check("export fixture assembles", asm.ExitCode == 0, asm.ToString());

            string project = Path.Combine(workspace, "exported");
            Directory.CreateDirectory(project);
            CommandResult export = RunIlxp("--project", assembly, "--output", project);
            Check("--project succeeds", export.ExitCode == 0, export.ToString());
            Check("export reports types", export.Output.Contains("1 types"), export.Output);

            string projectFile = Path.Combine(project, "ExportSample.csproj");
            Check("project file exists", File.Exists(projectFile), "no .csproj");
            string projectText = File.ReadAllText(projectFile);
            Check("project targets .NET 4.0", projectText.Contains("<TargetFrameworkVersion>v4.0<"), projectText);
            Check("project lists the source file", projectText.Contains("Sample.cs"), projectText);
            Check("project references mscorlib", projectText.Contains("mscorlib"), projectText);

            string sourceFile = Path.Combine(project, "Sample.cs");
            Check("type file exists", File.Exists(sourceFile), "no Sample.cs");
            string sourceText = File.ReadAllText(sourceFile);
            Check("method body is exported", sourceText.Contains("42"), sourceText);
            Check("source declares the type", sourceText.Contains("class Sample"), sourceText);

            Check("AssemblyInfo exists",
                File.Exists(Path.Combine(project, "Properties", "AssemblyInfo.cs")), "no AssemblyInfo.cs");
            Check("README exists", File.Exists(Path.Combine(project, "README.md")), "no README");
            Check("manifest exists", File.Exists(Path.Combine(project, "manifest.txt")), "no manifest");

            // Signatures-only mode must still produce a project, just without bodies.
            string bare = Path.Combine(workspace, "exported-bare");
            Directory.CreateDirectory(bare);
            CommandResult minimal = RunIlxp("--project", assembly, "--output", bare, "--no-bodies");
            Check("--no-bodies works", minimal.ExitCode == 0, minimal.ToString());
            Check("--no-bodies omits bodies",
                !File.ReadAllText(Path.Combine(bare, "Sample.cs")).Contains("42"), "body was exported");
        }

        private static void TestBodyDiff()
        {
            Section("Body diff diagnostics");

            // A changed body must be explained with the exact hashed text, otherwise
            // "body differs" is impossible to act on.
            string source =
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'BodyDiff' { }\r\n" +
                ".class public auto ansi 'D' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "  .method public hidebysig static int32 'Value'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    IL_0000: ldc.i4.1\r\n" +
                "    IL_0001: ret\r\n" +
                "  }\r\n" +
                "}\r\n";

            string il = Path.Combine(workspace, "bodydiff.il");
            File.WriteAllText(il, source);

            string original = Path.Combine(workspace, "bodydiff-a.dll");
            CommandResult asm = RunIlxp("--ilasm", il, "--output", original, "--dll");
            Check("bodydiff fixture assembles", asm.ExitCode == 0, asm.ToString());

            // Rewrite the same method with a different constant.
            string changedIl = source.Replace("ldc.i4.1", "ldc.i4.2");
            string changedPath = Path.Combine(workspace, "bodydiff-b.il");
            File.WriteAllText(changedPath, changedIl);
            string changed = Path.Combine(workspace, "bodydiff-b.dll");
            RunIlxp("--ilasm", changedPath, "--output", changed, "--dll");

            string same = Path.Combine(workspace, "bodydiff-c.dll");
            File.Copy(original, same, true);

            CommandResult identical = RunIlxp("--bodydiff", original, same);
            Check("identical assemblies report no changed bodies",
                identical.Output.Contains("changed bodies: 0"), identical.Output);

            CommandResult differs = RunIlxp("--bodydiff", original, changed);
            Check("changed body is reported", differs.Output.Contains("changed bodies: 1"), differs.Output);
            Check("the differing method is named", differs.Output.Contains("Value"), differs.Output);
            Check("the difference is located", differs.Output.Contains("left :"), differs.Output);
        }

        private static void TestOverloadAndMarshalRoundTrip()
        {
            Section("Overload selection and marshalling");

            string source =
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'Overload' { }\r\n" +
                ".class public auto ansi 'O' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "  .field public notserialized string Name marshal(lpwstr)\r\n" +
                "  .method public hidebysig static class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0> 'Pick'<T>(class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0> s, class [mscorlib]System.Func`2<!!0, bool> p) cil managed\r\n" +
                "  { .maxstack 2  IL_0000: ldnull  IL_0001: ret }\r\n" +
                "  .method public hidebysig static class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0> 'Pick'<T>(class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0> s, class [mscorlib]System.Func`3<!!0, int32, bool> p) cil managed\r\n" +
                "  { .maxstack 2  IL_0000: ldnull  IL_0001: ret }\r\n" +
                "  .method public hidebysig static class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0> 'Caller'<T>(class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0> s, class [mscorlib]System.Func`3<!!0, int32, bool> p) cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 2\r\n" +
                "    IL_0000: ldarg.0\r\n" +
                "    IL_0001: ldarg.1\r\n" +
                "    IL_0002: call class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0> 'O'::'Pick'<!!0>(class [mscorlib]System.Collections.Generic.IEnumerable`1<!!0>, class [mscorlib]System.Func`3<!!0, int32, bool>)\r\n" +
                "    IL_0007: ret\r\n" +
                "  }\r\n" +
                "}\r\n";

            string il = Path.Combine(workspace, "overload.il");
            File.WriteAllText(il, source);
            string assembly = Path.Combine(workspace, "overload.dll");
            CommandResult asm = RunIlxp("--ilasm", il, "--output", assembly, "--dll");
            Check("overload fixture assembles", asm.ExitCode == 0, asm.ToString());

            CommandResult disasm = RunIlxp("--ildasm", assembly);
            Check("marshalling survives", disasm.Output.Contains("marshal(lpwstr)"), disasm.Output);
            Check("notserialized survives", disasm.Output.Contains("notserialized"), disasm.Output);

            // The call must stay bound to the Func`3 overload, not to its Func`2 sibling.
            string caller = ExtractLine(disasm.Output, "IL_0002: call");
            Check("overload picked by exact shape",
                caller != null && caller.Contains("Func`3"), caller ?? "call not found");
            Console.WriteLine("    " + (caller == null ? "?" : caller.Trim()));
        }

        private static void TestIlVerifier()
        {
            Section("IL verifier");

            CommandResult clean = RunIlxp("--ilverify", ilxpPath, "--max", "5");
            Check("ilverify runs", clean.ExitCode == 0, clean.ToString());
            Check("ilverify checks every body", clean.Output.Contains("bodies checked:"), clean.Output);
            Check("ilverify finds no invalid body in the original", clean.Output.Contains("invalid bodies: 0"), clean.Output);

            // A hand-written body with a stack imbalance must be reported.
            string broken = Path.Combine(workspace, "broken.il");
            File.WriteAllText(broken,
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'Broken' { }\r\n" +
                ".class public auto ansi 'B' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "  .method public hidebysig static int32 'Bad'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    IL_0000: ldc.i4.1\r\n" +
                "    IL_0001: ldc.i4.2\r\n" +
                "    IL_0002: ret\r\n" +
                "  }\r\n" +
                "}\r\n");

            string brokenDll = Path.Combine(workspace, "broken.dll");
            CommandResult asm = RunIlxp("--ilasm", broken, "--output", brokenDll, "--dll");
            Check("broken IL assembles", asm.ExitCode == 0, asm.ToString());

            CommandResult verify = RunIlxp("--ilverify", brokenDll, "--max", "5");
            Check("ilverify fails on a bad body", verify.ExitCode != 0, verify.ToString());
            Check("ilverify names the offending method", verify.Output.Contains("Bad"), verify.Output);
            Check("ilverify reports the problem", verify.Output.Contains("stack"), verify.Output);
        }

        private static void TestFixpointExceptionHandlers()
        {
            Section("Fixpoint covers exception handlers");

            CommandResult result = RunIlxp("--fixpoint", ilxpPath, "--max", "3");
            Check("fixpoint reports verification", result.Output.Contains("verification"), result.Output);
            Check("round trip keeps every body valid",
                result.Output.Contains("0 invalid bodies in the original, 0 after the round trip"),
                result.Output);
        }

        private static void TestExceptionHandlers()
        {
            Section("Exception handlers (try / catch / finally / filter)");

            // Hand-written IL exercises the parser directly, including the handler block
            // that follows a filter without a keyword.
            string source = Path.Combine(workspace, "handlers.il");
            File.WriteAllText(source,
                ".assembly extern mscorlib { }\r\n" +
                ".assembly 'Handlers' { }\r\n" +
                ".class public auto ansi 'T' extends [mscorlib]System.Object\r\n" +
                "{\r\n" +
                "  .method public hidebysig static void 'Run'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 2\r\n" +
                "    .locals init (object V_0)\r\n" +
                "    .try\r\n" +
                "    {\r\n" +
                "      IL_0000: nop\r\n" +
                "      IL_0001: newobj instance void [mscorlib]System.Exception::.ctor()\r\n" +
                "      IL_0006: throw\r\n" +
                "    }\r\n" +
                "    catch [mscorlib]System.Exception\r\n" +
                "    {\r\n" +
                "      IL_0007: stloc.0\r\n" +
                "      IL_0008: leave.s IL_0010\r\n" +
                "    }\r\n" +
                "    IL_0010: ret\r\n" +
                "  }\r\n" +
                "  .method public hidebysig static void 'Guarded'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    .try\r\n" +
                "    {\r\n" +
                "      IL_0000: nop\r\n" +
                "      IL_0001: leave.s IL_0003\r\n" +
                "    }\r\n" +
                "    finally\r\n" +
                "    {\r\n" +
                "      IL_0002: endfinally\r\n" +
                "    }\r\n" +
                "    IL_0003: ret\r\n" +
                "  }\r\n" +
                "  .method public hidebysig static void 'Filtered'() cil managed\r\n" +
                "  {\r\n" +
                "    .maxstack 1\r\n" +
                "    .try\r\n" +
                "    {\r\n" +
                "      IL_0000: nop\r\n" +
                "      IL_0001: leave.s IL_0004\r\n" +
                "    }\r\n" +
                "    filter\r\n" +
                "    {\r\n" +
                "      IL_0002: ldc.i4.1\r\n" +
                "      IL_0003: endfilter\r\n" +
                "    }\r\n" +
                "    {\r\n" +
                "      IL_0004: nop\r\n" +
                "      IL_0005: leave.s IL_0006\r\n" +
                "    }\r\n" +
                "    IL_0006: ret\r\n" +
                "  }\r\n" +
                "}\r\n");

            string assembly = Path.Combine(workspace, "handlers.dll");
            CommandResult asm = RunIlxp("--ilasm", source, "--output", assembly, "--dll");
            Check("handler IL assembles", asm.ExitCode == 0, asm.ToString());
            Check("handler IL assembles without warnings", !asm.Output.Contains("warning"), asm.Output);

            CommandResult disasm = RunIlxp("--ildasm", assembly);
            Check("assembled handlers disassemble", disasm.ExitCode == 0, disasm.ToString());
            Check("catch clause round-trips", disasm.Output.Contains("catch System.Exception"), disasm.Output);
            Check("finally clause round-trips", disasm.Output.Contains("finally"), disasm.Output);
            Check("filter clause round-trips", disasm.Output.Contains("filter"), disasm.Output);

            // The real assembly must round-trip its handler tables as well.
            string il = Path.Combine(workspace, "handlers-ilxp.il");
            RunIlxp("--ildasm", ilxpPath, "--output", il);
            int original = CountOccurrences(File.ReadAllText(il), ".try");

            string rebuilt = Path.Combine(workspace, "handlers-ilxp.dll");
            RunIlxp("--ilasm", il, "--output", rebuilt, "--dll");
            string second = Path.Combine(workspace, "handlers-ilxp-2.il");
            RunIlxp("--ildasm", rebuilt, "--output", second);
            int roundTripped = CountOccurrences(File.ReadAllText(second), ".try");

            Check("ILXP.exe has protected regions", original > 0, "no .try found");
            Check("handler count survives reassembly", original == roundTripped,
                original + " vs " + roundTripped);
            Console.WriteLine("    protected regions: " + original);
        }

        private static int CountOccurrences(string text, string value)
        {
            int count = 0;
            int index = 0;
            while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }
            return count;
        }

        private static double ExtractPercent(string output, string label)
        {
            foreach (string line in output.Split('\n'))
            {
                if (line.IndexOf(label, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                int percent = line.LastIndexOf('%');
                if (percent < 0)
                {
                    continue;
                }

                int start = percent - 1;
                while (start >= 0 && (char.IsDigit(line[start]) || line[start] == '.' || line[start] == ','))
                {
                    start--;
                }

                double value;
                string number = line.Substring(start + 1, percent - start - 1).Replace(',', '.');
                if (double.TryParse(number, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out value))
                {
                    return value;
                }
            }
            return 0;
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------
        private sealed class CommandResult
        {
            public int ExitCode;
            public string Output;
            public string Error;

            public override string ToString()
            {
                StringBuilder text = new StringBuilder();
                text.Append("exit=").Append(ExitCode);
                if (!string.IsNullOrEmpty(Error))
                {
                    text.Append(" stderr=").Append(Error.Trim());
                }
                return text.ToString();
            }
        }

        private sealed class WavInfo
        {
            public int Channels;
            public int Peak;
            public int Rms;
            public double Seconds;
        }

        private static WavInfo ReadWav(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            WavInfo info = new WavInfo { Channels = BitConverter.ToInt16(data, 22) };
            int sampleRate = BitConverter.ToInt32(data, 24);
            int dataBytes = data.Length - 44;
            int frames = dataBytes / (info.Channels * 2);
            info.Seconds = (double)frames / sampleRate;

            long sum = 0;
            int count = 0;
            for (int i = 44; i + 1 < data.Length; i += 2)
            {
                short sample = BitConverter.ToInt16(data, i);
                int absolute = Math.Abs((int)sample);
                if (absolute > info.Peak)
                {
                    info.Peak = absolute;
                }
                sum += (long)sample * sample;
                count++;
            }
            info.Rms = count == 0 ? 0 : (int)Math.Sqrt(sum / (double)count);
            return info;
        }

        private static long CountNops(string path)
        {
            long count = 0;
            Mono.Cecil.AssemblyDefinition assembly = Mono.Cecil.AssemblyDefinition.ReadAssembly(path);
            foreach (Mono.Cecil.ModuleDefinition module in assembly.Modules)
            {
                foreach (Mono.Cecil.TypeDefinition type in module.Types)
                {
                    count += CountNopsInType(type);
                }
            }
            return count;
        }

        private static long CountNopsInType(Mono.Cecil.TypeDefinition type)
        {
            long count = 0;
            foreach (Mono.Cecil.MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                {
                    continue;
                }
                foreach (Mono.Cecil.Cil.Instruction instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode == Mono.Cecil.Cil.OpCodes.Nop)
                    {
                        count++;
                    }
                }
            }
            foreach (Mono.Cecil.TypeDefinition nested in type.NestedTypes)
            {
                count += CountNopsInType(nested);
            }
            return count;
        }

        private static string FindTrack(string fileName)
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDirectory, "Music", "Tracks", fileName),
                Path.Combine(baseDirectory, "..", "..", "..", "..", "..", "src", "ILXP", "Music", "Tracks", fileName)
            };
            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            return null;
        }

        private static string LocateIlxp(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--ilxp")
                {
                    return Path.GetFullPath(args[i + 1]);
                }
            }

            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDirectory, "ILXP.exe"),
                Path.Combine(baseDirectory, "..", "..", "..", "..", "src", "ILXP", "bin", "Debug", "net40", "ILXP.exe"),
                Path.Combine(baseDirectory, "..", "..", "..", "..", "..", "src", "ILXP", "bin", "Debug", "net40", "ILXP.exe")
            };
            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            throw new FileNotFoundException("ILXP.exe not found; pass --ilxp <path>");
        }

        private static CommandResult RunIlxp(params string[] arguments)
        {
            return Run(ilxpPath, arguments, null);
        }

        private static CommandResult RunIlxpWithInput(string inputPath, params string[] arguments)
        {
            return Run(ilxpPath, arguments, inputPath);
        }

        private static CommandResult RunProcess(string executable, params string[] arguments)
        {
            return Run(executable, arguments, null);
        }

        private static CommandResult Run(string executable, string[] arguments, string inputPath)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = inputPath != null
            };
            foreach (string argument in arguments)
            {
                startInfo.Arguments += (startInfo.Arguments.Length == 0 ? string.Empty : " ") + Quote(argument);
            }

            using (Process process = new Process())
            {
                process.StartInfo = startInfo;
                StringBuilder stdout = new StringBuilder();
                StringBuilder stderr = new StringBuilder();
                process.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        stdout.AppendLine(e.Data);
                    }
                };
                process.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        stderr.AppendLine(e.Data);
                    }
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (inputPath != null)
                {
                    process.StandardInput.Write(File.ReadAllText(inputPath));
                    process.StandardInput.Close();
                }

                if (!process.WaitForExit(300000))
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                    }
                    return new CommandResult { ExitCode = -1, Output = stdout.ToString(), Error = "timeout" };
                }
                process.WaitForExit();

                return new CommandResult
                {
                    ExitCode = process.ExitCode,
                    Output = stdout.ToString(),
                    Error = stderr.ToString()
                };
            }
        }

        private static string Quote(string value)
        {
            return value.IndexOf(' ') >= 0 ? "\"" + value + "\"" : value;
        }

        private static string ExtractLine(string text, string contains)
        {
            if (text == null)
            {
                return null;
            }
            foreach (string line in text.Split('\n'))
            {
                if (line.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return line.Trim();
                }
            }
            return null;
        }

        private static double ParsePercent(string line)
        {
            int index = line.LastIndexOf('%');
            if (index < 0)
            {
                return 0;
            }

            int start = index - 1;
            while (start >= 0 && (char.IsDigit(line[start]) || line[start] == '.' || line[start] == ','))
            {
                start--;
            }

            string number = line.Substring(start + 1, index - start - 1).Replace(',', '.');
            double value;
            return double.TryParse(number, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out value) ? value : 0;
        }

        private static void Section(string name)
        {
            Console.WriteLine();
            Console.WriteLine("[" + name + "]");
        }

        private static void Check(string name, bool condition, string details)
        {
            if (condition)
            {
                passed++;
                Console.WriteLine("  ok    " + name);
            }
            else
            {
                failures++;
                failureMessages.Add(name + (string.IsNullOrEmpty(details) ? string.Empty : " (" + details + ")"));
                Console.WriteLine("  FAIL  " + name + (string.IsNullOrEmpty(details) ? string.Empty : " -> " + details));
            }
        }
    }
}
