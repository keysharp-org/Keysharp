# Optional scripting units

Keysharp treats source processing as two optional, first-party deployment units:

- `parser` contains the lexer, parser, internal AST, and Roslyn-free syntax validation.
- `compiler` contains lowering and Roslyn compilation. It depends on the parser assembly internally, but does not advertise syntax validation; a host which asks to validate syntax must have the dedicated `parser` unit.

`Keysharp.Core` references neither unit and declares what it exchanges with them: the component interfaces, in the `Keysharp.Components.Scripting` namespace, and the compiled-unit graph, in `Keysharp.Internals.Scripting`. A compiled script which does not process source therefore needs neither implementation unit nor Roslyn.

The first read of `IScriptCompilationResult.CompiledGraph` creates a copy for that result. Managed callers can edit it. `WriteRuntimeGraph` always writes the compiler's original graph.

Managed compilation results expose `AssemblyBytes` for assembly and executable outputs, `CompiledGraph` for in-memory execution, and `ProjectFiles` for C# project exports. Other outputs return null for `AssemblyBytes`. `GeneratedCode` and exact `CompiledCode` are available when the compilation emits generated code through `EmitGeneratedCode`, including import requests; stored images alone are not a complete source view. `RefreshStore` bypasses stored images for both ordinary compilations and imports.

## Application configuration boundary

`#App` is the declarative application descriptor. A key belongs there when it independently states a final application fact: identity or metadata, packaged assets, generated host shape, a presentation default, or a fixed integration identifier. Multiple blocks merge by key; no key is a source command or observes intermediate state.

Standalone directives select compiler or execution policy: front-end behavior, launch behavior, or source-ordered state transitions. The parser applies `#ErrorStdOut` when it reaches the directive, `#SingleInstance` selects launch policy, and `#NoTrayIcon`/`#TrayIcon` form one ordered tray-state directive family. `#App Icon` is instead the application-wide presentation icon used by the artifact, windows and dialogs, with the tray using it as its fallback.

`AppManifest` carries descriptor data and startup controls which must reach a compiled script before chrome exists. `#ErrorStdOut` instead travels on a failed parser/compiler result and lowers to its source-ordered runtime assignment on success. The compiled graph carries the manifest, which contains only runtime values and canonical main-script-relative resource keys; resolved build paths and payload worklists remain compiler-only, and payload bytes are separate assembly resources.

## Identity and compatibility

The IDs are fixed. This boundary supports optional first-party packaging and capability discovery; it is not a general third-party provider-selection API. Each `component.json` declares:

- `schemaVersion`: the descriptor format version;
- `build`: the version and module identity of the exact Core build the component uses;
- `id`: `parser` or `compiler`;
- the implementation assembly and type;
- the exact capability and payload files.

The registry rejects unknown IDs, capabilities, and schema versions. Since components use Core internals, loading requires the exact Core build recorded by the build-generated descriptor, which establishes API compatibility. `IsComponentAvailable` means the matching unit was found, validated, and loaded successfully. Search roots may contain another copy of the same unit, so a broken earlier copy falls through to a valid later one.

## Deployment

A `.cks` deploys its required units below `components/scripting/<id>` beside it, and the runtime searches beside the executing artifact before its own installation. A `--compile:exe` executable carries them inside itself and loads managed assemblies from that payload.

Compiler requirements are recorded while lowering statically visible `Module.Import`, `RunScript` and `CompileScript` calls; `ValidateScript` requires the parser. `--with-*` adds a unit explicitly and `--without-*` overrides automatic inclusion. Raw assembly output to stdout is rejected when scripting-component sidecars are required because there is no destination in which to deploy them. Package assets for stdout output must be deployed separately.

When daemon use is enabled, `RunScript` and `CompileScript` first try an existing compatible daemon from a matching Keysharp installation, avoiding loading the compiler into the calling process. They never start a daemon and fall back to local compilation when none is available. Discovery requires the matching launcher and compiler payload beside the runtime; isolated compiled hosts use their local compiler. `KEYSHARP_DAEMON` uses the launcher's policy: enabled by default in release builds and disabled in debug builds, and always disabled above medium integrity on Windows, where a caller also refuses a daemon below its own integrity level. `RunScript` also falls back locally when packages need restoring; `CompileScript` never restores packages. `ValidateScript` always uses the parser in the calling process.

