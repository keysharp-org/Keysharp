# Keysharp — Claude Code Guide

## Project overview

Keysharp is a cross-platform C# implementation of AutoHotkey v2. AHK scripts (`.ahk`/`.ks`) are parsed by a hand-written lexer + recursive-descent parser into an AST, lowered to C# (Roslyn `SyntaxNode`s), compiled in-memory with Roslyn, and executed as a .NET assembly. The parser and compiler are optional first-party deployment units, so compiled scripts can run with the runtime alone. The goal is full AHK v2 compatibility on Windows, with partial Linux and eventual macOS support.

## Solution structure

```
Keysharp.sln
├── Keysharp/               # Entry-point executable (thin launcher)
├── Keysharp.Core/          # Runtime and built-in logic; no parser or Roslyn dependency
│   ├── Builtins/           # AHK built-in functions (Keyboard, GUI, Files, COM, …)
│   ├── Internals/          # Platform services: hooks, threading, window, input
│   │   ├── Input/Hooks/    # HookThread (4 k lines) — OS keyboard/mouse callbacks
│   │   ├── Input/Keyboard/ # HotkeyDefinition, KeyboardMouseSender
│   │   └── Threading/      # Threads, ScriptTimerManager, SlimStack, ThreadVariables
│   └── Runtime/Script/     # Script singleton, Call helpers, event scheduler
├── Keysharp.Components/    # Independently deployable first-party components
│   ├── Scripting/
│   │   ├── Parser/         # Lexer/parser and syntax validation; no Roslyn
│   │   └── Compiler/       # Lowerer and Roslyn compiler
│   └── Packages/
│       ├── Contracts/      # Keysharp.Components.Packages provider contract
│       └── NuGet/          # In-process NuGet package-provider implementation
├── Keysharp.Tests/         # NUnit test suite; test scripts in Code/
├── Keysharp.Benchmark/     # BenchmarkDotNet perf suite
├── Keysharp.OutputTest/    # Compiled-exe smoke tests (Program.cs is generated output)
└── Keyview/                # Script viewer tool (Scintilla-based in Windows, Eto.Forms-based in other platforms)
```

## Build

Target framework is **net10.0** (net10.0-windows on Windows). Platform is **AnyCPU** everywhere, on every OS.

Nothing needs a machine type in the managed assemblies: native dependencies are resolved at runtime through
the RID graph in `deps.json`, the x64-only DllCall register shim is guarded by a `ProcessArchitecture` check,
and scripts are Roslyn-compiled as AnyCpu. So architecture is chosen with **`-r <rid>`**, never `-p:Platform`
— a RID-less `dotnet build` simply takes the apphost matching the SDK doing the building, which is what makes
the same checkout work on x64 and on Windows on ARM.

```bash
dotnet build Keysharp.sln -c Debug                       # runnable on this machine, whatever its arch
dotnet publish Keysharp/Keysharp.csproj -c Release -r win-x64
dotnet publish Keysharp/Keysharp.csproj -c Release -r win-arm64
```

Scripts can branch on architecture with the predefined `X64` / `ARM64` / `X86` / `ARM` preprocessor symbols,
or at runtime via `#Import Ks { A_ProcessArch, A_OSArch }`. Use those rather than `A_PtrSize`, which is 8 for
both x64 and ARM64.

```bash
# Windows — from repo root
dotnet build Keysharp.sln -c Debug

# Linux — requires sibling Eto fork cloned at ../Eto
# git clone -b Keysharp https://github.com/keysharp-org/Eto.git ../Eto
dotnet build Keysharp.sln -c Debug
```

Build output lands in `bin/Debug/net10.0-windows/` (or the appropriate TFM subfolder) due to `Directory.Build.props`.

## Run a script

```bash
# Windows
./bin/Debug/net10.0-windows/Keysharp.exe myscript.ahk

# Useful flags
--transpile          # transpile the script to a buildable C# project (<name>-csharp) and exit
--validate           # compile-check only, do not run
--compile            # emit a .cks assembly beside the script and exit; several scripts may follow,
                     #   each compiled beside its own source, sharing one warm compiler
--compile:exe        # emit one executable file (a .app for a GUI script on macOS) and exit
--dest <path>        # send the output of --compile (a file, folder or * for stdout), --compile:exe (a file
                     #   or folder) or --transpile (the project folder) to <path>; one output, so one script
```

