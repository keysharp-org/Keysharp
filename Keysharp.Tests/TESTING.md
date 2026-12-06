# Keysharp test conventions

Tests exercise the highest stable boundary that can deterministically prove the behavior.

## Script-visible behavior

AHK syntax, built-ins, classes, directives, and runtime behavior belong in `Code/*.ahk`. A small NUnit method should invoke the script through `TestScript(...)`. This path covers lexing, parsing, lowering, compilation, dynamic dispatch, and runtime behavior together.

New test scripts must include the directives below so failures cannot open a modal dialog. `#Warn All, StdOut` covers
only its own module, and `#Warn StdOut` sets the mode of the whole program, imported files included:

```ahk
#ErrorStdOut
#Warn StdOut
#Warn All, StdOut
```

For input fixtures under `Code/`, include `<testpaths>` and use `TestFixturePath("DirCopy/file1.txt")`.
The helper resolves paths from its own source file, so it also works when the test body is compiled from text inside a function wrapper.
Keep generated output in temporary files with cleanup, rather than writing into the fixture directory. Do not assume a working directory or a fixed depth below `bin/`.

### Assertions

A script is silent while it succeeds and writes a single `pass` once it reaches its end. The runner accepts
nothing else: a non-zero exit code, empty output, a `fail` tag, or an error trace all fail the test, and so does
a run that stopped partway and never reached the final `pass`.

```ahk
#Include <assert>

AssertEq(arr[1], 10, A_LineNumber)               ; writes "fail line 12 (got <11> want <10>)"
Assert(x > 0 && y < 10, A_LineNumber)            ; writes "fail line 13"
Throws(() => arr[99], A_LineNumber)              ; writes "fail line 14 (no throw)"
Throws(() => Foo(), A_LineNumber, TypeError)     ; ... and names the wrong class when one is given
...
FileAppend "pass", "*"                           ; last thing the script runs
```

Reach for `AssertEq` whenever the check is an equality: it names both values, so a failure needs no second
run to find out what was actually produced. `Assert` is for everything else — compound conditions, `is`
tests, inequalities — where there is no single pair of values to show. `AssertEq` compares with `==`, so a
check that genuinely depends on `=`'s case-insensitive string match must stay an `Assert`.

`A_LineNumber` uses the current source metadata, so the assertion tag follows its source line. Omit it and
the failure is tagged with the assertion's ordinal instead. For "this must not throw", use a plain `try`/`catch`
with `Assert(false, A_LineNumber)` in the catch.

Put the final `pass` where the script really ends — ahead of a top-level `ExitApp`, or ahead of the first
`#Module` block — not merely on the last line. A script that another one `#include`s never writes its own.

Keep the branch structure when the branch structure is what is under test (`flow-if.ahk`): record which branch
ran in a variable and assert on that afterwards, rather than collapsing the construct into one `Assert`.

Use `RunScript(...)` directly only when a test needs generated source, separate compilations, diagnostic text, an exit code, or another result that `TestScript(...)` cannot expose.

## Internal contracts

A direct C# test is appropriate when the behavior cannot be tested safely or deterministically from a script. Examples include compiler diagnostics, protocol framing, injected clocks, concurrent state machines, native event construction, and platform adapters that would otherwise need hardware or permissions.

Mark implementation-facing contracts or their fixture with `Category("Internal")`; public compiler and command-line boundary tests do not need that label. Add `Category("Curated")` only when the entire selected scope is deterministic, non-interactive, and safe on every platform where it compiles.

Do not assert token sequences, AST printer output, generated C# text, reflected field layout, or private helper behavior when an executable script can prove the same contract. Keep a representation-level assertion only when that representation is itself the boundary between components.

## Names and coverage

- Name tests after the feature or compact scenario, such as `PowerPrecedence`, `NamedArgErrors`, or `RetryLimit`.
- Put detailed inputs and expectations in the test body, assertion message, or `[TestCase]` data rather than encoding a sentence in the method name.
- Prefer one behavior script with related checks over many one-assertion C# methods.
- Add a check to the existing script that owns its topic, such as `class-props.ahk` or `func-opt-params.ahk`, rather than creating a script to collect one change's checks. Create a new script only when there is a strong reason, such as a test that fits none of the existing ones. First look for an existing check that already covers the behavior.
- A script run with `TestScript(name, true)` is also compiled wrapped in a function, where a class cannot be declared, so a check added to one builds the objects it needs with `DefineProp`.
- Before keeping an internal test, check whether an existing behavior script already covers its observable result. Remove redundant coverage.
- When fixing a regression, add the script-level test first. Add an internal test only when it contributes deterministic coverage the script cannot provide.

