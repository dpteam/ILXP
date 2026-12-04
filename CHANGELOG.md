# Changelog

All notable changes to ILXP. The format is loosely [Keep a Changelog](https://keepachangelog.com/);
versions follow the GitHub releases.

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