> **Important**: a script an agent runs must never be able to block on a dialog unless the user has explicitly opted in. A load-time warning or an uncaught runtime error opens a modal window on the user's desktop that nothing in this environment can dismiss, and it leaves an orphaned `Keysharp.exe` behind. Before running a script:
>
> - Put `#ErrorStdOut` at the top of it. The directive sends any syntax error that prevents the script from launching — and any uncaught runtime error — to the standard error stream (stderr) rather than displaying a dialog.
> - The `--errorstdout` / `/ErrorStdOut` command-line switch does the same for load-time errors only; it does **not** suppress runtime error dialogs, so it is not a substitute for the directive.
> - `#Warn` warnings show their own dialog, which `#ErrorStdOut` does not suppress, and `VarUnset`/`Unreachable` are on by default. Add both `#Warn StdOut` and `#Warn All, StdOut` to keep them visible without a dialog: the first sets the mode for the whole program, imported files included, while the second covers only its own module.
> - A second copy of a running script asks whether to replace the first, as AutoHotkey does by default. Add `#SingleInstance Off` to a script that is started more than once at a time.
> - The same applies to whatever the script itself blocks on: `MsgBox`, `InputBox`, `FileSelect`, a modal `Gui`. Use `--validate` when a compile check is all that is needed.

## Tests

The test suite uses **NUnit 5** and is serialized (`LevelOfParallelism(1)`) because tests share `Script.TheScript` global state. Do not add `[Parallelizable]` attributes.

In the restricted Windows sandbox, use `scripts/test-sandbox.ps1` below; direct `dotnet test` fails while NUnit searches above the checkout.

```bash
# Run the curated subset (safe, no user-input required — matches CI)
dotnet test Keysharp.Tests/Keysharp.Tests.csproj -c Debug --nologo \
  --filter "(Category=Assign|Category=BuiltInVars|Category=Class|Category=Collections|Category=Curated|Category=Directives|Category=Flow|Category=Function|Category=Hotstring|Category=Json|Category=Math|Category=Misc|Category=Module|Category=Operator|Category=Parser|Category=String|Category=Types|Category=FileAndDir|Category=Network|FullyQualifiedName~ClipboardTests.CfHtml|FullyQualifiedName~ClipboardTests.UriListParsing|FullyQualifiedName~ClipboardTests.OnChange|FullyQualifiedName~ExternalTests.DllCall_|FullyQualifiedName~ExternalTests.NumPutNumGet|FullyQualifiedName~ExternalTests.CallbackCreate) & Category!=RequiresHook & FullyQualifiedName!~FileAndDirTests.FileRecycle"

# Run a specific category
dotnet test Keysharp.Tests/Keysharp.Tests.csproj --filter "Category=Math"

# Run a single test
dotnet test Keysharp.Tests/Keysharp.Tests.csproj --filter "FullyQualifiedName~MathTests.Abs"
```