## Execution safety

`Code/Gui/guitest.ks` is interactive and skips operations the compositor reports as unsupported. Run native tray checks in a separate, self-terminating process; the test host does not publish icons.

For nested Wayland tests, point both Keysharp and keysharp-desktop at the nested display. Verify with `keysharp-desktop probe`, then restore the outer desktop's service afterwards.

The full suite includes interactive and permission-sensitive fixtures. Run the curated filter from the repository `AGENTS.md`, a narrower category, or a specific test. Never add `[Parallelizable]`; the suite shares `Script.TheScript` state.

The large literal merging case is marked `Stress` and requires `KEYSHARP_TEST_LARGE=1`; it uses about 1 GB of memory. Without that opt-in it is skipped. The smaller case runs normally.

Windows compile-daemon integration cases exclude processes above medium integrity; integrity ownership fixtures require exactly medium. The hosted Windows [curated run on 2026-11-18](https://github.com/keysharp-org/Keysharp/actions/runs/44402103478/job/135147691113) skipped `ExistingDaemonAndLocalFallback` because it ran elevated. A successful elevated CI run therefore does not establish coverage of daemon ownership, handle inheritance or serving requests. Run those contracts separately from a normal, unelevated shell. The linked results cover only the tests present at that commit.

Package restoration integrations also require an unelevated process. Launch-record and bundled native-library extraction tests require a trusted user cache; elevated hosted runners can have an administrator-owned local application data folder which Keysharp refuses. These cases skip when their prerequisites are unavailable and still require coverage from a normal Windows shell. Security refusal tests remain enabled.

On macOS, `MacFinderTests` launches isolated copies of `Keysharp.app` through LaunchServices to check Finder reopening and reload. It requires a desktop session and runs the UI in those child processes. The normal macOS settings exclude its `Gui` category; run it explicitly with:

```sh
dotnet test Keysharp.Tests/Keysharp.Tests.csproj -c Debug \
  --settings Keysharp.Tests/keysharp.macos.finder.runsettings \
  --filter 'FullyQualifiedName~MacFinderTests'
```

Run `mac-external-menu.ahk`, `mac-control-send-owned.ahk`, and `mac-control-send-external.ahk` through the built macOS app so AppKit uses the main thread:

```sh
KEYSHARP_DAEMON=0 bin/Debug/net10.0/Keysharp.app/Contents/MacOS/Keysharp Keysharp.Tests/Code/mac-control-send-owned.ahk
```

The external fixtures require existing Accessibility grants and use disposable children with 30-second watchdogs. Use an outer timeout for unattended runs. All three belong to the `Gui` category, excluded by normal macOS settings.

On Windows in a restricted sandbox, run tests through `scripts/test-sandbox.ps1` from the repository root:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/test-sandbox.ps1 -Filter 'FullyQualifiedName~InputHookTests.KeyOpt'
```

The filter is required. The script maps the checkout to a temporary free drive because NUnit scans parent directories of its assembly for extensions, and the normal checkout path can lead outside the sandbox. It runs `dotnet test` with shared compilation disabled, writes test results under `Keysharp.Tests/TestResults`, and removes the drive mapping when the command exits. Use the curated filter from `AGENTS.md` when running the wider safe subset.

For a broad filtered run, add `-Workers 4` to run three audited compiler, package, deployment and pure-language workers alongside one session worker. Each host remains serialized. Desktop, input and unclassified fixtures stay together in the session worker; the independent workers do not mutate those session resources. The original filter applies to every worker; sharding does not remove tests. Every host gets a private temporary working directory. The wrapper builds once before starting workers. Add `-NoBuild` only when the selected configuration is already up to date.

Workers start inside Windows jobs, which retain ownership of their descendants after a worker exits. The wrapper stops those jobs before deleting working directories or removing the temporary drive, including for a single-worker run. Check this cleanup without building or running the suite:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/test-worker-job.ps1
```

Runtime-import process fixtures share an owned compiler daemon to avoid repeating cold compiler startup. Deployment and daemon-fallback tests retain their separate local-compilation checks. Missing optional library fixtures are skipped; set `KEYSHARP_UNIT_LIBRARY_SCRIPT` to run those checks against your own library.
