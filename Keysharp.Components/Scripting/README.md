# Optional scripting units

Keysharp treats source processing as two optional, first-party deployment units:

- `parser` contains the lexer, parser, internal AST, and Roslyn-free syntax validation.
- `compiler` contains lowering and Roslyn compilation. It depends on the parser assembly internally, but does not advertise syntax validation; a host which asks to validate syntax must have the dedicated `parser` unit.

`Keysharp.Core` references neither unit and declares what it exchanges with them: the component interfaces, in the `Keysharp.Components.Scripting` namespace, and the compiled-unit graph, in `Keysharp.Internals.Scripting`. A compiled script which does not process source therefore needs neither implementation unit nor Roslyn.

## Application configuration boundary

`#App` is the declarative application descriptor. A key belongs there when it independently states a final application fact: identity or metadata, packaged assets, generated host shape, a presentation default, or a fixed integration identifier. Multiple blocks merge by key; no key is a source command or observes intermediate state.

Standalone directives select compiler or execution policy: front-end behavior, launch behavior, or source-ordered state transitions. The parser applies `#ErrorStdOut` when it reaches the directive, `#SingleInstance` selects launch policy, and `#NoTrayIcon`/`#TrayIcon` form one ordered tray-state directive family. `#App Icon` is instead the application-wide presentation icon used by the artifact, windows and dialogs, with the tray using it as its fallback.

`AppManifest` carries descriptor data and startup controls which must reach a compiled script before chrome exists. `#ErrorStdOut` instead travels on a failed parser/compiler result and lowers to its source-ordered runtime assignment on success. The compiled graph carries the manifest, which contains only runtime values and canonical main-script-relative resource keys; resolved build paths and payload worklists remain compiler-only, and payload bytes are separate assembly resources.

## Identity and compatibility

The IDs are fixed. This boundary supports optional first-party packaging and capability discovery; it is not a general third-party provider-selection API. Each `component.json` declares:

- `schemaVersion`: the descriptor format version;
- `build`: the `Keysharp.Core` build the unit was built with, as version and MVID;
- `id`: `parser` or `compiler`;
- the implementation assembly and type;
- the exact capability and payload files.

The units use Core internals, so each works only with the Core it was built with. The build writes `build` into the copy of `component.json` that it deploys, in place of the source file's `{core-build}`, and the registry skips a unit of another build; when no other copy loads, the failure names both builds. Rebuilding Core alone therefore needs the units rebuilt too.

The registry rejects unknown IDs, capabilities, and schema versions. `ComponentAvailable` means the matching unit was found, validated, and loaded successfully. Search roots may contain another copy of the same unit, so a broken earlier copy falls through to a valid later one.

## Deployment

A `.cks` deploys its required units below `components/scripting/<id>` beside it, and the runtime searches beside the executing artifact before its own installation. A `--compile:exe` executable carries them inside itself and extracts them with the rest of its files.

Compiler requirements are recorded while lowering statically visible `RunScript` and `CompileScript` calls; `ValidateScript` requires the parser. `--with-*` adds a unit explicitly and `--without-*` overrides automatic inclusion. Raw assembly output to stdout is rejected when sidecars are required because there is no destination in which to deploy them.

When daemon use is enabled, `RunScript` and `CompileScript` first try an existing compatible daemon from a matching Keysharp installation, avoiding loading the compiler into the calling process. They never start a daemon and fall back to local compilation when none is available. Discovery requires the matching launcher and compiler payload beside the runtime; isolated compiled hosts use their local compiler. `KEYSHARP_DAEMON` uses the launcher's policy: enabled by default in release builds and disabled in debug builds, and always disabled above medium integrity on Windows, where a caller also refuses a daemon below its own integrity level. `RunScript` also falls back locally when packages need restoring; `CompileScript` never restores packages. `ValidateScript` always uses the parser in the calling process.

The custom load context shares only assemblies whose type identity crosses the boundary: Core, the package contract, and Semver. Other dependencies resolve relative to the unit, avoiding broad host-version substitution.