In the restricted Windows sandbox, run a filtered test through the project-rooted drive wrapper instead:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/test-sandbox.ps1 -Filter "FullyQualifiedName~MathTests.Abs"
```

NUnit searches parent directories of its test engine for extensions. The wrapper keeps that search inside this checkout, disables the shared compiler for the mapped drive, and removes the drive mapping after the run. Test results are written to `Keysharp.Tests/TestResults/`.

> **Important**: The full `dotnet test` run (without `--filter`) includes tests that require interactive GUI or elevated permissions and will block waiting for user input. Always use the curated filter above (or a narrower category filter) when running tests locally. The same filter is used in CI (`.github/workflows/curated-tests.yml`).

> **Important**: Do not run commands to build parts of the project and run tests at the same time.

> **Run as few tests as possible, as rarely as possible.** The curated subset takes minutes; running it after every edit wastes far more time than it saves. Pick the narrowest thing that could actually catch a regression in what you changed, and run it **once, at the end** — not after each step of a multi-part change.
> - **No test run at all** for changes that cannot alter behavior: comments, XML docs, whitespace, renaming a local, `.md` files. A build is enough to prove those still compile, and often even that is unnecessary.
> - **One targeted test** (`--filter "FullyQualifiedName~SomeTests.Method"`) while iterating on a specific fix.
> - **One category** (`--filter "Category=Misc"`) for a change confined to that area.
> - **The full curated subset** only once the change is finished, or before handing work over — not as a progress check.
>
> The same applies to builds: use a normal `dotnet build` when validation is needed, and do not rebuild after an edit that only touched comments. Avoid `-t:Compile`: it skips resource preparation and can leave a resource-less assembly in `obj` that a later incremental build copies into runnable output.

Test `.ahk` scripts live in `Keysharp.Tests/Code/`. Script-visible behavior is tested through `TestScript("script-name", true/false)`, which compiles and runs the matching `.ahk` file and checks for `PASS` in output. Direct C# tests are reserved for deterministic internal contracts that cannot safely be reached through a script and are marked `Category("Internal")`.

See `Keysharp.Tests/TESTING.md` for the test-boundary, naming, and category conventions.

`TestRunner.SetupBeforeEachTest` resets global state before each test. `CleanupAfterEachTest` disposes the `Script` object.

## Architecture: how a script runs

1. For a source run, `Runner.TryLaunchRecorded` in Core first looks for the script's launch record (`LaunchRecord`); when every recorded input is unchanged, the recorded graph is loaded without the daemon or the compiler (step 7).
2. Otherwise the compile daemon or, when none is used, the fixed first-party `parser` and `compiler` units, which Core discovers below `components/scripting`, compile the script.
3. `Lexing.Lexer` in `Keysharp.Components.Scripting.Parser` tokenizes the source; `Syntax.Parser.ParseWithDiagnostics()` builds the strongly-typed AST (`ProgramNode`).
4. `Syntax.Lowerer.Build()` (`Lowerer.Program.cs`) binds the modules, plans the units (`Lowerer.UnitPlan.cs`: one per source file for a run, one for all files in `.cks`, exe and C# project output) and returns the lowered top-level module classes; `ModuleLowerer*.cs` lowers each module.
5. `CompilerHelper.CompileCodeToByteArray()` builds the unit graph (`CompilerHelper.Units.cs`): each unit's image is taken from `CompiledStore` when its key matches, or emitted with Roslyn and kept there. On Windows, a run's units without inline C# are then merged into one assembly by `UnitMerger` (`CompilerHelper.Merge.cs`), and the launch record is written (`CompilerHelper.Store.cs`).
6. `--compile`, `--compile:exe` and `--transpile` write the single program unit to a file or project instead of running it.
7. `CompiledUnitLoader` (`Keysharp.Core/Runtime/Script/`) loads the graph's images, connects their imports and runs the entry module.
8. At runtime, AHK built-ins dispatch to the static methods in `Keysharp.Core/Builtins/`.

To debug lowering, read the C# that step 4 produces in Keyview, which shows each unit as a normal run splits them, also when the C# fails to compile. Its default view leaves out the per-statement location stamps (`KS_frame.Location = N;`) and the `global::` that roots framework names; Full code shows both. `--transpile` transpiles a script that compiles to a C# project you can build, run and debug with `dotnet`, with every source file lowered into one unit.

## Platform-specific code

Use `#if WINDOWS`, `#if LINUX`, `#if OSX` preprocessor constants. These are set in each `.csproj`. Corresponding source exclusions (`<Compile Remove="...">`) are in `Keysharp.Core.csproj`. Do not add a Windows-only API without wrapping it in `#if WINDOWS`.

## Documentation: keep it in sync with API changes

Any change to the **script-visible API surface** must be accompanied by a documentation update. That includes adding, removing, or renaming a built-in function, method, property, class, directive, or built-in variable; changing parameters, return values, or defaults; and changing which platforms a feature works on.

1. **`docs/capabilities.json`** — the source of truth for the capability matrix. Add or update the row (`category`, `feature`, `syntax`, per-platform status, `notes`, `tested-by`). Statuses are `full` / `partial` / `planned` / `unsupported` / `unknown`.
2. **`docs/capabilities.md`** — **generated, do not hand-edit.** Regenerate it after every `capabilities.json` change:
   ```powershell
   # from repo root
   pwsh scripts/generate-capabilities.ps1
   ```
   This rewrites `docs/capabilities.md` and re-injects the concise overview table into `docs/reference.md` between the `<!-- CAPABILITIES_OVERVIEW:START/END -->` markers. (`README.md` carries a separate, hand-written condensed table and is not generated.)
