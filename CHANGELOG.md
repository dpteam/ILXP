# Changelog

All notable changes to ILXP. The format is loosely [Keep a Changelog](https://keepachangelog.com/);
versions follow the GitHub releases.

## Unreleased — analysis workbench

### Added
- **Collection catalog** (`File → Collection catalog…`, `--catalog`): indexes every .NET assembly
  under a folder into a TSV catalog, merges instead of overwriting, searches by name, path or
  target framework, and computes obfuscation scores and SHA-256 on demand.
- **Dependency map** (`Edit → Dependency map…`, `--deps`): reference graph with `[missing]`,
  `[v mismatch]`, `[unreadable]` and `[cycle]` markers, a shortest-path query and a Graphviz DOT
  export. Exit code 1 means a reference is missing.
- **Hex viewer** (`View → Hex viewer…`, `--hex`, `--pe-structure`): paged hex dump with every PE
  and metadata structure highlighted, offset/RVA navigation and byte-pattern search. Truncated
  and non-PE files degrade to whatever is readable.
- **Explain this method** (`Edit → Explain this method…`, `--explain`): per-instruction meaning,
  nested pseudocode and a summary with observations.
- **Batch decompile** (`File → Batch decompile folder…`, `--batch`): a whole folder tree to IL, C#
  or VB with an `index.md` manifest; native, corrupt and locked files are skipped, not fatal.
- **Test assembly generator** (`--gen-fixture`): deterministic fixtures covering generics,
  interfaces, properties, events, lambdas, iterators, async state machines, exception handling,
  P/Invoke, switch tables, arrays, boxing and recursion.
- **Settings migration** (`Settings → Import`, `--import-settings`): imports ILSpy/dnSpy settings
  with a dry-run preview, and exports/imports portable `.ilxp-settings` files.
- **Clean assembly dialog** (`Edit → Clean assembly…`): pass selection with descriptions, a dry
  run that writes nothing, and an apply step to a chosen output file.
- **Six more deobfuscation passes**, completing the Unscrambler set: `calli`, `Convert.ToInt32`,
  `Double.Parse`, hide-calls proxies, interface indirection loops and locals-to-fields.

## Unreleased

### Added
- **Version timeline** (`Edit → Version timeline…`, `--timeline <folder> [--name <asm>] [--all]`):
  finds same-named assemblies of different versions in a folder and lists them side by side with
  target framework, date, size and an on-demand obfuscation score.
- **Portable mode** (`--portable`, or a `portable.txt` next to the exe): `settings.ini` and
  `logs\` stay in the program folder and nothing is written to the profile.
  `Settings → General → Storage` shows the paths actually in use and can open the folder.
- **About box piano roll**: the current tune is drawn as a live scrolling piano roll under the
  water logo, with a playhead, a warm trail and a pitch range that follows the track.
- **`--ui-selfcheck <assembly>`**: drives the real main window without a user session and checks
  the background preview, the Cancel path, the single-node reference tree and assembly closing.
- **Tag-driven release workflow** (`.github/workflows/release.yml`): builds AnyCPU/x86/x64, runs
  the test suite and the smoke test, packages portable zips and publishes a GitHub release.

### Fixed
- **Assembly identity survives a round trip.** `.ver`, the name and the culture of the main
  `.assembly` block were never read, so every reassembled file silently became `1.0.0.0` under
  the output file name. `IlWriter` also emitted the version as `Major:Revision:Minor:Revision`.
  Both are fixed; `mscorlib` now reassembles as `mscorlib, Version=4.0.0.0`.
- **`Close` removed the selected child node instead of the assembly.** `Del` and the context
  menu now close the whole assembly.
- **The code pane had a yellow (`Info`) background** and showed only signatures; it now renders
  full bodies.
- **The version timeline dialog's Scan button was pushed off screen** (anchoring resolved against
  a docked panel's default width).

### Changed
- **`IDEAS.md` was merged into `ROADMAP.md`.** One backlog, ordered from easy to hard.
- The window opens empty: no file dialog at startup, the first assembly is opened on request.
- `References` is a single node per reference (`Name (Version)`) that expands straight into
  namespaces and shows both code and metadata.

## Earlier work

Before the changelog existed, the project went through the full restoration of the original
CodeReflect application: string decryption, type renaming, a rewritten UI, an embedded
Mono.Cecil, managed replacements for the native tools (ILDasm, ILAsm, x86 disassembler, GAC
resolver), the music engine, the water logo, the analysis tools (health report, obfuscator
fingerprint, version diff, preservation bundle, call graph, IL verifier) and the exact IL round
trip. See `git log` and [PROJECT_STATE.md](PROJECT_STATE.md).