Daemon discovery is scoped to the matching installation, user account and effective cache root. Processes using different cache roots use different daemons.

The custom load context shares only assemblies whose type identity crosses the boundary: Core, the package contract, and Semver. Other dependencies resolve relative to the unit, avoiding broad host-version substitution.

The lexer and parser use the public `ScriptTokenKind` contract directly. The lexer keeps its deferred hotstring-body marker private and replaces it before publishing tokens. Lowered units keep each generated tree, its display header and optional project source information in one record. Local and daemon compilation share one internal outcome carrying the program or packaged output with its diagnostics.

An eligible main-script edit parses and binds only the main script, against the libraries' graph and complete module interfaces from the last compile of the project. The compiler keeps the most recent project's imported syntax and optional library projection in one memory cache. Library edits run binding again, reusing unchanged imported syntax whose recorded inputs still hold. Source sites, inclusion order and mode resolution belong to each lowering request so reuse does not modify the parsed syntax. Generated-code requests run the complete frontend and keep their Roslyn trees on the result. In a new process, after a daemon restart, or for another script, the library projection comes from the script's launch record, which holds the same graph and inputs, and its images from the store. When the record omits source text, it reconstructs it from that file's verified bytes using the recorded encoding. Source hashes, resolution probes, environment inputs and compiler references are checked before reuse, and a missing store entry is a miss.

The snapshot records the main script's import order, the file containing each import, and the directory used to resolve imports from in-memory source. Moving an import to another included file or changing the order runs the complete frontend to rebuild the library graph and its startup order. The complete frontend also handles main-script inline C#, main-script class derivation, and other unsupported contexts. The initial compile keeps the main script outside the merged library image, so editing it does not change the library image a new runtime process loads. Keyview uses the same compiler session.

Inline C# unit keys include the effective compilation symbols. A referenced method's `ConditionalAttribute` can depend on a symbol that never appears in its caller's source. Changing those symbols also invalidates the project's library snapshot.

Inline C# in a module or generated script class cannot shadow the generated helper names `KS_Program`, `KS_Sites`, `KS_Operators`, `KS_Checkpoints` or names starting with `KS_Module_`.

ReadyToRun profile training starts with an isolated empty cache and disables daemon use, so prior user launches cannot replace its compiler work with cache hits.

On Windows the compiler can merge several units into one assembly to reduce load time. The merger is optional: an unsupported standard CLI table keeps the group's original units, which load individually. The explicit table catalogs in [UnitMerger](Compiler/UnitMerger.cs) distinguish the tables it rewrites from the forms it preserves in their original images:

| Table form | Merger behavior |
|---|---|
| Module and assembly identity, definitions, references, signatures, attributes, constants, nesting, generics, layouts and field data | Rewrite and merge the supported tables. |
| Field, method, parameter, event and property pointer tables; marshalling and security; module references and P/Invoke; legacy assembly platform tables; files, exported types and resources | Keep the original images. |
| Managed resources; Win32 resources other than the version resource; debug directory entries other than the reproducible one; global fields and methods; a type moved into its unit's namespace whose old name appears in an attribute value; two top-level types of one name in a part; assembly or module attributes that differ between parts; more rows than one assembly holds | Keep the original images. |
| Edit-and-continue, portable-PDB or unclassified tables | Reject as outside the standalone unit contract. |

Every part's canonical identity and structural preflight are checked before choosing fallback. Well-formed signatures and attributes outside the merger's support also keep their original images. Invalid identities and malformed data remain errors; fallback does not catch arbitrary merge failures or discard metadata.

## Compilation and cache ownership

The parser produces the AST and source sites. The lowerer groups source files, binds modules, plans units, and generates their code and interfaces. `CompilerHelper` emits or reuses canonical images and assembles the graph. Core owns the graph format, validation, linking and runtime loading; it has no parser or Roslyn dependency.

A source file and its includes normally form one unit. Inheritance involving inline C# can join source groups because C# must compile those declarations together. Assembly, executable and C# project exports compile their source groups into one program unit. Merging runtime unit images is a separate metadata operation; it does not reparse or lower their source.