3. **`docs/reference.md`** — hand-maintained platform, implementation, and AutoHotkey v2 compatibility notes. Update it when the change affects per-platform support, setup/installation, or a documented difference from AutoHotkey v2.
4. **`../KeysharpDocs`** — the separate user-facing reference site, cloned as a sibling of this repo (it **is** present in the current environment). When it exists, update it in the same change:
   - Pages are hand-written HTML; most function/directive/object/statement pages live in `docs/lib/`.
   - New or renamed pages also need entries in the manually maintained `docs/static/source/data_toc.js` and `data_index.js`. Do **not** hand-edit the generated `data_search.js`.
   - Read that repo's `AGENTS.md` and `CONTRIBUTING.md` first — they define the evidence order for behavioral and platform claims (reproducible run on the named platform > Keysharp source/tests > `docs/reference.md` > reviewed `capabilities.json` rows) and the source-audit workflow.
   - Validate with `pwsh scripts/Test-Docs.ps1` from the KeysharpDocs root.
   - `pwsh scripts/verify-capabilities-parity.ps1` (run from this repo) cross-checks `docs/capabilities.json` against the KeysharpDocs index and writes `docs/capabilities-parity-report.{json,md}`.

If KeysharpDocs is not present alongside this repo, still do steps 1–3 and note in the change description that the docs site needs the matching update.

## API design principles

These decide whether a script-visible API exists at all and what shape it takes; the conventions below decide how it is spelled. Apply these first — an API that fails one of them is not fixed by renaming it.

- **Follow AutoHotkey.** Match AHK's name, shape and callback contract unless there is a clear reason a different approach is better. AHK precedent settles ties, and a Keysharp spelling that differs from AHK only by taste is a defect.
- **Automation is the focus.** Input and window automation are the core, with image capture close behind. Game automation exercises those together, under timing and throughput that matter, and is a market worth serving. Surface serving those domains carries more weight in a review than general-purpose utility surface.
- **One canonical way.** AHK offers a single way to do a thing and Keysharp does the same. Two functions, methods or properties covering similar jobs are a defect rather than a convenience, so removing surface is an ordinary outcome of a review and is cheapest before a release freezes the API.
- **A builtin has to earn the engine.** It qualifies as a language feature a script cannot implement for itself, or as something hard to implement correctly — usually cross-platform work, as with `Image` and `Overlay`. It also has to work from a normal Keysharp install: a dependency the install itself brings — including a distro package the Linux packaging declares, as `Gui.WebView` does with `libwebkit2gtk` — is fine, while one the user has to go and fetch is not. OCR lives in `Keysharp/Scripts/OCR.ks` because it needs Tesseract, and Interception driver support stays out of the engine because it needs a user-installed kernel driver. Anything failing this test belongs outside it, as a script library or a separately distributed plugin.
- **One vocabulary.** Naming and design stay consistent across the whole project, so a name learned on one class predicts the name on another.

## Conventions

