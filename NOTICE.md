# NOTICE — provenance and third-party code

ILXP is licensed under the **GNU General Public License, version 3 or later**
(see [LICENSE](LICENSE)).

This file records where the code came from. It exists because ILXP is a restoration and
merger project: the engine is a decompiled copy of an old commercial tool, and the analysis
features are informed by several open-source projects of different licenses.

## Origin of the engine

The decompiler core (`AssemblyItem`, `ModuleItem`, `LanguageWriter`, `IlWriter`, `VbWriter`,
`CSharpWriter`, `StatementDecompiler`, the tree model and the original UI) comes from
**CodeReflect**, a commercial .NET decompiler by **DevExtras**. That code was recovered by
decompiling the shipped binary, then deobfuscated (string table decryption, type and member
renaming), rewritten and extended here.

Decompiling a binary you do not own is not the same thing as being given its source. Whoever
distributes ILXP further should be aware that the legal status of the original CodeReflect
engine has not been cleared by this project; the GPLv3 license above covers the work done in
this repository, not the provenance of that original engine.

## Embedded source, by license

Everything below is present as **source in this repository** and is compiled into the single
`ILXP.exe`. Line counts are approximate and were measured over `refs/`.

### GPLv3 — compatible with this project's license

| Component | Location | Size | What ILXP uses |
| --- | --- | --- | --- |
| **de4dot** (`de4dot.blocks`, `de4dot.code`, `de4dot.cui`, `de4dot.mdecrypt`) | `refs/de4dot*` | ~88 000 lines | Deobfuscation plug-ins, block/CFG helpers, renamer heuristics, string decrypter service, native method decryption. Currently ported: the Unscrambler-style passes and the `calli` / proxy / interface-loop rewrites. |
| **dnSpy** (which itself embeds the ILSpy decompiler) | `refs/dnSpy` | ~189 000 lines | Hex editor and metadata-table views, assembly-explorer behaviour, BAML/resource viewers, the `ILSpy` decompiler pipeline. |
| **AssemblyData** | `refs/AssemblyData` | ~2 600 lines | String decrypter and method-rewriter service shape (de4dot family). |

### MIT — one-way compatible: MIT code may be merged into a GPLv3 work

| Component | Location | Size | What ILXP uses |
| --- | --- | --- | --- |
| **AsmResolver** (`AsmResolver`, `.DotNet`, `.PE`, `.PE.File`) | `refs/AsmResolver*` | ~32 000 lines | PE/metadata reading and writing; planned as the second backend next to Cecil, and used as reference for the `HexViewer` region model. |
| **Mono.Cecil** (`Mono.Cecil`, `Mono.Cecil.Pdb`) | `src/Cecil`, `src/Cecil.Pdb` | ~28 500 lines | **The metadata engine ILXP is built on.** Compiled into `ILXP.exe` as source. MIT. |
| **ILSpy** (decompiler parts, as embedded in dnSpy) | `refs/dnSpy` | — | C# decompiler pipeline ideas; ILSpy's own tree is MIT. |
| **dnlib** | not vendored | — | Planned replacement for some Cecil paths; MIT. |
| **Colorful.Console** | `refs/Colorful.Console` | ~2 700 lines | Reference only (console styling); not shipped. |
| **LinqBridge** | `refs/LinqBridge` | ~1 900 lines | Reference only (LINQ on .NET 2.0); not shipped. |

### No license file found — ideas only, no code copied

| Component | Location | Size | Status |
| --- | --- | --- | --- |
| **Unscrambler** (dr4k0nia) | `refs/Unscrambler` | ~780 lines | The repository carries no `LICENSE` file. The six passes ILXP implements (`SizeOfReplace`, `EmptyTypeReplace`, `MathReplace`, `NopRemover`, `ConvertToIntReplace`, `DoubleParseReplace`, `CalliReplace`, `HideCallsRemover`, `LocalsToFieldRemover`, `InterfaceLoopRemover`) were **re-implemented from the described behaviour**, not copied. If the author publishes a license, the attribution should be added here. |
| **AtomicDeobfuscator** | `refs/AtomicDeobfuscator` | ~100 lines | Same situation: no license file, used as a behavioural reference only. |
| **MusicTemplate**, **Test.Rename** | `refs/MusicTemplate`, `refs/Test.Rename*` | ~3 200 lines | Sample data used while developing the MIDI text format and the renamer; not shipped. |

### Native binaries

`native/` still contains the original shipped binaries (`ildasm.exe`, `ilasm.exe`,
`BeaEngine.dll`, `fusion.dll`) for reference. They are **not** copied into the build output and
are only used when `--native` is passed explicitly. Their own licenses are not ours to grant;
see [REVERSE_ENGINEERING.md](REVERSE_ENGINEERING.md) for what each one does and how the managed
replacement works.

## What this means in practice

* ILXP as a whole is distributed under **GPLv3-or-later**. If you modify it and distribute the
  result, you must publish your changes under the same license and provide the source.
* MIT-licensed components (Mono.Cecil, AsmResolver, ILSpy) can be merged into the GPLv3 work;
  their copyright notices stay in the files that came from them.
* The Unscrambler passes are clean-room re-implementations. Do not copy that project's code
  into this repository until it has a license.
* The original CodeReflect engine is a separate, unresolved provenance question. This project
  does not claim to have cleared it.

## Attribution

* CodeReflect engine — DevExtras (original author, not affiliated with this project).
* Mono.Cecil — Jb Evain and contributors (MIT).
* de4dot, dnSpy, dnlib — 0xd4d and contributors (GPLv3 / MIT).
* ILSpy — AlphaSierraPapa and the ILSpy team (MIT).
* AsmResolver — Washi and contributors (MIT).
* Unscrambler — drakonia (no license published at the time of writing).