A compile that takes units from the store keeps up to four (`CompilerHelper.MostApart`) merging units out of its merged images, so the merged image of the rest is the one an earlier compile kept: those it emitted and those the program's last compile, as its launch record gives it, left out. Each loads as an assembly of its own. When more than four qualify, only the emitted ones stay out if they are at most four, and otherwise none do. A first compile, or one without a launch record, merges every merging unit.

| Cache | Owner | Reuse condition |
|---|---|---|
| Canonical unit images | `CompiledStore` | The unit key matches the compiler build, reference metadata, parsed source and reachable binding surface, including compiled base dependencies. |
| Merged images | `CompiledStore` | The merged key matches the CodeId of each merged unit, in order, and the slots its bindings take. Images merged from source without a file stay in memory. |
| Imported syntax and library projection | `ProjectCompilationCache` | Parsed groups require matching preprocessing context and recorded inputs. The library projection also requires eligible main-script settings and import order. |
| Complete launch graph | `LaunchRecord` | Request options and every recorded source, lookup, environment and reference input still hold; all required images remain available and valid. |

The project cache retains imported syntax, source text and metadata, with a 128 MiB admission budget shared by the parsed groups and library projection. Parse allocation and metadata decoding charges conservatively account for retained objects; the budget is separate from the 64 MiB budget of entries the compile daemon keeps in memory. Images remain in the unit store, which is bounded on disk at 1 GiB, least recently used first; an entry unused for 7 days is removed whatever the folder's size. Results keep requested generated trees and any inline syntax needed for their lazy `InlineCode` view; the project cache retains neither. The daemon releases the project cache before its existing idle memory collection, after 60 seconds by default. The next eligible main-script edit recovers the libraries from the validated launch record.

The unit key selects reusable code. Its CodeId also includes the module interfaces needed to bind a consumer. Source paths, source sites and runtime state belong to instances, so sharing code does not share module state. Independent instances of equal code retain distinct type identities, while aliases of one instance share its identity.

Script comments, blank lines, indentation, line endings and encoding do not change the compilation key outside literal and inline C# text. Parsed-source caches still validate the complete input text. A formatting edit therefore gets fresh source sites and warnings while reusing the code. Inline C# text remains a code input because its comments can affect `CallerLineNumber`.

The graph records the application's selected AHK module explicitly. A source library can declare it; an independently compiled library's private AHK module keeps its own owner. Application AHK objects remain live when runtime imports first declare or later extend that module.

Dependency lookup has a separate owner: source first imported by a closed library keeps that library's dependency copies while following the application's AHK changes. This scope travels with the instance, rather than its code image, because the same source image can bind different copies in different runs.

Each loaded instance retains its resolved file roots in the runtime registry. Runtime imports stream those roots in scope order; repeated calls with the same caller, file and name use the existing import memoization.

Import surfaces contain the bindings a consumer can reach. Hashing and lowering share their ordered, read-only binding maps. A wildcard import does not make unrelated exports part of that surface unless dynamic enumeration can observe them. This boundary lets an unrelated library change leave a consumer's image reusable.

Compiled module interfaces also own runtime import bindings. Serialized programs decode those interfaces when dynamic module lookup or runtime compilation first needs them; ordinary static calls do not decode them. There is no separate runtime import table.

Unit and merged-image entries are committed only after the compilation succeeds. Missing, corrupt or incompatible cache data is a miss and falls back to compilation. Cache eviction affects startup cost, not program behavior. Generated-code requests retain or regenerate the trees needed for display rather than treating stored images as source.

Unit admission checks the canonical assembly name against the requested key before linking or merging. Root source reads use the same normalized path as parsing and source metadata, so alternate spellings do not retain the root among reusable library inputs.

Windows readers refuse entries below their integrity level. Directory delete permissions can still allow an entry to be removed, which causes recompilation.

A runtime import checks its package dependencies before loading new script assemblies. If loading fails, it retries compilation once with stored images bypassed, replacing refreshed entries. Imported targets of reopened modules are checked before the new registry state is published.
