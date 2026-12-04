<img src="assets/Keysharp.png" Alt="Project logo" width="128" height="128">

# Keysharp

Keysharp is a cross-platform C# implementation of [AutoHotkey v2](https://www.autohotkey.com/docs/v2/), targeting AutoHotkey v2.1-alpha.39 compatibility. It parses AutoHotkey-style scripts, compiles them through .NET, and runs them on Windows, Linux, and macOS.

> **Status:** under active development and not yet recommended for production. Windows has the broadest compatibility; Linux and macOS support continues to improve.

Most scripts run unmodified on Windows. On Linux and macOS, calls to Windows DLLs, registry functions and native COM interfaces need platform-specific replacements. `DllCall` can call each platform's native libraries, and `ComObject` uses D-Bus on Linux and Apple Events on macOS; see the [platform details](docs/reference.md#comobject-off-windows).

- [Download a release](https://github.com/keysharp-org/Keysharp/releases)
- [Platform compatibility](#platform-compatibility)
- [Full setup & build guide](docs/reference.md)
- [AutoHotkey v2 differences](docs/reference.md#differences)

## Demos

<a href="https://github.com/user-attachments/assets/c362ccf2-f096-4d0e-960a-aef2d9ce46b5" target="_blank">▶ Watch the Keysharp demos</a> *(8 MB GIF)*

See the [demos folder](./demos) for example scripts showcasing Keysharp's
cross-platform image, overlay, OCR, input and window-management APIs.

## Quick Start

1. Install Keysharp for your platform (see [Install](#install)).
2. Create a script named `hello.ks`:
   ```ahk
   MsgBox("Hello from Keysharp!")
   ```
3. Double-click it, or run it from a terminal:
   ```sh
   keysharp hello.ks
   ```

Keysharp runs `.ahk`/`.ks` source scripts and `.cks` compiled scripts. It also ships **Keyview**, a lightweight editor with live validation, running, and `.cks` compilation — open it without a file for an autosaved scratchpad.

For per-platform setup, permissions, portable/standalone runs, command-line switches, and building from source, see the [detailed reference](docs/reference.md).

## Install

Prebuilt packages are on the [Releases](https://github.com/keysharp-org/Keysharp/releases) page. All platforms require the [.NET 10 runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (the Linux and macOS installers help set this up).

### Windows

- **Install:** download and run the MSI. It associates `.ks`/`.cks` files, adds **Edit** (open in Keyview) and **Compile** right-click actions, and can add Keysharp to `PATH`.
- **Run:** double-click a script, or `Keysharp.exe hello.ks`.
- **Uninstall:** Settings → Apps → Installed apps.
- **VS Code:** with thqby's *AutoHotkey v2 Language Support* extension, set the interpreter path to your `Keysharp.exe` (usually `C:\Program Files\Keysharp\Keysharp.exe`).

### Linux

On Ubuntu 24.04 (noble), Ubuntu 26.04 (resolute), and derivatives using those bases
(including Pop!_OS 24.04), prefer the [Launchpad PPA](https://launchpad.net/~descolada/+archive/ubuntu/keysharp)
so apt keeps installed packages updated:

```sh
sudo apt install software-properties-common
sudo add-apt-repository ppa:descolada/keysharp
sudo apt update
sudo apt install keysharp
```

On GNOME or Cinnamon, run `keysharp-desktop enable-extension` as your graphical
user and log out and back in if requested.

The PPA does not target Debian or Ubuntu 22.04-based distributions such as Pop!_OS 22.04.

- On Debian and other supported distributions,
  download `keysharp-linux-setup.sh` from a [release](https://github.com/keysharp-org/Keysharp/releases), then run:
  ```sh
  sudo sh ./keysharp-linux-setup.sh
  ```
- Log out and back in if setup reports a newly enabled compositor extension.
- Run `keysharp hello.ks`.

Setup adds the optional `keysharp-input` and `keysharp-desktop` services and keeps
healthy compatible installations. [Linux installation](docs/install-linux.md) covers
updates, optional components, diagnosis, portable installs, removal and VS Code.

For VS Code, use the bundled `Keysharp.exe` compatibility shim beside `Keysharp`;
see the [interpreter paths](docs/install-linux.md#vs-code).

On NixOS, use the [NixOS guide](docs/linux-nixos.md) for a flake-based installation,
GNOME or COSMIC setup, and source-build commands. The release installer does not
configure NixOS services.

### macOS

- **Requirements:** macOS 15 or later. Download `osx-arm64` for Apple Silicon or `osx-x64` for an Intel Mac.
- **Install:** open the **DMG** and double-click **Install Keysharp** (or run the standalone **PKG**). Apple's Installer lets you install for all users in `/Applications` (administrator password) or only for yourself in `~/Applications`. It downloads the .NET 10 runtime if needed. Under **Customize**, terminal commands and opening Keysharp afterwards are selected by default. Per-user terminal commands go in `~/.local/bin`, which is added to your login shell's `PATH`; open a new Terminal window to use them.
- **Gatekeeper:** local self-signed, ad-hoc-signed, and unsigned builds are not notarized. If macOS blocks setup, try opening it and then choose **System Settings → Privacy & Security → Open Anyway**, following [Apple's instructions](https://support.apple.com/en-us/102445). For a trusted download whose quarantine flag prevents opening, clear that flag:

  ```bash
  # Use the actual file you downloaded (the .pkg works the same way).
  xattr -dr com.apple.quarantine ~/Downloads/keysharp-*-osx-*.dmg
  ```

  If an installed app is blocked for the same reason, clear its quarantine flag:

  ```bash
  xattr -dr com.apple.quarantine /Applications/Keysharp.app /Applications/Keyview.app
  ```

  For a per-user installation, replace `/Applications` with `"$HOME/Applications"`.
- **Run:** `keysharp hello.ks`, or use `Keyview.app`. Keysharp requests **Input Monitoring**, **Accessibility**, and **Screen Recording** permissions as features need them — grant them in System Settings → Privacy & Security.
- **Uninstall:** click **Uninstall Keysharp** in Keysharp's dashboard, double-click **Uninstall Keysharp** in the DMG, or run `keysharp-uninstall`. Both terminal prompts default to Yes, and the dialog defaults to **Uninstall and Delete Settings**. To keep settings, choose **Uninstall** in the dialog, answer no to deleting settings, or pass `--keep-settings` in the terminal. The .NET runtime and macOS privacy permissions are kept.
- **VS Code:** the compatibility shim is included automatically. Use `/Applications/Keysharp.app/Contents/MacOS/Keysharp.exe` as the interpreter path, or `/Users/YOUR_USERNAME/Applications/Keysharp.app/Contents/MacOS/Keysharp.exe` for a per-user installation.
- **GUI editing shortcuts:** GUIs are automatically given a minimal macOS menu bar (an App menu plus the standard Edit menu), so ⌘C/⌘V/⌘X/⌘A/⌘Z work in their text controls. Add the `-AppMenu` option (e.g. `MyGui := Gui("-AppMenu")`) to opt out; it has no effect on Windows/Linux.

> thqby's VS Code extension targets AutoHotkey on Windows: editing and running scripts work cross-platform, and debugging works through [vscode-autohotkey-debug](docs/reference.md#debugging-scripts), but the extension's own help and compiler integration do not. See the [full setup guide](docs/reference.md) for portable runs, permissions, and platform details.

## Platform Compatibility

`Full` means the feature is generally usable; `Partial` means known gaps remain; `Unverified` means the backend is implemented but has not been verified on hardware. See the [full capability matrix](docs/capabilities.md) and [per-platform details](docs/reference.md).

| Capability | Windows | Linux | macOS |
|---|---|---|---|
| Parser and script execution | Full | Full | Full |
| File and directory operations | Full | Partial | Partial |
| Hotkeys, hotstrings, and input | Full | Partial | Partial |
| GUI windows and window automation | Full | Partial | Partial |
| Screen capture and pixel functions | Full | Partial | Partial |
| Native function calls (`DllCall`) | Full | Full | Full |
| Registry APIs | Full | Unsupported | Unsupported |
| COM automation (`ComObject`) | Full | Partial (D-Bus) | Unverified (Apple Events) |

## Building From Source

Install the .NET 10 SDK and run `dotnet build Keysharp.sln -c Debug`. Linux and macOS
also need the sibling [Keysharp Eto fork](https://github.com/keysharp-org/Eto/tree/Keysharp).
See [building and packaging](docs/building.md) for the commands and prerequisites.

## Documentation

- [Detailed reference](docs/reference.md) — full setup, permissions, command-line switches, building from source, and AutoHotkey v2 differences
- [Capability matrix](docs/capabilities.md) — per-feature, per-platform status
- [Privacy policy](PRIVACY.md) — local data, scripts, and network services
- [AutoHotkey v2 docs](https://www.autohotkey.com/docs/v2/) — the language Keysharp implements

## Acknowledgements

Keysharp builds on work from IronAHK, AutoHotkey, Eto.Forms, Scintilla, NAudio, and many other open-source projects and community contributors. See the [full acknowledgements](docs/reference.md#code-acknowledgements).

## Contributing and Support

Please use the [issue tracker](https://github.com/keysharp-org/Keysharp/issues) for bug reports, compatibility gaps, and feature requests.
