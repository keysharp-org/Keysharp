# Build Keysharp

Install the .NET 10 SDK. On Linux and macOS, clone the Eto fork beside this checkout:

```sh
git clone -b Keysharp --recurse-submodules https://github.com/keysharp-org/Eto.git ../Eto
dotnet build Keysharp.sln -c Debug
```

Windows builds only need the `dotnet build` command. The output is under
`bin/Debug/net10.0-windows/` on Windows or `bin/Debug/net10.0/` on Linux.
The Linux brokers are runtime dependencies for their respective features; building
Keysharp does not build or install them. Install them using
[Linux setup](install-linux.md) or build them from their own repositories.

Architecture is selected with a runtime identifier, such as `-r linux-arm64` or
`-r win-arm64`. Keep the managed platform as AnyCPU.

To limit the launcher RIDs restored for packaging, use
`-p:KeysharpRuntimeIdentifiers=linux-x64`. This applies to Keysharp and Keyview;
their library dependencies retain portable builds. The Linux packager sets this
automatically.

## Compiler precompilation

RID-specific publishes with `PublishReadyToRun=true` partially precompile the two
Roslyn assemblies using a profile generated from compilation of the bundled
scripts. Cross-module generic instantiations are also precompiled to reduce cold
compilation time. Ordinary builds keep the compiler as IL.

Other eligible application assemblies, including Keysharp.Core and Eto/GTK, use
standard full ReadyToRun. Package-provider assemblies remain IL.

Publishing builds a host-compatible IL launcher, compiles the bundled scripts in
one process without running them, and converts its JIT trace with `dotnet-pgo`.
The profile is cached under `obj/compile-profile`, shared by Keysharp and Keyview,
and refreshed when its compiler, runtime, tool, or script inputs change. Training
outputs are build artifacts; packaged scripts are still compiled for the target.
The profile and profiling tools are not shipped.

The profiling tool is a pinned build dependency restored from Microsoft's public
`dotnet10-transport` feed. Publishing with restored dependencies needs no tool
installation, network access, or PowerShell. Set `-p:PublishReadyToRun=false` to
publish IL instead, or `-p:ScriptingCompilerProfile=<path>` to supply an existing
profile and skip training. Delete `obj/compile-profile` to force fresh training.

## Compiled scripts

Keysharp compiles the main script and imported files into units. Files
in an import cycle, or files that must compile together, share a unit. A `.cks`
packages the whole program, including its imports, into one assembly. Running it
needs the installed runtime but no compiler, unless the script itself compiles
new source through a function such as `RunScript`.

The daemon keeps one compiler warm for source runs, validation and compilation.
For compiled output, it packages the artifact; the caller writes it and its
support files. Without the daemon, a multi-script `--compile` run shares one
in-process compiler. See the
[command-line reference](reference.md#additions-and-improvements) for output
formats and version compatibility.

## Create release packages

At each release, refresh the transpiled project that later releases of its minor
version are tested against, from a Windows Debug build of the release, and commit it:

```powershell
pwsh scripts/refresh-export-guard.ps1
```

Before 0.1.0, run it also after a change to generated code or to the compiled-program
format, as a project then runs only on the build that transpiled it.

Run the packaging script on the target operating system and architecture:

| Platform | Command | Output |
| --- | --- | --- |
| Windows | `pwsh Keysharp.Install/package-windows.ps1` | MSI and ZIP in `dist/` |
| Linux | `bash Keysharp.Install/package-linux.sh` | Archive and Debian package in `dist/` |
| macOS | `bash Keysharp.Install/package-macos.sh` | PKG and DMG in `dist/` |

For Linux and macOS packaging, set `ETO_ROOT` to use an Eto checkout outside `../Eto`,
for example `ETO_ROOT="/path/to/Eto" bash Keysharp.Install/package-macos.sh`.

Windows packaging restores WiX from NuGet. On Linux, generating the Debian package
requires `dpkg-dev`; the Launchpad source uploads are described in
[Keysharp.Install/ppa/README.md](../Keysharp.Install/ppa/README.md).

Windows MSI packages set `MSIFASTINSTALL=1` to skip System Restore checkpoints,
which can cause long waits before UAC. Normal MSI rollback remains enabled.
Logging is opt-in, for example `msiexec /i Keysharp-win-x64.msi /L*V install.log`.

For Arch/AUR or another distribution package:

```sh
bash Keysharp.Install/package-linux.sh --stage
bash Keysharp.Install/package-linux.sh --install "$pkgdir"
```

From an extracted archive, use `bash ./install.sh --install "$pkgdir"` instead.
Both stage under `$pkgdir/usr` without root privileges, runtime checks or live
system changes; the package manager handles dependencies, MIME/udev refreshes and
removal. Keep any `RID` and `KEYSHARP_DIST_DIR` overrides the same for both commands.
Arch recipes should also install `license.txt` (archive: `doc/license.txt`) under
`$pkgdir/usr/share/licenses/keysharp/`.

Build-only project references restore the bundled components without adding their
parser, compiler or package-provider dependencies to the application's runtime
dependency graph. The packagers need no separate component restore step.

Linux and macOS packages include a `Keysharp.exe` compatibility shim beside the
`Keysharp` executable: the script `Keysharp.Install/editor-shim.sh`. On macOS, it
is added to the app bundle before signing.

macOS packaging uses Apple's `pkgbuild`, `productbuild` and `hdiutil`. The PKG
installs the apps for all users or only the current user, and its optional
terminal-command and launch choices are payload-free packages whose
postinstall runs `Keysharp.Install/macos/install.sh`. The DMG holds the PKG and
`uninstall.sh` as **Uninstall Keysharp.command**; the same uninstaller is also
in `Keysharp.app/Contents/Resources` for the dashboard. See
[macOS installation](reference.md#installing-on-macos).

For local macOS builds, the script reuses a `Keysharp` signing identity when it
exists. Create one with `bash Keysharp.Install/macos/create-signing-cert.sh`;
`APP_CERT` selects another identity, `AUTO_SIGN=false` disables automatic selection,
`ADHOC_SIGN=true` requests ad-hoc signing, and `SKIP_SIGN=true` skips signing. A
stable self-signed identity helps keep the app's permission identity across local
updates. Local self-signed, ad-hoc-signed, and unsigned builds are not notarized and
can still be blocked by Gatekeeper.

Public notarized distribution requires a **Developer ID Application** certificate
for all apps and the DMG, a **Developer ID Installer** certificate for the PKG,
and Apple notarization credentials. `APP_CERT`, `INSTALLER_CERT`, and
`NOTARY_PROFILE` select these; successful notarization also requires valid
signatures, hardened runtime, and secure timestamps. See
[Apple's notarization requirements](https://developer.apple.com/documentation/security/notarizing-macos-software-before-distribution).
The existing Keysharp and Keyview bundle layout mixes managed files and resources
in `Contents/MacOS` and uses `codesign --deep` when signing. This route has not been
validated for Developer ID notarization; certificate settings alone do not prove
that a package is ready for public distribution. Apple recommends separating
code from resources and signing nested code individually, from the inside out:
[macOS Code Signing In Depth](https://developer.apple.com/library/archive/technotes/tn2206/_index.html).

See [the reference](reference.md) for platform-specific prerequisites and packaging
options. Use the individual scripts' `--help` (or PowerShell parameter help) for flags.

For tests, follow [Keysharp.Tests/TESTING.md](../Keysharp.Tests/TESTING.md).
Use the curated filter or a narrower noninteractive test; a full unfiltered test
run includes tests that require user input.