- Built-in AHK functions are `public static` methods in `Keysharp.Core/Builtins/` classes.
- Inline C# (`#CSharp`) gets no special treatment: the runtime has no path, check, state or error message that exists only for classes declared in inline C#, beyond what script classes and built-ins use, unless the maintainer has explicitly agreed to it. Inline C# follows the contracts those already have.
- Mark a script-facing method, property or single accessor that must run on the UI thread with `[RequiresUIThread]`; a script's call from any other thread is marshaled there, and everything unmarked runs on the caller. A class marker covers the members the type itself declares, across its partial declarations, but not inherited members or a subclass's own. Direct C# calls bypass the marker and arrange their own UI access. Keep caller-specific work, such as dialog interruptibility and tooltip coordinate resolution, outside the marked member.
- The `Ks` module is a one-way surface layer: **the runtime does not read Ks state and does not call Ks utilities.** A new setting a script changes through a `Ks.A_*` accessor is backed by `Script.AccessorData` (or the owning subsystem) with the accessor as a wrapper; internal diagnostics go to `Diagnostics.Debug.WriteLine`. The known exceptions are type identities (`Ks.NamedArgs`, `Ks.StringBuffer`, `Ks.RealThread`, `Ks.Task`, `Ks.Clr`, `Ks.Boolean`, and `Ks.Timer`, which `A_EventInfo` returns in a timer thread), `ToolTips.cs`, and `Menu.cs`; see `docs/design-ks-component.md`.
- AHK `long`/`double`/`string` map to C# `object` at the scripting boundary. Two families convert them, each taking a default and leaving it in the out value on failure. A built-in's parameter uses `Coerce*` (`CoerceLong`, `CoerceInt`, `CoerceDouble`, `CoerceString`): no value gives the default, and anything else that does not convert raises a `TypeError`, returning false when the script continues it, so the built-in returns at once, as an AutoHotkey built-in does: `if (!name.CoerceString(out var s)) return DefaultObject;`. Internal values use `TryCoerce*`, which never raises (what a `ToString()` raises is contained). Truthiness is `Ab()`. Diagnostics use `Errors.Describe()` without invoking conversion hooks.
- Unavailable metadata on Keysharp-specific objects returns `Script.DefaultObject` when read: an empty string in v2.0 mode and unset in v2.1 mode. Keep absence distinct internally from reported zero, false or meaningful empty text, and apply the caller's mode in the getter rather than when creating the object. AHK-defined results retain their specified contracts.
- The `Script.TheScript` singleton is the single source of truth for all runtime state. It is set once at startup, by the `Script` constructor, and is never null during execution.
- Test scripts signal pass/fail by outputting a line containing `PASS` or `FAIL`.
- Suppress warnings 1701, 1702, 8981, 0164, 8974 project-wide (already in `.csproj`). Do not add new `#pragma warning disable` without a comment explaining why.
- Use comments sparingly, and keep the ones that earn their place as short as they can be. A comment should explain why the code is the way it is — including why an obvious alternative was rejected — not restate what it does.
- Do not write comments about previous state ("this *used* to …", "now also handles …", "changed from …"). The reader only sees the current code and has no knowledge of what it replaced.
- Everything a script can see is **PascalCase and spelled out** — properties, method and constructor parameters, and the keys of any object handed back to a script (`Monitor.Width`, `Highlight(X, Y, Width, Height)`, `Monitor.Bounds` → `{X, Y, Width, Height}`, `Image.MeasureText` → `{Width, Height}`). No `W`/`H`/`w`/`h` abbreviations, and no lowercase keys: property lookup is case-insensitive, so `w` and `Width` are *different* names, not two spellings of one, and a script reading `.w` from a `Width` key fails. The exceptions are AutoHotkey's own option-string letters, which are compatibility surface and must not move — `InputBox(…, "W300 H200")`, `Gui.Add(…, "w200 h30")`.
- Write comments in a plain, level voice. No shouting: do not capitalise whole words for emphasis (`NOT`, `ONLY`, `MUST`, `NOTE`), and do not lean on bold, italics or exclamation marks to make a point. If something is genuinely easy to get wrong, say so in an ordinary sentence — the reason carries the weight, not the typography. The same applies to XML doc comments and to comments in `.ks`/`.ahk` scripts.
- Prefer elegant minimal span-based changes (e.g., replacing string Substring+Trim with AsSpan().Trim()) over more verbose manual index-trimming logic when optimizing performance.
- Use stable strings for finite public choices, explicit mappings for internal enums, and useful Boolean predicates. Preserve AHK contracts; do not add enum objects or constant containers. Enum errors identify the invalid value and list the accepted choices through Keysharp's continuable error handling.

## Useful entry points for common tasks

| Task | Start here |
|------|-----------|
| Add/fix a built-in function | `Keysharp.Core/Builtins/<Category>.cs` |
| Fix a parse/syntax error | `Keysharp.Components/Scripting/Parser/Lexing/Lexer.cs`, `Parser/Syntax/Parser.cs` |
| Fix code generation (lowering) | `Keysharp.Components/Scripting/Compiler/Syntax/`: `Lowerer*.cs` (program, modules, unit plan), `ModuleLowerer*.cs` (per-module lowering), `LoweringSyntax*.cs` (shared syntax helpers) |
| Fix unit emission, store reuse or merging | `Keysharp.Components/Scripting/Compiler/CompilerHelper*.cs`, `UnitMerger.cs`; `Keysharp.Core/Internals/Scripting/CompiledStore.cs`, `LaunchRecord.cs` |
| Fix hotkey/hook behavior | `Internals/Input/Hooks/HookThread.cs`, `Internals/Input/Keyboard/HotkeyDefinition.cs` |
| Fix timer behavior | `Internals/Threading/ScriptTimerManager.cs` |
| Fix GUI | `Builtins/Gui/Gui.cs`, platform-specific `Windows/` or `Unix/` subfolder |
| Add a test | Prefer `Keysharp.Tests/Code/<script-name>.ahk`, use `Keysharp.Tests/<Category>Tests.cs` if really needed |
| Document an API change | `docs/capabilities.json` → regenerate `docs/capabilities.md`, then `docs/reference.md` and `../KeysharpDocs` — see [Documentation: keep it in sync with API changes](#documentation-keep-it-in-sync-with-api-changes) |
