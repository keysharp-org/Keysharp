# Keysharp Detailed Reference

This document contains detailed platform, implementation, and AutoHotkey v2 compatibility notes. For the concise project introduction and quick-start instructions, see the [main README](../README.md).

The compatibility target is AutoHotkey v2.1-alpha.39. `A_AhkVersion` reports this target; `A_KsVersion` identifies the Keysharp release.

Jump directly to:

- [Windows platform support](#windows-platform-support)
- [Windows setup](#installing-on-windows)
- [Linux platform support](#linux-platform-support)
- [Linux setup](#installing-on-linux)
- [macOS platform support](#macos-platform-support)
- [macOS setup](#installing-on-macos)
- [Cross-platform capability matrix](#cross-platform-capability-matrix)
- [AutoHotkey v2 differences](#differences)
- [Code acknowledgements](#code-acknowledgements)

## Prerequisites
* If the .NET 10 runtime is not installed on your machine, download it from the [.NET 10 download page](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).

## Windows Platform Support

Windows has the best feature implementation rate and very high AutoHotkey v2 compatibility. The largest differences are:
* Object destruction logic, which happens non-deterministically due to C# garbage collection
* GUI rendering, because WinForms is used as the backend. WinForms uses lazy initialization which means for example that GUIs render blank before they've been showed. Additionally WinForms has some differences concerning label rendering.

### Installing on Windows
* Download and run the Keysharp installer from the [Releases](https://github.com/keysharp-org/Keysharp/releases) page.
	+ The install path can be optionally added to the $PATH varible, so you can run it from the command line from anywhere.
		+ The path entry will be removed upon uninstall.
	+ It also registers Keysharp.exe as the default program to open `.ks` and `.cks` files. So after installing, double click any `.ks` source script or `.cks` compiled script to run it.
	+ On Windows, the installer adds a right-click "Compile" action for `.ahk` and `.ks` source scripts, which writes a `.cks` compiled script next to the source file.

### Portable run on Windows
* Download and unzip the zip file from the [Releases](https://github.com/keysharp-org/Keysharp/releases) page.
	+ CD to the unzipped folder.
	+ Run `.\Keysharp.exe yourfilename.ahk`

### Building from source on Windows
* Download the latest version of [Visual Studio 2026](https://visualstudio.microsoft.com/vs/community/) or VS Code.
	+ This should install the .NET 10 SDK. If it doesn't, you need to install it manually from the link above.
* Open Keysharp.sln
* Build all (building the installer is not necessary).
* CD to bin\release\net10.0-windows (or \debug\, depending whether using Debug or Release mode)
* Run `.\Keysharp.exe yourtestfile.ahk`

To build the release MSI installer and portable ZIP, run `Keysharp.Install\package-windows.ps1` from PowerShell. Packaging output is written to `dist\`. It is the only Windows packager: add `-Msix` to also build the Microsoft Store / sideload `.msix` (a second, self-contained publish plus the Windows SDK's `makeappx`/`makepri`, so it is off by default), and `-SkipMsi` to produce just the ZIP.

The MSI is built by `Keysharp.Install\windows\wix\Keysharp.Installer.wixproj` ([WiX v5](https://wixtoolset.org/)), whose toolset restores from NuGet — the .NET SDK is the only prerequisite. The project is deliberately not a member of `Keysharp.sln`, because it packages a staged directory that does not exist until the script has published and staged; build it through the script, or by hand with `-p:PayloadDir=<staged app folder>`.

| Switch | Effect |
|---|---|
| `-RuntimeIdentifier win-x64` \| `win-arm64` | Target architecture; defaults to the build machine's. Both produce an MSI and a ZIP. |
| `-SkipPublish` | Re-stage and repackage the existing publish output. |
| `-SkipMsi` | Produce only the portable ZIP. |

The MSI is per-machine and installs to `%ProgramFiles%\Keysharp`, so it requires administrator rights — WiX v5 has no supported way to build a package that can install either way. Without admin rights, use the portable ZIP and run `Keysharp.exe --install`, which registers the file associations, the context-menu verbs and the PATH entry for the current user only. It writes to `HKCU` and needs no elevation; `Keysharp.exe --uninstall` reverses it. Add `machine` to either command to force the machine-wide variant, which does require elevation.

PATH and shell integration are separate MSI features. The Customize page lets you deselect either, and an unattended install can do the same, for example `msiexec /i keysharp.msi /qn ADDLOCAL=Core` to install neither.

The MSI skips creating System Restore checkpoints to avoid long waits before the administrator prompt. Normal Windows Installer rollback on failure remains enabled. Installer logging is opt-in.

## Linux Platform Support
Linux support is in active development. The following table summarises what works and what requires user action.

| Platform / compositor | Without system components | Standalone system components add / enable | Notes |
|---|---|---|---|
| **X11** | Core runtime and script-owned GUI; global desktop features require the corresponding component | Full input hooks/synthesis, `BlockInput`, and reliable hotkeys/hotstrings via `keysharp-input`; authorized screen capture and window/clipboard grants via `keysharp-desktop` | X11 cannot technically enforce capture authorization, so the desktop broker is an awareness gate there |
| **Wayland – GNOME** | Core runtime; permission-scoped input and desktop operations are unavailable | `keysharp-desktop` supplies the Shell provider for window automation, Taskbar integration with the stock overview dash, and a per-user broker for authorized capture; `keysharp-input` supplies reliable input | Enabling a newly installed Shell extension may require logging out and back in |
| **Wayland – Cinnamon** | Core runtime; permission-scoped input and desktop operations are unavailable | `keysharp-desktop` supplies the Shell provider for push window events, window actions, area and window capture, mouse synthesis, and Taskbar badge/progress integration with the grouped-window-list; `keysharp-input` supplies reliable keyboard input | Area capture requires the compositor's stage capture API. A Cinnamon restart or logout may be needed after first provider installation |
| **Wayland – KWin / KDE Plasma** | Core runtime; permission-scoped input and desktop operations are unavailable | Window queries/control and authorized screen capture via the `keysharp-desktop` KWin provider; native Plasma Taskbar badge/progress integration; reliable input via `keysharp-input` | Window access follows the broker's permission, revocation, and audit path; `keysharp-desktop` also owns the KWin-restricted desktop entry |
| **Wayland – COSMIC** | Core runtime; permission-scoped input and desktop operations are unavailable | `keysharp-desktop` supplies authorized output and window capture with a whole-desktop portal fallback, plus window listing, active state, geometry, focus, close, minimize, maximize and restore; `keysharp-input` supplies input | Image/pixel search and window capture verified in a COSMIC 1.2.0 session at 150% scale. Hit-testing prefers the focused containing window; background stacking order is unavailable |
| **Wayland – other compositors**<br>Sway, Hyprland, Wayfire, labwc, etc. | Core runtime; permission-scoped input and desktop operations are unavailable | `keysharp-desktop` supplies whichever capture, window, clipboard, pointer and cursor operations the compositor advertises; `keysharp-input` supplies reliable input | wlroots protocols provide capture and basic window control. Hyprland IPC adds window geometry, PID, move/resize, restacking, hit-testing, window capture, transparency, always-on-top, WinKill, pushed window events, the work area, the active keyboard layout, cursor query and absolute motion; its minimize parks a window on the `special:minimized` workspace. The broker starts with the user manager, so Hyprland needs no UWSM |

### Installing on Linux

Keysharp runs on its own. Two standalone system components, [`keysharp-input`](https://github.com/keysharp-org/keysharp-input) and [`keysharp-desktop`](https://github.com/keysharp-org/keysharp-desktop), add the privileged input and desktop features listed in the table above; see [System components](#system-components).

On NixOS, use the [NixOS guide](linux-nixos.md). For COSMIC-specific setup and limitations, see [Keysharp on COSMIC](linux-cosmic.md). On Arch-based systems Keysharp is also available as an [AUR package](https://aur.archlinux.org/packages/keysharp-git).

#### All three projects at once

On Ubuntu 24.04 (noble), Ubuntu 26.04 (resolute), and derivatives using those bases
(including Pop!_OS 24.04), prefer the [Launchpad PPA](https://launchpad.net/~descolada/+archive/ubuntu/keysharp):

```sh
sudo apt install software-properties-common
sudo add-apt-repository ppa:descolada/keysharp
sudo apt update
sudo apt install keysharp
```

Apt installs the recommended components and keeps PPA packages updated.
Debian and Ubuntu 22.04-based distributions, including Pop!_OS 22.04, use the
release installer. See
[Linux installation](install-linux.md#install-from-the-ubuntu-ppa) for base requirements,
portable migration and package availability checks.

`keysharp-linux-setup.sh` on the [Releases](https://github.com/keysharp-org/Keysharp/releases) page resolves and installs all three system-wide. Installation requires root; the diagnosis and dry-run modes do not. Download it, then run it:

```sh
sudo sh ./keysharp-linux-setup.sh
```

It carries no payload. Each project is downloaded from its own latest release, verified against that release's `SHA256SUMS`, and installed by that project's own installer. On a dpkg host it fetches the three `.deb` files and installs them in one apt transaction, so Keysharp's recommendations resolve; elsewhere it installs the three tarballs, components first. A component already installed at a compatible client ABI is skipped, so a rerun installs only what is missing.

`--dry-run` reports the plan without downloading. `--skip-input` and `--skip-desktop` leave a component out. `--keysharp-version`, `--input-version` and `--desktop-version` pin a version instead of taking the latest; there is no cross-project version lock, because the client ABI is what decides compatibility.

Keysharp recommends the virtual packages `keysharp-input-client-abi-1` (version 1.2 or newer) and `keysharp-desktop-client-abi-1` (version 1.0 or newer), whose version is 1 followed by the client ABI minor. An input component with an older ABI 1.x minor remains usable but cannot send to console targets with `ControlSendText`. Any installed alternative that provides the same client ABI is left in place. Product versions select release artifacts; the client ABI decides compatibility. Keysharp still runs when either component is absent, but its corresponding privileged features are unavailable.

The `.deb` recommends WebKitGTK (`libwebkit2gtk-4.1-0 | libwebkit2gtk-4.0-37`) for `Gui.WebView`, so a normal `apt install` brings the version available for the distribution. The tarball and `keysharp-linux-setup.sh` do not install WebKitGTK; install the available package separately if a script uses `WebView`.

`FileRecycle()` invokes the system `gio` tool. `FileRecycleEmpty()` without a drive also requires the GVfs trash backend and a session D-Bus connection. These are optional feature prerequisites, installed separately when a script uses these functions: `libglib2.0-bin` provides `gio` on Debian/Ubuntu, and `gvfs` provides the trash backend.

#### Keysharp on its own

The Keysharp `.deb` and tarball contain Keysharp alone; apt also installs available
recommended components unless recommendations are disabled. From the tarball:

```sh
sudo bash ./install.sh
```

The installer:

* Installs the Linux runtime dependencies, and the .NET 10 runtime if your distribution provides it. If it does not, install it manually using [these instructions](https://learn.microsoft.com/en-us/dotnet/core/install/linux).
* Registers Keysharp as the default program for `.ks` and `.cks` files, so double-clicking a script runs it.
* Creates a `/usr/local/bin/keysharp` symlink so you can run Keysharp from anywhere.
* Installs nothing but Keysharp. Use `keysharp-linux-setup.sh` to add the components, or each component's own installer.

Run `install.sh` without `sudo` to install under `$HOME/.local` instead. Keysharp still uses any system component already present.

For Arch/AUR and other distribution packages, see the
[package staging instructions](building.md#create-release-packages).

#### Verifying the installation

```sh
keysharp-input probe
keysharp-desktop probe
```

Each command reports service readiness and available operations. The session service enables the GNOME or Cinnamon extension once per user and desktop, preserving later manual disables. For repair, run `keysharp-desktop enable-extension` as your graphical user and log out and back in if requested.

#### Uninstalling

For the `.deb`, run `sudo apt remove keysharp`. This does not remove either component in the same transaction. Components apt installed as a recommendation are marked automatic, so a later `sudo apt autoremove` can remove one only when Keysharp and every other package have stopped recommending or depending on its ABI. Components installed manually keep their manual state. Permission grants remain under `/var/lib/keysharp-permissions/v1`.

For archive installations, see [Linux uninstallation](install-linux.md#uninstall).

The tarball's uninstaller removes only Keysharp. It always leaves both components installed, because other applications may use them, and it never deletes permission grants. Remove a component separately only after establishing that nothing else needs it:

```sh
sudo /usr/local/share/doc/keysharp-input/uninstall.sh
sudo /usr/local/share/doc/keysharp-desktop/uninstall.sh
```

#### Installation channels

The `.deb` application under `/usr` and the root tarball application under `/usr/local` are alternative system-wide channels, not layers. A fresh installation refuses to cross channels, so uninstall the current system-wide application before switching. This does not apply to running the extracted application in place, or to a non-root installation under `$HOME/.local`.

The same rule applies to the components: a component `.deb` refuses to unpack over a tarball-installed component under `/usr/local`, whose unit files would otherwise shadow the package's. Run that component's portable uninstaller first.

`keysharp-linux-setup.sh` installs each project's verified release package directly and does not add an apt repository. On supported Ubuntu bases, use the PPA described above for updates through apt.

#### System components

`keysharp-input` provides global input hooks, synthesis, `BlockInput`, idle and device-state queries, reliable hotkeys and hotstrings, and text delivery to local virtual consoles. `keysharp-desktop` provides authorized capture, window and clipboard integration, including KWin, GNOME, and Cinnamon providers.

On X11 and Wayland, foreign-window queries/control, capture, global cursor queries, and brokered clipboard access go through those component libraries. X11 display topology, keyboard layout, modifier state, and lock state also come from keysharp-desktop. Wayland foreign windows receive positive process-local synthetic handles, which remain stable while the window is observed and work with `ahk_id` like native handles. Keysharp keeps script-owned GUI and local GUI events in GTK/Eto. Linux supports enabling and disabling those script-owned windows, but neither X11 nor Wayland has a faithful equivalent of Win32 `EnableWindow` for another application's window, so `WinSetEnabled()` raises `UnsupportedError` for a foreign target. KWin Wayland can raise and lower foreign windows, but does not expose foreign title mutation or a way to ask the client to redraw. Overlay presentation prefers a layer-shell surface when available, then a GNOME/Cinnamon shell actor for click-through overlays, and otherwise an Eto window. Desktop operations use the same permission scopes on both session types; X11 authorization is an application consent boundary because the X server still accepts direct calls from other same-session applications.

On Wayland, `WinHide()` and `WinShow()` require compositor support for changing foreign-window visibility without substituting minimization or restoration. On Linux, `WinHide()`, `WinShow()`, `WinMoveTop()` and `WinMoveBottom()` raise `UnsupportedError` when the operation is unavailable for the target window. Failures reported by the desktop service, including timeouts, raise `OSError`. Script-owned GUI windows use the toolkit's visibility controls.

`PixelGetColor()`, `PixelSearch()`, `ImageSearch()` and the screen capture factories of `Image` require the `ScreenCapture` grant and a backend which can supply the requested screen area. Cinnamon Wayland captures the visible composited stage in memory. It uses one pixel scale across the captured area, including areas spanning monitors with different scales; monitor gaps and portions outside the outputs are transparent padding. A rectangle wholly outside the outputs fails. Window capture reads the window's own actor and can include transparency, so its pixels can differ from the visible screen.

[Linux native integration](linux-native-integration.md) describes the API split, permission identities, and platform limits.

Both are independently versioned MIT-licensed projects with their own installation and removal lifecycle. Applications call their stable C libraries, `libkeysharp-input.so.1` and `libkeysharp-desktop.so.1`; Keysharp requires client ABI 1.x for both helpers, with desktop protocol 3. The libraries hide the private service protocol. Both helpers pin the same `keysharp-permissions` source submodule, so the grant-store contract has one implementation without adding a third runtime package.

System installations authenticate the connecting process and share permanent grants keyed by user, executable identity, and capability scope. A new scope opens a polkit prompt; a denial or cancelled prompt is not stored. The prompt needs a polkit authentication agent in the user's graphical session. A foreground process with a controlling terminal can instead authenticate through a temporary `pkttyagent` fallback, so input grants need no display; see [permission prompts](install-linux.md#permission-prompts). A user installation of keysharp-desktop uses an Allow Always/Deny dialog and a separate private grant store; it cannot grant access to the system input service. Cursor position, display topology, keyboard layout, idle time, modifier state, and lock-toggle state are ungated. A script or DLL run by an interpreter shares that interpreter executable’s identity; scripts are not separately authenticated. Protected installed executable paths retain grants across upgrades, while changed user-writable executables require renewed authorization. Grants remain until revoked:

```sh
keysharp-input permissions list
keysharp-input permissions revoke --hash <hash> input-monitoring
keysharp-desktop permissions list
keysharp-desktop permissions revoke --hash <hash> screen-capture
```

The capability names match those used by `#Requires capability` and `RequestCapabilities`. The two components share the same versioned grant store, so a scope granted through one is visible to the other when applicable.

#### VS Code extension

For thqby's **AutoHotkey v2 Language Support** VS Code extension, you can create an `AutoHotkey.exe` compatibility symlink:
```sh
mkdir -p ~/.local/bin
ln -sf "$(command -v keysharp)" ~/.local/bin/AutoHotkey.exe
```
Then use `/home/YOUR_USERNAME/.local/bin/AutoHotkey.exe` as the interpreter path in the extension. The extension is designed for AutoHotkey on Windows, so static language features and running scripts are the most compatible features; Windows-specific debugging, help, and compiler integration will not work.

### Building from source on Linux
* Install the .NET 10 SDK (not just the runtime) as described in "Installing on Linux"
* In the same parent folder as keysharp, clone the Keysharp branch of [the Keysharp fork of Eto](https://github.com/keysharp-org/Eto/tree/Keysharp); if keysharp is at `foo/keysharp`, clone Eto to `foo/Eto` by running `git clone -b Keysharp https://github.com/keysharp-org/Eto.git` from within `foo`.
* Run `Keysharp.Install/package-linux.sh`. It packages Keysharp alone; the two components are built and released from their own repositories.
* The unpacked tree is placed in `dist/staging/linux-x64/keysharp-linux-x64`, and the installable tarball is `dist/keysharp-linux-x64.tar.gz`. If `dpkg-dev` is installed, a Debian package such as `dist/keysharp_<version>_amd64.deb` is also created.
* The staged folder and tarball are portable, so both source repositories can be safely deleted after packaging.
* **Alternatively**, on arch-based systems keysharp is provided as an [AUR package](https://aur.archlinux.org/packages/keysharp-git)

## macOS Platform Support
macOS support is in active development. The following table summarises what works and what requires user action.

| Feature | Status | Notes |
|---|---|---|
| Script execution | Working | Parser, compiler, and runtime are functional |
| Hotkeys / Hotstrings | Working | The suppression-capable hook requires **Input Monitoring** and **Accessibility** on first use. #/Win maps to the Command key, !/Alt maps to the Option key. Volume, media, brightness and keyboard-backlight hotkeys are implemented but unverified on hardware |
| Keyboard & mouse send | Working | Requires **Accessibility** permission on first use. Volume, media, brightness and keyboard-backlight keys are implemented but unverified on hardware; `Media_Stop` sending is unsupported |
| Global keyboard/mouse hooks | Working | Requires **Input Monitoring** and **Accessibility** because the hook can suppress events |
| Cursor confinement | Partial | `ClipCursor` suppresses out-of-bounds movement; requires **Input Monitoring** and **Accessibility** permissions |
| GUI windows | Working | Eto.Forms backend; some controls differ from Windows |
| Screen capture / pixel functions | Working | Requires **Screen Recording** permission on first use |
| Monitor brightness / DDC-CI | Partial | Built-in panel (and Apple's own displays) via DisplayServices; other external monitors over DDC/CI. No permission needed. Apple Silicon only — the Intel path is implemented but untested, and some USB-C hubs and docks do not carry the DDC channel. `Monitor.GetVCP()`/`SetVCP()` work on external monitors only, as a built-in panel has no DDC/CI connection |
| Window management | Partial | Accessibility API; foreign-app control requires permission |
| Registry APIs | Not supported | Windows-only |
| COM APIs | Unverified | `ComObject` and friends are backed by Apple Events, not COM. Implemented but not yet exercised on macOS hardware. Requires **Automation** permission per controlled application. See [ComObject off Windows](#comobject-off-windows) |

On macOS, PC-key names follow the platform's physical-key mappings: `PrintScreen` → `F13`, `ScrollLock` → `F14`, `Pause` → `F15`, `Insert`/`Ins` → `Help`, and `NumLock` → `NumpadClear`. In particular, `NumLock` sends keypad Clear and does not toggle a lock.

Permissions are requested automatically when first needed, or up front with `#Requires capability` (see [Additions and Improvements](#additions-and-improvements) below). Grant them in **System Settings → Privacy & Security**.

On macOS, every top-level window uses its window-server ID (`CGWindowID`) as its Keysharp handle. `Gui.Hwnd`, `WinActive()`, `WinExist()`, `WinGetID()`, `WinGetList()`, point queries, and `WinEvent` callbacks agree on that ID. Own GUI IDs are validated against CoreGraphics at creation and remain unchanged through hiding, showing, minimizing, and restoring. `Gui.Hwnd` is not an `NSWindow` pointer; native AppKit access goes through the backing form returned by `Gui.ToClr()`.

Client-area coordinates on macOS are exact for script-owned GUIs. For foreign windows, Client equals Window: coordinate conversion uses the outer frame origin, and `WinGetClientPos()` returns the outer frame rectangle. This provides consistent behavior across `CoordMode`, `CoordWindow`, and window queries; positions include any title bar and frame borders.

For foreign windows on macOS, `WinHide()`/`WinShow()` hide/unhide the owning application. `WinMaximize()` uses fullscreen; minimizing leaves fullscreen, and the same script's `WinRestore()` or `WinActivate()` restores it. `WinMinimize()` and `WinRestore()` wait for AppKit's animation. After `SetWinDelay(-1)` minimizing or restoring a window that is not fullscreen is only requested: a further `WinMinimize()` or `WinRestore()` builds on the pending one, and other actions on that application's windows wait for the animation. While an application is animating or does not answer, `WinGetMinMax()` reports the state last seen. Foreign title changes require writable `AXTitle`. Foreign level, opacity, enabled state, frame style, lowering and redraw are unsupported.

### Installing on macOS

macOS 15 or later is required. Separate `osx-arm64` assets for Apple Silicon and `osx-x64` assets for Intel Macs are available on the [Releases](https://github.com/keysharp-org/Keysharp/releases) page.

#### DMG and PKG — Apple Installer

Open the DMG and double-click **Install Keysharp**, or open the standalone `.pkg`; both run the same installer. Apple's Installer lets you install `Keysharp.app` and `Keyview.app` for all users in `/Applications`, which needs an administrator password, or only for yourself in `~/Applications`, which does not. An all-users installation can also be run from Terminal:
```sh
sudo installer -pkg Keysharp-osx-<architecture>.pkg -target /
```

If the .NET 10 runtime is missing, the installer downloads it, which needs an internet connection. An all-users installation uses `/usr/local/share/dotnet` (its `x64` subfolder for the x64 package on Apple Silicon). A per-user installation cannot write there, so it uses `~/.dotnet` (`~/.dotnet/x64` for the x64 package), which the apps look for before the global location.

Under **Customize** you can choose:

- **Terminal commands** (selected by default): `keysharp`, `keyview` and `keysharp-uninstall` in `/usr/local/bin`, or in `~/.local/bin` for a per-user installation. The installer adds `~/.local/bin` to your login shell's `PATH` with a line marked `# Added by Keysharp`; open a new Terminal window to use the commands.
- **VS Code AutoHotkey v2 support**: `~/.local/bin/AutoHotkey.exe`, which runs the installed Keysharp.
- **Open Keysharp when done** (selected by default): opens the dashboard.

Installing prepares the .NET runtime before stopping Keysharp scripts and Keyview running from the chosen destination and replacing the apps. A runtime download failure leaves the existing apps in place. To update, or to add an option later, run a newer installer and choose the same destination.

#### Gatekeeper

A local self-signed, ad-hoc-signed, or unsigned build is not notarized, so macOS may block it. After trying to open the installer, use **System Settings → Privacy & Security → Open Anyway**, following [Apple's instructions](https://support.apple.com/en-us/102445). For a trusted download whose quarantine flag prevents opening, clear it before mounting the DMG:

```sh
xattr -dr com.apple.quarantine ~/Downloads/Keysharp-osx-*.dmg
```

The same command can be used with the downloaded `.pkg` path. If installed apps are blocked for the same reason:

```sh
xattr -dr com.apple.quarantine /Applications/Keysharp.app
xattr -dr com.apple.quarantine /Applications/Keyview.app
```

For a per-user installation, use `"$HOME/Applications"` in place of `/Applications`.

The equivalent manual setup for the all-users terminal commands is:
```sh
sudo ln -sf /Applications/Keysharp.app/Contents/MacOS/Keysharp /usr/local/bin/keysharp
sudo ln -sf /Applications/Keyview.app/Contents/MacOS/Keyview /usr/local/bin/keyview
```

Without terminal commands, use `Keyview.app` to write and run scripts. Keyview finds the sibling `Keysharp` binary automatically. The app bundles can also run from any folder without the installer when a .NET 10 runtime is installed globally or supplied through `DOTNET_ROOT`.

For thqby's **AutoHotkey v2 Language Support** VS Code extension, select **VS Code AutoHotkey v2 support** under **Customize** in Apple's Installer. It creates `~/.local/bin/AutoHotkey.exe`; then use `/Users/YOUR_USERNAME/.local/bin/AutoHotkey.exe` as the interpreter path in the extension.

The extension is designed for AutoHotkey on Windows, so static language features and running scripts are the most compatible features; Windows-specific debugging, help, and compiler integration will not work.

#### macOS permissions

On first use, macOS will ask for several permissions:

| Permission | Required for |
|---|---|
| **Input Monitoring** | Hotkeys, hotstrings, and reading keyboard/mouse input |
| **Accessibility** | `WindowMonitoring`, `WindowControl`, input synthesis, and suppression-capable global hooks |
| **Screen Recording** | `ScreenCapture`; also `WindowMonitoring`, because macOS omits foreign window titles from the current window-inventory API without this grant |

Grant each permission in **System Settings → Privacy & Security** when prompted. Keysharp will wait up to 60 seconds for each permission to be granted before continuing, but usually the script will have to be restarted after granting or revoking capabilities. You can also request permissions explicitly at the top of a script:
```ahk
#Requires capability InputMonitoring, ScreenCapture
```

#### Uninstalling

Click **Uninstall Keysharp** in Keysharp's dashboard, double-click **Uninstall Keysharp** on the DMG, or run `keysharp-uninstall`. The dashboard and installed terminal command remove the installation they belong to, in `/Applications` or `~/Applications`; the copy on the DMG removes every installation it finds. Use `--scope system` or `--scope user` to select an installation explicitly. Removing the all-users installation asks for an administrator password.

The uninstaller unregisters the removed apps from Launch Services and stops running Keysharp scripts and Keyview before removing the apps, the terminal commands, the VS Code shim and `PATH` line the installer added, and the package receipts. It also cleans up leftover installer-created commands after apps were removed by hand, even when their package receipts are gone.

Both terminal prompts default to Yes, and the dialog defaults to **Uninstall and Delete Settings**, which also removes your settings, preferences and caches. To keep them, choose **Uninstall** in the dialog, answer no to deleting settings, or pass `--keep-settings`. Noninteractive terminal invocations proceed without requiring `--yes`. The .NET runtime is kept.

```sh
keysharp-uninstall                     # prompts default to Yes
keysharp-uninstall --scope user        # only ~/Applications
keysharp-uninstall --yes               # remove apps and settings without prompting
keysharp-uninstall --keep-settings     # remove apps and keep settings
```

If you removed the apps by hand instead and `.ks`/`.ahk` files still open in Keysharp, the apps are most likely still sitting in the Trash — empty it, since Launch Services can launch apps from there even though Spotlight does not index it.

The uninstaller leaves macOS permission grants untouched. To revoke them, open **System Settings → Privacy & Security**, select each category, and remove any Keysharp or Keyview entries.

If you reinstall a different build (e.g. switching between a locally-built, ad-hoc-signed, and notarized version) and permissions seem stuck — toggles that won't stay on, or the app not appearing/disappearing from a permission list — the old TCC grant may be tied to the previous code signature. Reset *every* permission category for Keysharp/Keyview with `tccutil`:
```sh
tccutil reset All org.keysharp.keysharp
tccutil reset All org.keysharp.keyview
```
`All` clears every TCC entry for that bundle ID (Accessibility, Input Monitoring, Screen Recording, and any others macOS may have recorded), for all versions of the app sharing that bundle ID. macOS will prompt again next time each permission is needed.

### Building from source on macOS

* Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0).
* Install Xcode Command Line Tools (`xcode-select --install`) for Apple's packaging tools.
* In the same parent folder as `keysharp`, clone the Keysharp branch of [the Keysharp fork of Eto](https://github.com/keysharp-org/Eto/tree/Keysharp). If `keysharp` is at `foo/keysharp`, clone Eto to `foo/Eto`:
  ```sh
  git clone -b Keysharp https://github.com/keysharp-org/Eto.git
  ```
* Run the packaging script to produce a release DMG and PKG:
  ```sh
  bash ./Keysharp.Install/package-macos.sh
  ```
  The script selects `osx-arm64` or `osx-x64` from the host architecture. Set `RID` explicitly to cross-publish, for example `RID=osx-x64 bash ./Keysharp.Install/package-macos.sh`. Output is written to `dist/`:
  - `Keysharp-<rid>.dmg` — the installer package and an uninstaller
  - `Keysharp-<rid>.pkg` — the same payload through Apple's Installer
* For a quick debug run without packaging, build and run directly:
  ```sh
  dotnet build Keyview/Keyview.csproj -c Debug
  open bin/Debug/net10.0/<rid>/Keyview.app
  ```
* No Apple developer account is needed for local packaging. The script reuses a local `Keysharp` signing identity when available; `Keysharp.Install/macos/create-signing-cert.sh` creates one. `ADHOC_SIGN=true bash ./Keysharp.Install/package-macos.sh` explicitly requests ad-hoc signing, and `SKIP_SIGN=true` skips signing. These modes do not notarize the apps. See [building and packaging](building.md) for the Developer ID and notarization requirements and current limitations.

### GUI menus and editing shortcuts

Unlike Windows, macOS drives the standard text-editing shortcuts — Copy (⌘C), Cut (⌘X), Paste (⌘V), Select All (⌘A), Undo/Redo (⌘Z / ⇧⌘Z) — through the application's **Edit menu** rather than the text control itself. A window with no menu therefore has none of those shortcuts in its text fields.

To keep scripts working unchanged, Keysharp automatically gives each GUI (and its dialogs) a minimal macOS menu bar — an App menu (with Quit) and the standard Edit menu — so these shortcuts work out of the box. The File, Window, and View menus that macOS apps usually add are omitted, since they aren't useful for most script GUIs. A GUI that defines its own menu via `Gui.MenuBar` still gets the Edit menu merged in, positioned ahead of the script's own menus, and the merge is preserved when the script changes its menu at runtime.

On every platform, a GUI's client area begins below its menu bar. `Gui.Show` width and height and `Gui.GetClientPos` describe that area, and control `Add`/`Move`/`GetPos` coordinates, `ContextMenu` and `DropFiles` event coordinates and `CoordMode "Client"` share its origin; `Gui.GetPos` and `Gui.Move` describe the outer window.

Use the **`-AppMenu`** GUI option to opt out for a given window — for example a borderless or kiosk-style GUI that should contribute no menu bar:

```ahk
MyGui := Gui("-AppMenu")   ; no App/Edit menus; editing shortcuts will not work
```

`+AppMenu` (the default) restores it. The option has no effect on Windows (which has no application-level menu) and on Linux (whose toolkit handles editing shortcuts without one).

## Cross-Platform Capability Matrix

This is a concise view of which AutoHotkey 2.1 features Keysharp implements. For full details and current notes, see [capabilities.md](capabilities.md).

<!-- CAPABILITIES_OVERVIEW:START -->
Status legend:
- 🟢 Full: Implemented and generally usable
- 🟡 Partial: Implemented with known limitations or gaps
- 🟠 Planned: Not implemented yet, but intended
- 🔴 Unsupported: Not supported
- ⚪ Unknown: Not yet verified
- `Partial*` on non-Windows `Control*()` functions means script-owned Keysharp controls are supported, but controls in foreign applications are not. On Linux, `ControlSendText()` also supports local text-console targets.

| Capability | Windows | Linux (X11) | Linux (Wayland) | macOS | Notes |
|---|---|---|---|---|---|
| Parser and runtime execution | 🟢 Full | 🟢 Full | 🟢 Full | 🟢 Full | Script execution is provided by Keysharp.Core. Source parsing is an optional Roslyn-free component; lowering and C# compilation are supplied by the optional compiler component. |
| Directives and preprocessing | 🟢 Full | 🟢 Full | 🟢 Full | 🟢 Full | OS-specific directives supported via compile constants. |
| File and directory operations | 🟢 Full | 🟢 Full | 🟢 Full | 🟡 Partial | macOS recycle/trash and privacy-scoped file access still evolving. |
| Keyboard/Mouse send (synthetic input) | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | Requires platform permissions on macOS. |
| Global keyboard hooks | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | Linux uses evdev/uinput, macOS uses CGEventTap. |
| Global mouse hooks | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | Suppression/injection semantics differ by platform. |
| Hotkeys/Hotstrings | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | Linux and macOS use a suppression-capable global hook, which requires InputMonitoring and InputControl. Hotkey names accept trailing spaces and tabs before :: and in Hotkey KeyName, including Up hotkeys and custom combinations. Up must be a complete suffix; Upx and Up extra are invalid. |
| Script-owned window management | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | Creating and driving the script's own GUI windows. Built on WinForms (Windows) and Eto (Linux/macOS); the object model, events, controls, menus, ListView and TreeView all behave the same. Remaining differences: the ActiveX and Custom control types are Win32-only, ListView supports only the Report view off Windows, raw Win32 style options are ignored, the WebView control renders with whichever browser engine the platform provides, per-monitor DPI re-layout is Windows-only, and a client cannot position its own window on Wayland without a compositor backend. |
| Foreign window management (non-Keysharp apps) | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | On Linux, Control* functions are not supported for foreign apps; use the included AtSpi library for cross-process control interaction. COSMIC supplies native listing, active state, geometry, focus, close, minimize, maximize and restore, plus native window events when advertised by keysharp-desktop, with polling fallback. wlroots compositors can supply listing, active/state facts and the same actions except geometry. Hyprland adds geometry, PID, move/resize, WinMoveTop/WinMoveBottom, hit-testing, window capture, transparency, WinKill and pushed window events through its IPC; a floating window stays above tiled ones, so WinMoveBottom cannot place it beneath them. On other wlroots compositors coordinate hit-testing remains limited without stacking order, and general move/resize is unavailable. macOS currently relies on Accessibility APIs with permission requirements. |
| Tray icon and menu | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | Linux requires a StatusNotifier/AppIndicator host and exposes no activation events. COSMIC 1.2.0 leaves its host-owned tray menu open after an item callback; click the tray icon again to dismiss it. Eto activation cannot cancel menu opening; macOS activation is unverified. |
| Screen capture and pixel/image functions | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | Pixel/image search and screen capture depend on platform-specific backends. On Linux, keysharp-desktop provides authorized X11, Wayland compositor, and portal capture. |
| Clipboard | 🟢 Full | 🟢 Full | 🟢 Full | 🟢 Full | Text, image, URI, custom MIME, wait, and change-notification operations use the native platform clipboard backends. See ClipboardAll() for the Wayland multi-format restore limitation. |
| Sound APIs | 🟢 Full | 🟡 Partial | 🟡 Partial | 🟡 Partial | SoundGetName, SoundGetVolume, SoundGetMute, SoundSetVolume and SoundSetMute support input and output devices on every platform. Component selection and SoundGetInterface are Windows-only. The Keysharp-only Ks.Audio class adds polyphonic playback, exact device selection, per-application sessions and recording alongside them. |
| Registry APIs | 🟢 Full | 🔴 Unsupported | 🔴 Unsupported | 🔴 Unsupported | Windows Registry APIs are Windows-only. |
| COM APIs | 🟢 Full | 🟡 Partial | 🟡 Partial | ⚪ Unknown | Windows uses COM; Linux uses D-Bus and macOS Apple Events, with different targets and members. macOS automation remains unverified on hardware. IUnknown object identity and lifetime are supported on every platform independently of these automation backends. |
<!-- CAPABILITIES_OVERVIEW:END -->

## Overview

Keysharp is a fork and improvement of the abandoned IronAHK project, which itself was a C# re-write of the C++ AutoHotkey project.

Keysharp runs on Windows, Linux, and macOS. Windows currently has the broadest compatibility, while Linux and macOS support continue to improve.

This project is in the alpha testing stage and is not yet recommended for production systems.

Some general notes about Keysharp's implementation of the [AutoHotkey v2 specification](https://www.autohotkey.com/docs/v2/):

* Identifier names use .NET's ordinal case-insensitive comparison, including Unicode case pairs: `õ` and `Õ`, or `σ` and `ς`, name the same variable. This rule also applies to functions, classes, properties, methods, modules and imported aliases. AutoHotkey folds only ASCII letters in identifiers. Language keywords and directive names remain ASCII case-insensitive. Named arguments retain their separate case-insensitive matching rules.
* `Struct` instances cannot own properties: `DefineProp`, `ObjGetCapacity`, `ObjSetCapacity`, `ObjHasOwnProp`, `ObjOwnPropCount` and `ObjOwnProps` raise `TypeError` for one. A struct's members are defined on its prototype.
* Indexing an unset result from a parameterless property getter, for retrieval or assignment, raises `UnsetError` with `No value was returned.` and the property name in `Extra`, including in a `??` expression.
* An unset final getter or indexed result can use `??` or `IsSet`; an absent indexed property still raises `PropertyError`. Callable-object property accessors honor `MinParams`, `MaxParams` and `IsVariadic`, including forwarding indices to a parameterless getter's result.
* A structured array class used as a `DllCall` parameter type passes the array's storage address regardless of its size. A structured array return type raises `ValueError`.
* Outside Windows x64, by-value structs in `DllCall`/`CallbackCreate` must be 1, 2, 4 or 8 bytes, naturally aligned and not entirely floating-point. Zero-size fields are ignored; unsupported layouts raise `ValueError`.
* Invalid layouts report size 0 through `ObjGetDataSize`; construction/views raise `TypeError` and native signatures raise `ValueError`. Use `ObjGetDataSize` for prototypes; `Prototype.Size` raises `TypeError` without closing the layout.
* Structured-array subclasses preserve element stride when adding fields. For `Class(Int32[2])` with an added `Int32` field, AutoHotkey v2.1-alpha.39 loses writes to element 2; Keysharp preserves its offset of 4 bytes.
* The operation of Keysharp is different than AutoHotkey. While AutoHotkey is an interpreted scripting language, Keysharp actually creates a compiled .NET executable and runs it.

* The process for reading and running a script is:
	+ Keysharp.exe discovers the optional scripting components below `components/scripting`.
	+ The Roslyn-free parser component parses the script and generates a Document Object Model (DOM) tree.
	+ The compiler component lowers the DOM to C# and compiles it with Roslyn.
	+ The C# program code is compiled into an in-memory executable.
	+ The executable is ran in memory as a new process.
	+ Optionally transpile the script to a C# project that builds and runs with the .NET SDK, with the `--transpile` option or Keyview's Transpile to a C# project action, without running the script. See `--transpile` below.
	+ Keyview shows each compiled unit's C# and labels unit boundaries. Its default view leaves out the location stamps the compiler adds before each statement for `Error.Stack` and the `global::` that roots framework names; Full code includes them.
	+ Optionally compile the script to one standalone executable file with the `--compile:exe` option, without running it.

* Keysharp supports `.ahk` and `.ks` source files and `.cks` compiled scripts. Installers associate supported files with Keysharp and provide an editing action through Keyview where supported.

* Keyview is the graphical script editor included with Keysharp. It shows generated C# and validation feedback while editing, and supports opening, saving, running, and compiling source files.
	+ It gives real-time feedback so you can see immediately when you have a syntax error.
	+ It is recommended that you use this to write code.
	+ The features are very primitive at the moment, and help improving it would be greatly appreciated.

Despite our best efforts to remain compatible with the AutoHotkey v2 spec, there are differences. Some of these differences are a reduction in functionality, and others are an increase. There are also slight syntax changes.

## ComObject off Windows

`ComObject` keeps its name on every platform, the way `DllCall` does, because the late-bound automation model carries over even though the machinery underneath does not. On Linux it drives **D-Bus**; on macOS it drives **Apple Events**. The concepts line up closely enough to share one surface:

| COM (Windows) | D-Bus (Linux) | Apple Events (macOS) |
|---|---|---|
| type library | introspection XML | sdef scripting dictionary |
| object | service plus object path | application plus object specifier |
| method call | method call | command event |
| property get/put | `Properties.Get`/`Set` | get/set events |
| collections | child object nodes | elements (`every`, by index, name or id) |
| running object table | bus name ownership | running application |
| `CoCreateInstance` | service activation | launching the application |
| connection point events | signals | distributed notifications |
| `VARIANT` | signature strings | four-character descriptor types |

The syntax is the same on every platform; the targets are not. The target string and every member name differ per platform and per application, so a script that runs on more than one branches.

```ahk
; Linux — a D-Bus service; "system:" selects the system bus
nm := ComObject("system:org.freedesktop.NetworkManager")

; macOS — an application, by bundle id, name, path, or "pid:1234"
finder := ComObject("com.apple.Finder")
MsgBox finder.Windows[1].Name
```

Common to both backends:

* `ComObject()` starts the service or application if it is not running; `ComObjActive()` and `ComObjGet()` attach only, and throw otherwise. Neither platform has monikers, so `ComObjGet` is an alias of `ComObjActive`.
* `ComObjQuery()` narrows which face of the object is used: a D-Bus interface on Linux, a scripting suite on macOS. Passing it up front as `ComObject`'s second argument does the same thing.
* `ComValue()` uses a D-Bus signature on Linux or a four-character descriptor on macOS, while also accepting compatible `VT_` constants. `VarType` preserves either notation and is assignable.
* `ComCall()`, `ComObjValue()`, `ComObjFlags()`, `ComObjFromPtr()` and `ComObjArray()` throw an error: D-Bus and Apple Events supply no native COM interfaces or VARIANTs.

### macOS specifics

An Apple Events object is a **query, not a handle**: `window 1 of application "Finder"` is resolved by the target application each time it is used, so a stale object fails when it is used rather than when it is created. Narrowing a collection therefore costs nothing until the value is read.

Parameters follow the Apple Events model, which is the reverse of the D-Bus one: the first unnamed argument is the *direct parameter*, and every other value must be **named**.

```ahk
finder := ComObject("com.apple.Finder")
finder.Windows[1].Close(Saving: "no")        ; the receiver is the direct parameter
doc := finder.Make(New: "document")           ; named parameters carry the rest
for w in finder.Windows                       ; one round trip, then iterate
    MsgBox w.Name
MsgBox finder.Windows.Count
```

Member names come from the application's scripting dictionary, whose terms contain spaces. Keysharp folds spaces and underscores away and ignores case, so a term such as `file name` is reachable as `FileName`, `filename` or `file_name`. When a name is defined by two suites with different events, the error lists them and `ComObjQuery()` picks one.

Controlling another application needs **Automation** permission, granted per target application in **System Settings → Privacy & Security → Automation**. Keysharp asks the system for it before the first event so the prompt is attributed properly; a refusal reports what to grant. This is separate from the Accessibility permission the window functions use.

`ComObjConnect()` maps to distributed notifications. These carry less than D-Bus signals or COM connection points do: no scripting definition describes them, they are not scoped to a particular object, and many applications publish none. A notification whose name begins with the target's bundle id calls the matching handler, so `com.example.App.stateChanged` calls `Prefix_stateChanged(name, payload, comObj)`. The naming convention is not a rule — Music still posts under `com.apple.iTunes` — so an application that changed its bundle id publishes names this does not match.

## Differences

### Behaviors and Functionality
* Linux support is partial. See [Linux Platform Support](#linux-platform-support) above for a detailed breakdown by display server and compositor.
	+ Control commands only work on windows created by the running Keysharp process. This is because "controls" don't exist in Linux the same way they do in Windows.
		+ As an alternative it's recommended to use [AtSpi.ks](https://github.com/keysharp-org/Keysharp/blob/master/Keysharp/Scripts/AtSpi.ks): running it directly displays AtSpiViewer which can be used to inspect windows, and it also contains methods to manipulate windows and controls similarly to Acc/UIA in Windows.
	+ Foreign windows on COSMIC and generic wlroots Wayland sessions do not expose a PID. `WinGetPID()` returns 0 there, and `WinGetProcessName()`/`WinGetProcessPath()` return an empty string. `WinGetClass()` can still return the app ID; that identifier does not determine which running process owns a window. Window Spy keeps available window metadata, and AtSpiViewer uses title and geometry to match accessible windows when a PID is unavailable; the target application must expose an AT-SPI tree.
	+ An unimplemented window operation raises `UnsupportedError`, an `OSError` subclass. Catch it specifically to distinguish unavailable features; a broad `OSError` handler still catches it. On Wayland, `WinGetPos()` and `WinGetClientPos()` raise it when the required global geometry cannot be determined. For a script-owned `Gui`, `WinGetClientPos()` can derive client coordinates from known frame or surface geometry and the toolkit's content bounds, even when the compositor omits the client rectangle. `Image.FromWindow()` raises it if neither native window capture nor global geometry is available. A window that does not match raises `TargetError`.
	+ GUI support is mostly implemented, but some controls are missing or incomplete.
	+ Registry functions are not supported. The COM functions are, but they address D-Bus rather than COM — see [ComObject off Windows](#comobject-off-windows).
	+ Physical key and mouse-button state (`GetKeyState()` with `P`, and `KeyWait()` without `L`) comes from keysharp-input whether or not a hook is installed, so an artificial press or release by `Send` or `Click` never counts as physical, where AutoHotkey without a hook falls back to the logical state.
	+ `Send` always types through keysharp-input's virtual keyboard, and while a keyboard hook or `BlockInput` is active every keyboard's keys pass through it too, so the desktop receives them in the order they happened, as Windows does. Desktop settings made for one particular keyboard, such as a per-device layout on Sway or Hyprland, do not apply to its keys during that time. A hooked mouse keeps its name and IDs, so settings matched by those carry over, but settings applied at runtime to that one device, such as `xinput set-prop`, do not.
* Game controllers need no capability request on Linux or macOS. A Linux controller in the kernel's gamepad layout reads as an Xbox controller does on Windows; other Linux controllers, and every macOS controller, keep the axes and button order the device declares. The macOS backend is unverified.
* Keysharp follows the .NET memory model.
	+ There is no variable caching with strings vs numbers. All variables are C# objects.
	+ Values not stored in variables are freed by a later collection, as unreferenced variables are. As in AutoHotkey, a `File` that `FileOpen` returns straight into a member access is closed once the full expression is evaluated, and the `Ptr` or `Handle` of a function's result stays valid until then.
		```
		FileOpen("test.txt", "w").Write("hello") ; The temporary File is closed at the end of this statement.
		DllCall("GetFileType", "ptr", FileOpen("test.txt").Handle) ; Its handle is still open during the call.
		```
	+ Object destructors/finalizers run at an unpredictable point after the object becomes unreachable. `Collect()` does not wait for finalizers, so free a resource that must be released promptly with a `using` statement or its own method: `Close()` for what was opened, `Stop()` for what was started, and `Destroy()` for a `Gui`, `Image`, `Overlay` or `Highlight`. Many open files or COM objects nothing references any more bring a collection, which closes them.
	+ Resource methods such as `File.Close()` release resources without calling or cancelling a pending `__Delete()`. A `using` statement calls the eligible `__Delete()` first, then disposes the object. Disposal can repeat if the object acquires resources again; `__Delete()` is called at most once.
	+ Object destructors (`__Delete()`) are implemented with C# finalizers, which are quite heavy-weight and are not automatically present for all objects. An Object or a Struct with memory of its own, or one created by `ObjCreateWithDataPtr`, receives a `__Delete()` call; a `VarRef`, a `ComValue`, a view made by `Struct.At` or a prototype does not. The finalizer state is determined at object creation based on whether `__Delete()` is present in the prototype chain, or at the point `__Delete()` is defined. If `__Delete()` is defined later in the prototype chain then instance finalizers are not automatically activated; the activation can be forced manually by temporarily reassigning a different base for the instance.
	+ `__Delete()` runs on the script's thread before anything collected along with its object is freed, so the object's own memory and that of a `Buffer`, `Struct`, `File` or `Image` it holds are still intact. A `File` it holds, also through an `Array` or `Map`, is closed after it. An object `__Delete()` stores somewhere is freed all the same, where AutoHotkey keeps it intact: a `Buffer` kept that way has no memory and a `File` is closed. Its `__Delete()` is not called again when it becomes unreachable once more, where AutoHotkey calls it again.
	+ On script exit the global and static variables holding an object are released, as in AutoHotkey, and whatever that leaves unreferenced, such as a `File` in an `Array`, is given its `__Delete()` and freed. Every `File` still open, such as one a class's static property holds, is then flushed. A class's own `__Delete()` is also called, where AutoHotkey, which never releases a class, does not call it.
* AutoHotkey says about the inc/dec ++/-- operators on empty variables: "Due to backward compatibility, the operators ++ and -- treat blank variables as zero, but only when they are alone on a line".
	+ Keysharp breaks this and will instead create a variable, initialize it to zero, then increment it.
	+ For example, a file with nothing but the line `x++` in it, will end with a variable named x which has the value of 1.
* Keysharp supports fixed [operator overloads](https://keysharp-org.github.io/KeysharpDocs/Objects.htm#Custom_Classes_operators) on classes and structs, including their class objects (`static +(Right)`). Unary and binary forms coexist; equality pairs must be declared together in the same scope. `?()` customizes truth testing, and `++()`/`--()` customize increment/decrement. Native numeric operations retain direct dispatch.
* An object where a string is expected, such as an operand of concatenation or the argument of `StrLen()`, raises a `TypeError` in AutoHotkey. In Keysharp, an object with a `ToString` method, such as an `Array`, a `Map`, a .NET object or a class or module that defines one or answers it through `__Call`, is converted through that method. A missing method or an object result raises `TypeError`; an error raised by the method propagates. Explicit `String(obj)` returns the method result unchanged, including an object or no value, and a missing method raises `MethodError`. Use `Type(obj)` to obtain a class name; it still honors a custom inherited `__Class` getter. The character-class `Is` functions, such as `IsDigit()`, raise a `TypeError` for an object other than a `StringBuffer`, whose text they check, as AutoHotkey raises for any object, and check a number as its decimal text, where AutoHotkey raises a `TypeError`.
* The concat-assign operator `.=` is not optimized to modify the left operand inplace, meaning calling it in a loop will be very slow. If many concats are required then use a `StringBuffer` instead.
* Function objects behave mostly the same as in AutoHotkey.
	+ The underlying function object class is named `KeysharpFunc`, instead of `Func`, because C# already contains a built in class named `Func`.
		+ Scripts only ever use the AutoHotkey name: `MsgBox is Func` works, `MsgBox is KeysharpFunc` does not.
	+ A callback parameter takes a function reference, `SetTimer(MyFunc)`. A string raises `TypeError`, as in AutoHotkey v2, so resolve a name known only at run time first: `SetTimer(%"MyFunc"%)`.
		+ A `Gui` built with an event sink, `Gui(Options, Title, EventObj)`, takes the name of one of that sink's methods in `OnEvent`/`OnNotify`/`OnCommand`/`OnMessage`, as in AutoHotkey. That is the one place a callback is named; elsewhere `ObjBindMethod(obj, "Method")` binds a method by name.
		+ `Hotkey()`'s `Action` takes an alt-tab action or another hotkey's name, and `Hotstring()`'s `Replacement` takes replacement text.
	+ A callback is a function or any object with a `Call` method, kept as given, so `A_HotIf` and callback properties, including `Timer.Callback`, return that object.
	+ Registering a callback validates it as AutoHotkey does: one that cannot take the site's arguments (`OnExit`/`OnError` 2, `OnClipboardChange` 1, `OnMessage` 4, `SetTimer` 0, `Hotkey`/`HotIf` 1, a `Menu` item 3, each GUI event its own count) raises a `ValueError`, and an uncallable object a `MethodError`. An object is judged by the `MinParams`, `MaxParams` and `IsVariadic` properties it defines, and one defining `MinParams`, or `MaxParams` where that is read, is taken to be callable. `Hotstring`, `Sort` and GUI event-sink method names are not checked. Registering a callback again with `OnExit`, `OnError`, `OnClipboardChange`, `OnMessage`, a GUI event or an `Overlay` event keeps it in place (`OnMessage` applies the new `MaxThreads`), and the notification APIs (`Monitor.OnChange`, `Audio.OnDeviceChange`, `Input.OnDeviceChange`, `Script.OnMessage` and CLR `OnEvent`) likewise keep one entry per source, callback and owning thread. `Clipboard.OnChange` shares the `OnClipboardChange` registry. Each closure is a distinct callback, even one from the same fat arrow as another.
	+ Most built-in functions can also be used as function objects.
	+ A `BoundFunc` object's `IsBuiltIn` is always false, even when binding a built-in function with no arguments, as in AutoHotkey.
* The `File` object is internally named `KeysharpFile` so that it doesn't conflict with `System.IO.File`. As with `Func` and `Object`, only the AutoHotkey name is usable from a script; the internal name appears only in diagnostics of Keysharp's own C# code.
* `Reload` relaunches the same script with its original launch arguments, including a script opened from Finder on macOS. It compiles a replacement, which asks the old instance through its main window when available on Windows, or its `Script` socket otherwise, to exit with `OnExit` reason `Reload`, including in headless mode, then waits for the old process to exit. An `OnExit` veto leaves the replacement waiting. With a desktop, it asks every 2 seconds whether to keep waiting; a headless replacement, or one using `#ErrorStdOut` or `--errorstdout`, waits up to 15 seconds, then reports a timeout to stderr and exits with code 2. Declining the retry dialog also exits with code 2. The old instance is never forcibly terminated.
* Linux/macOS `SIGTERM` runs `OnExit` with `Close`; a second signal during exit forces termination. On Windows, title-bar close hides the main window; external `WM_CLOSE` exits.
* `A_Args` is a built-in variable which every module and function shares and a script may assign any value, unset included. In AutoHotkey it is a variable of the main module only, so another module has its own, and assigning it in a function without a global declaration creates a local variable.
* `A_ScriptName` is writable, as in AutoHotkey v2. It initially contains the script file name and supplies the default title for dialogs and newly created `Gui` windows. Assigning it does not change `A_ScriptDir`, `A_ScriptFullPath` or the default tray tooltip.
* `A_Language` returns a read-only four-digit uppercase hex string. Windows uses the system default UI language ID; Linux/macOS use .NET's system locale LCID (low 16 bits; unverified).
* `throw` and `Throw()` pass any value unchanged to `catch`, including an instance of a class which does not extend `Error`. A bare `catch` matches only `Error` values; `catch Any` matches every value. An uncaught non-`Error` value is still wrapped as `Error(Value)` for `OnError` and the default diagnostic, while AutoHotkey passes the original value to `OnError`. An object's own `Message` value property supplies the wrapper's message; inherited properties and getters are ignored.
* A built-in whose error the script continues, as `OnError` returning -1 or the error dialog's Continue button does, returns at once, as in AutoHotkey, and the call yields an empty string. A built-in which returns a number yields 0, and one which returns an object yields no value.
* An exception which is not a Keysharp error, such as a .NET exception escaping a built-in function, ends its thread and reaches `OnError` as an `Error` describing it, or its inner exception when it wraps one. Its `Extra` is the exception's .NET type, and its `What`, `File`, `Line` and `Stack` describe where it was thrown.
* On Linux and macOS, `DriveGetList()` returns semicolon-separated drive paths rather than concatenated drive letters.
* On Linux and macOS, `DriveGetSerial()` derives the serial from the file system UUID and raises `OSError` if unavailable.
* `DriveEject()` and `DriveRetract()` default to Linux's `eject` device or the first macOS optical drive. Eject, retract and label failures raise `OSError`; macOS `DriveLock()` and `DriveUnlock()` raise `UnsupportedError`.
* An `Error` records where it came from when it is constructed, as AutoHotkey v2.1 records it: `What`, `File`, `Line` and `Stack` follow the same rules, and `Stack` has the same form. Keysharp keeps the call stack this needs itself, so it does not depend on debug information or on what the .NET JIT compiler inlines.
	+ A script run from its source quotes the code of each line in `Stack` and in the error dialog, as AutoHotkey does. Compiled output, from `--compile:exe` or `--compile`, does not carry the source, so its `Stack` gives each frame's file, line and function without the code.
	+ Compiled output never records a full path. It names each file in error diagnostics by where it resolved: `./Name.ahk` for a file in the script's folder or below it, such as `./Lib/Name.ahk`, `<UserLib>/Name.ahk` and `<StdLib>/Name.ahk` for the user and standard libraries, and `<External>/Name.ahk` for any other file. If two files would have the same name, the later one gains a number before its extension, such as `<External>/Name (2).ahk`. In a `.cks`, `A_LineFile` on an included line resolves the included file's path relative to the `.cks` output directory at compile time, then relative to the `.cks` directory at runtime. Moving the `.cks` without the same relative source layout changes that value. If the included file is on another drive and cannot have a relative path, `A_LineFile` is `A_ScriptFullPath`. Main-script lines in a `.cks`, and every line in a standalone compiled executable, report `A_ScriptFullPath` instead. Paths from imported `.cks` files are also rebased when the importing script is compiled and moved; files on another drive retain their file name.
	+ A thread appears in `Stack` under the name AutoHotkey gives it, such as the hotkey's name, `Timer`, `Callback`, `Gui` or `Menu`. Threads AutoHotkey has no equivalent of appear as `Event`, `WinEvent`, `Com`, `Clr` or `RealThread`.
	+ A member of a script's `#CSharp` code appears in `Stack` as a built-in function does, at the line which called it.
* `Map` internally uses a real hashmap, which means item access, insertions and removals are faster, which is especially true for larger datasets. To keep at least partial compatibility with AutoHotkey the `Map` object is copied and sorted before enumeration, which means modifying the `Map` during enumeration will not have the same effect as in AutoHotkey.
* `AddStandard()` detects menu items by string, instead of ID, because WinForms doesn't expose the ID.
* `CallbackCreate()` does not support the `CDecl/C` option because the program will be run in 64-bit mode.
	+ Usage of the created callback will be inefficient, so usage of `CallbackCreate()` is discouraged.
	+ `CallbackFree()` raises `ValueError` for an invalid or already-freed address; AutoHotkey leaves most invalid addresses undefined.
	+ On macOS ARM64, use typed parameters for native callbacks with stack-passed narrow integers or floats; their native widths determine the stack layout. `DllCall()` cannot pass a variadic function's variable arguments there, because Apple passes them all on the stack.
* On Linux and macOS, `WinGetText()` collects descendant text from script-owned GUIs in enumeration order, excluding the window title. `DetectHiddenText false` excludes hidden controls and their descendants.
* On Linux and macOS, `A_IsAdmin` tests the effective user ID.
* On macOS, `SysGet(67)` reads the native safe-boot state. `SysGet(23)` reads the current HID primary-button mode and `SysGet(75)` detects vertical-wheel hardware; trackpad gestures alone do not count as a hardware wheel. `SysGet(0x2000)` raises `UnsupportedError` because the current session shutdown state cannot be queried reliably. Quartz sends use logical primary/secondary buttons and do not apply the physical mapping a second time.
* `ControlGetPos()` and `ControlMove()` use the resolved target window's client area for coordinates, including controls inside nested containers. A direct control handle or an object with `Hwnd` ignores the window criteria and uses the containing top-level window's client area. An omitted control operates on the target itself and also uses its containing top-level window's client area; a top-level target uses its own client area. `ControlMove()` leaves omitted position and size axes unchanged. `ControlGetClassNN()` numbers controls among the same reference window's descendants. Off Windows, position queries cover script-owned toolkit controls; native window movement remains limited by the desktop backend.
* On Linux, `ControlSend()` and `ControlSendText()` support the script's own GTK windows and controls. Sending to a window uses its focused control, including while the window is inactive. Input is posted in order to the UI thread, so a script may need to wait before reading the resulting text. Modifier keys affect the target events without changing global keyboard state. Edit input uses GTK editing actions and Eto callbacks; native GTK key signal observers do not receive these synthetic edit keys.
	+ `ControlSendText(Text, "/dev/tty3")` also targets a local Linux text console, including while it is inactive. `ControlID` must be an exact path from `/dev/tty1` through `/dev/tty63`, and all window criteria must be blank or omitted. This requires `keysharp-input` client ABI 1.2 or later with terminal input support and `InputControl`, without desktop services or window permissions. Terminal input support first shipped in `keysharp-input` 1.2.0. The active session on `seat0` must belong to the calling user, and the target must be a local logged-in text-console session of the same user on that seat, with text display mode, the `N_TTY` line discipline, Unicode keyboard mode and UTF-8 terminal input (`IUTF8`). Graphical sessions, login prompts, aliases and pseudo-terminals such as `/dev/pts/3` are unsupported. `ControlSend()` does not accept console targets.
	+ Console input requires valid Unicode and is limited to 1024 UTF-8 bytes per call after CRLF and LF are normalized to CR. Backspace uses the terminal's configured erase character; a disabled erase character rejects a request containing backspace before submission. Tabs remain tabs. `SetKeyDelay` and press duration do not apply. Empty text validates the target syntax and window criteria locally without contacting the service. The terminal's settings and foreground program interpret the submitted bytes. Completion reports submission to the input queue, not application consumption; a full terminal input buffer can discard text. A failed call can leave a submitted prefix, and a communication failure can leave the outcome unknown, so calls should not be retried automatically.
	+ Invalid console paths, nonempty window criteria, excessive text length and invalid Unicode raise `ValueError`. A missing console device raises `TargetError`; an unavailable service or authorization mechanism, or an unsupported terminal mode, raises `UnsupportedError`. Permission denials, including a target without a qualifying logged-in session, and operating-system or transport failures during submission raise `OSError`.
* On macOS, `ControlSend()` and `ControlSendText()` support owned controls. Foreign windows default to their focused control; `EditN` (e.g. `Edit1`) selects text controls through a bounded role-only Accessibility search. Other foreign selectors are unsupported. Foreign input uses process-directed events and requires `InputControl` and verified target focus; background sending depends on the application accepting that focus. `ControlSendText()` sends literal Unicode. Owned input runs in UI-loop order, with modifiers confined to target events.
* On macOS, `MenuSelect()` can invoke accessible menu commands in another application. The target window identifies the application, whose menu bar is shared between its windows. Caption-prefix matching and `1&` positional paths are supported; positions include the macOS application menu. A missing, disabled, or incomplete path raises `ValueError`; failed Accessibility reads and rejected native actions raise `OSError`. The call dispatches the command without waiting for modal processing to finish. A native action timeout returns normally without confirming command completion, and the action is not retried.
* `DirCopy()` extracts archives with .NET rather than the OS shell, so the supported formats are the same on every platform: `.zip`, `.tar`, `.tar.gz` and `.tgz` are extracted into *Dest* as a folder. AutoHotkey's format list instead depends on the Windows version (and RAR/7z are not supported at all here).
	+ A plain `.gz` holds a single compressed file rather than an archive of entries, so *Dest* names the decompressed **file** and its parent folder is created if needed. This is the one case where *Dest* is not a directory.
* `DllCall()` has the following caveats:
	+ A naked variable is passed as itself to a `Str` or `WStr` argument only where the type is written as a literal in a direct call. An indirect call, a computed type name or an argument supplied by a spread passes the variable's value, and `&Variable` passes the variable there. Imported aliases, including through multiple modules, use the original variable's memory. A built-in variable passes its value, also when an import names it. `ComCall()` follows the same rule.
	+ A plain `Str` or `WStr` value, such as a literal or an expression's result, is passed by its own characters, so native code which writes to it writes into a .NET string whose length stays the same and whose characters may be shared with other values. A variable is passed its own memory, the memory `StrPtr()` returns, and a property reference such as `&obj.prop` a copy; afterward either takes its text up to the first null when that differs from its value.
	+ `AStr` is input only, as in AutoHotkey, and uses the system ANSI code page, the encoding `StrPut()` calls `CP0`; to receive ANSI text, pass a `Buffer` as `Ptr` and read it with `StrGet(Buf, "CP0")`.
	+ For a double pointer such as `LPTSTR*`, pass `"Ptr*", &P` and read the string with `StrGet(P)`; a `StringBuffer` passed as `Ptr*` does not receive the pointer.
	+ A native call accepts at most 63 argument slots. The COM interface pointer and a structure return-buffer pointer each occupy one slot.
	+ As in AutoHotkey, a library a call had to load itself is unloaded again when the call returns. A function is looked up once only in a library nothing can unload, a standard system library or one `#DllLoad` loaded, and found again on every call in any other, so a script can free a library it loaded itself, such as with `FreeLibrary`.
	+ Native `Float32` values widen exactly to 64-bit floats, as in AutoHotkey.
* Encoding names also accept `ASCII` and .NET aliases such as `windows-1252`; invalid names raise `ValueError`.
* On Linux and macOS, `FileCreateShortcut()` creates a symlink or freedesktop Desktop Entry, replacing existing links without modifying their targets. `FileGetShortcut()` returns `Exec` arguments using Windows command-line quoting.
* `FileGetVersion()` reads numeric `a.b.c.d` versions from Windows resources or .NET assemblies and raises `OSError` when absent. macOS also reads bundle versions from `Info.plist`.
* On Linux, `FileSetTime()` with *WhichTime* `C` counts every item as a failure, since Linux keeps no settable creation time.
* On Linux and macOS, `FileRecycleEmpty(Path)` empties the current user's trash on that volume; omission selects all volumes. A missing path raises `OSError`.
* On macOS, `FileRecycle()` uses the system trash on the item's volume.
* `NumGet()` and `NumPut()` match a type name in full, where AutoHotkey looks only at its first character (after an optional leading `U`). Numeric type classes such as `Int32` are accepted; their subclasses raise `ValueError` without closing an open structure, as in AutoHotkey v2.1-alpha.39.
	+ AutoHotkey therefore reads `"Str"` as a 2-byte short, `"Int16"` as **eight** bytes (it searches the whole name for a `6`), and accepts abbreviations such as `"i"`, `"D"` and `"Integer"`. Keysharp raises a `ValueError` for all of these, so a type that does not name a number cannot silently read or write the wrong bytes.
	+ The accepted names are `Int`, `UInt`, `Int64`, `UInt64`, `Short`, `UShort`, `Char`, `UChar`, `Float`, `Double`, `Ptr` and `UPtr`.
	+ A value that does not read as a number raises a `ValueError` rather than being written as a zero. The pointer-width types additionally accept an object carrying a `Ptr`.
* A numeric subclass used as a field or native signature type is a struct: its initialization and `__Value` conversion apply. Only the predefined numeric classes use direct scalar conversion; pointer classes retain their pointer conversion rules.
* `ObjPtr()` returns a stable, borrowed IUnknown address on every platform; keep the object alive while using it. `ObjPtrAddRef()` adds an owned native reference, released with `ObjRelease()` or transferred to `ObjFromPtr()`.
	+ `ObjFromPtr()` consumes an owned native reference when returning a managed object; a Windows wrapper for an external COM object owns it instead. `ObjFromPtrAddRef()` preserves the caller's native reference, acquiring an additional reference for an external COM wrapper.
	+ Linux and macOS expose IUnknown identity and lifetime only, without IDispatch automation. Native reference counts exclude ordinary script references, which follow .NET's garbage collector.
* Struct views track a known struct allocation they borrow: once it is freed, including by `using`, their `Ptr` becomes 0 and typed property access raises an error. `ObjSetDataPtr()` preserves retrieved nested views at their original addresses and retains lifetime tracking when rebound within the same allocation. Passing an object as the address retains it; raw external addresses and a `Ptr` override returning another allocation's address remain the caller's lifetime responsibility.
* `Sleep()` works, but uses `Application.DoEvents()` internally which is not a good programming practice and can lead to hard to solve bugs.
	+ For this reason, it's recommended that users use timers for repeated execution rather than a loop with calls to `Sleep()`.
	+ It will not do any sleeping if shutdown has been initiated.
	+ On Windows, `NM_CUSTOMDRAW` (`-12`) callbacks defer native UI pumping until return, including through nested timers. Script timers and exits still run.
* `StrPtr(Var)` returns the address of memory `Var` keeps for native code, because .NET strings are immutable.
	+ `StrPtr(Var)` and a `Str` argument copy `Var`'s value into that memory only when `Var` holds a different string than the memory last did, so what native code wrote there survives another `StrPtr(Var)`. Assigning the very string `Var` holds does not count: after `Var := ""` on a variable already empty, as right after `VarSetStrCapacity()`, the memory keeps what native code wrote, where AutoHotkey would clear it.
	+ The memory starts with room for 259 characters, MAX_PATH with the terminator, unless `VarSetStrCapacity()` sized it. Its address stays the same while the variable exists and its value fits.
	+ What native code writes there reaches `Var`, up to the first null, at `VarSetStrCapacity(&Var, -1)` or when `Var` is next passed as a `Str` or `WStr` argument, unless `Var` was assigned a different string since. AutoHotkey shows a write which keeps the length at once, as with `DllCall("CharUpper", "Ptr", StrPtr(Var))`; pass `Var` as `Str` there instead.
	+ A literal, an expression's result, a property's value or the value of another object with `__Value` is copied to pinned memory instead, at an address which stays the same as long as the string exists. Dynamic references to locals or statics and imported aliases retain their original variable's memory. A temporary passed straight to `StrPtr()` lasts at least until the statement using it finishes, as in AutoHotkey.
* `A_IconHidden` follows the final tray directive at startup; assigning `false` shows it even after `#NoTrayIcon`. It retains image changes and menus while hidden. Linux tray hosts must honor AppIndicator visibility requests.
* The tray icon appears 300 ms after the auto-execute section starts, where AutoHotkey adds it before, so a script which ends sooner shows none. `TraySetIcon()`, `TrayTip()`, `A_IconTip`, `A_IconHidden` and `Suspend` show it at once.
* `TrayTip()` functions slightly differently.
	+ Muting the sound played by the tip is not supported with the `Mute` option. The sound will be whatever the user has configured in their system settings.
	+ The option `4` to use the program's tray icon is not supported. It is always shown in the title of the tip.
	+ The option `32` to use the large version of the program's tray icon is not supported. Windows will always show the small version.
* `VarSetStrCapacity()` sizes the memory `StrPtr()` returns for a variable and a `Str` argument receives, while the variable itself holds an ordinary string, so the capacity has no effect on concatenation.
	+ Bare references, dynamic references (`&%name%`) and `Module.__Ref()` reach the same `VarRef` for a variable, including through multiple imported aliases. Locals retain a separate reference for each function invocation. Property and built-in variable references have no native string memory; sizing one above 0 raises a `TypeError`.
* Deleting a tab via `GuiCtrl.Delete()` does not reassociate the controls that it contains with the next tab. Instead, they are all deleted.
* The size and positioning of some GUI components will be slightly different than AutoHotkey because WinForms uses different defaults.
	+ There is an additional positioning option `xc` and `yc` which position the control relative to the container. For example inside a tab `xc+10` would position the control 10 pixels from the left side of the tab control.
	+ GroupBoxes can be used as containers by calling `GuiObj.UseGroup(GroupBox)`, and to exit the group call `GuiObj.UseGroup()`. On Windows, this also fills the interior with the GroupBox's background; otherwise the color applies only to its caption.
* On Windows, control z-order follows creation order, with the first control on top. Text and Picture controls pass clicks through unless they have `SS_NOTIFY`; GroupBox controls always pass clicks through. Some native classes and styles still differ from AutoHotkey.
* Windows GUI backgrounds do not capture the mouse automatically, allowing captionless dragging.
* GUI `OnMessage` callbacks can interrupt `Critical` and startup protection, subject to thread and priority limits.
* The class name for statusbar/statusstrip objects created by Keysharp is "WindowsForms10.Window.8.app.0.2b89eaa_r3_ad1". However, for accessing a statusbar created by another, non .NET program, the class name is still "msctls_statusbar321".
* Menu items, whether shown or not, have no impact on threading.
* Using the class name with `ClassNN` on .NET controls gives long, version specific names such as "WindowsForms10.Window.8.app.0.2b89eaa_r3_ad1" for a statusbar/statusstrip.
	+ This is because simpler class names can't be specified in code the way they can in AutoHotkey with calls to `CreatWindowEx()`.
	+ These long names may change from machine to machine, and may change for the same GUI if you edit its code.
	+ There is an new `NetClassNN` property alongside `ClassNN`.
	+ The class names of all GUI controls created in Keysharp are prefixed with the string "Keysharp", eg: `KeysharpButton`, `KeysharpEdit` etc...
	+ `NetClassNN` will give values like 'KeysharpButton6' (note that the final digit is the same for the `ClassNN` and the `NetClassNN`).
	+ Due to the added simplicity, `NetClassNN` is preferred over `ClassNN` for WinForms controls created with Keysharp.
	+ This is used internally in the index operator for the Gui class, where if a control with a matching `ClassNN` is not found, then controls are searched for their `NetClassNN` values.
* If a `ComObject` with `VarType` of `VT_DISPATCH` and a null pointer value is assigned a non-null pointer value, its type does not change. The `Ptr` member remains available.
* The Optimization section of the `#HotIf` documentation doesn't apply to Keysharp because it uses compiled code, thus the expressions are never re-evaluated.
* Unicode categories decide, the same on every platform, whether the character before a hotstring continues a word: letters of any script, digits, letter numbers and combining marks do, outside the BMP too. AutoHotkey uses Windows' character tables, which differ for some characters: kana, spacing vowel signs and letters outside the BMP are word boundaries there.
* The standalone `#ErrorStdOut` directive sends subsequent load-time errors and uncaught runtime errors to standard error instead of a dialog. A runtime error is written as `File (Line) : ==> Message`, followed by a `     Specifically: Extra` line when `Extra` is not empty, the form AutoHotkey writes a load-time error in, which editors can jump to the line from. AutoHotkey itself always shows the dialog for a runtime error. The `--errorstdout` command-line switch applies to load-time errors from the start of loading. A GUI-subsystem process's error stream is visible when captured by piping or redirection. For example:
	+ `.\Keysharp.exe .\test.ahk | more`
	+ `.\Keysharp.exe .\test.ahk | more > out.txt`
* `#Warn Experimental` emits a compiler warning once per resolved experimental class import: `Image`, `Audio`, `Monitor`, `Clr` or `Overlay`. Off by default; `#Warn All` enables it. Dynamic object access is not checked. These APIs may change or be removed without deprecation.
* The `#App { ConsoleApp: true }` key is Keysharp-only, and is the equivalent of Ahk2Exe's `;@Ahk2Exe-ConsoleApp`. It makes `--compile:exe` produce a console application rather than the default GUI one, which is what a command-line script needs:
	+ A shell waits for the program to exit and reports its exit code, and its standard streams are the terminal's, so `FileAppend(text, "*")` prints and `FileOpen("*", "r")` reads typed input without any redirection.
	+ On Windows this is the executable's PE subsystem field, which the shell reads before the process starts. It belongs to the generated host shape in `#App` because runtime code cannot substitute for it.
	+ Without it the executable stays a GUI one, so a double-clicked script never flashes a console window. That is also the trade-off: a console-subsystem executable launched from Explorer gets a console window of its own.
	+ On macOS it selects the output's shape: a console script compiles to a bare executable a terminal runs, and a GUI script to an `.app` bundle, which gives it a Dock icon and an identity of its own.
	+ It is ignored when the script is interpreted or compiled to a `.cks`, since neither writes an executable, and it is inert on Linux, where executables have no subsystem and a shell always waits.
* `FileInstall(Source, Dest, Overwrite?)` extracts a file embedded via `#App { Files: [...] }` (matching its canonical script-relative path) to `Dest`. When no matching payload is embedded — including source/in-memory execution — `Source` is resolved relative to the script and copied with `FileCopy` semantics; copying a file onto itself is a no-op. Both branches require `Dest`'s parent directory to exist, and an existing `Dest` is replaced only when `Overwrite` is true. Unlike Ahk2Exe, Keysharp does not scan `FileInstall` calls to decide what to embed: the final `Files` list is the single authority. Code imported from a `.cks` uses that artifact's embedded files; source imports use the importing script's files.
* If a script is compiled then none of Keysharp or AutoHotkey command parameters apply.

### Syntax
* A name, a space or tab and one of `- + ! ~ * & [` start a function call statement whatever follows the symbol, as in AutoHotkey: `F - 3` calls F with -3, and `F * 2` and `a [1] := 5` are load errors, as no argument starts with `*` and a call is no assignment target. After a member chain a `[` indexes instead.
* Hotkey names accept trailing spaces and tabs before `::` and in the `Hotkey` function's `KeyName`, including `Up` hotkeys and custom combinations. `Up` must be a complete suffix; `Upx` and `Up extra` are invalid.
* AutoHotkey `unset` is implemented as C# `null`. `IsSet(x)` reports whether a value is present.
* Unavailable Keysharp metadata reads as `""` in v2.0 compatibility mode and unset in v2.1 mode. The mode is evaluated on each property read, so a saved snapshot follows the mode of the reading code. This covers optional `Input`, `Monitor`, `App` and `Audio` metadata, unspecified `Font` attributes, invalidated `Image` origin and scale, pending `ScriptProcess` exit data and an unarmed `Thread.ExitCode`. The property still exists. In v2.1, use `IsSet(Device.Manufacturer?)` to check availability or `Device.Manufacturer ?? ""` for a fallback; an ordinary read of an unset value raises `UnsetError`. Known zero and false remain values. Valid empty content, such as `Font.Options` and GUI text, remains an empty string; AutoHotkey-compatible functions retain their documented return values.
* Use of the dereference syntax `%expression%` inside functions is highly discouraged. This is because using it will cause every function call to construct an object which captures all local variables, and depending on the number of variables the performance loss may be significant.
* The `#Requires` directive differs in the following ways:
	+ In addition to supporting `AutoHotkey`, it also supports `Keysharp`. A `Keysharp` version requirement is checked against `A_KsVersion` by AutoHotkey's rules, and selects the v2.1 compatibility mode whatever version it names.
	+ A version requirement sets the compatibility mode positionally, as in AutoHotkey. Each function, method, accessor, function expression, hotkey and hotstring takes the mode in effect where its body begins, a class's static initializer the one where the class begins and its instance initializer the one at the first instance initializer. A directive in a block or class body applies to what follows, past the closing brace, and can set the module's mode. One in a function changes only the definitions after it in that function, whose end puts the mode back, as does the end of a file. The one difference is the lookup of `#Include <LibName>`, whose mode ends at the closing brace (see `#Include` below).
	+ A new `capability` form requests one or more platform permissions together at script startup, before hotkeys are registered. A platform can still show one authorization dialog per independent system service:
		```
		#Requires capability InputMonitoring, ScreenCapture
		```
		If a required capability is denied or unsupported, Keysharp reports an error naming the unmet capabilities and any available permission details, then exits. The error appears in a dialog by default; `#ErrorStdOut` sends it to standard error instead.
		The eight canonical capability names are case-insensitive. Other spellings and aliases are rejected:
		| Name | Description |
		|---|---|
		| `InputMonitoring` | Observe keyboard/mouse input or poll arbitrary key/button state. Modifier state, lock-toggle state, and cursor position are ungated. |
		| `InputControl` | Synthesize or suppress keyboard/mouse input, including `BlockInput`. A suppressing hook needs both InputMonitoring and InputControl. |
		| `WindowMonitoring` | Query, enumerate, identify, or subscribe to events from foreign windows and controls. |
		| `WindowControl` | Activate or mutate foreign windows and controls. Target resolution can also require WindowMonitoring. |
		| `ScreenCapture` | Capture screen pixels (`PixelGetColor`, `ImageSearch`, `Image`). |
		| `AudioCapture` | Permission for audio capture, required by `Audio.Recorder.Start()` before it opens a device. |
		| `CameraCapture` | Reserve permission for camera capture. No current capture API consumes it. |
		| `ClipboardMonitoring` | Read or listen to the clipboard. Clipboard writes remain ungated. |
* `Array`, `Map`, `Gui` and `RegExMatchInfo` enumerators adapt by default; `__Enum(1)` or `__Enum(2)` requires that many argument slots. Omitted slots discard outputs. Windows `ComObjArray.__Enum()` defaults to 2. Unlike AutoHotkey, fixed modes reject mismatched counts.
* RegEx uses PCRE2 engine powered by the PCRE.NET library. There are a few limitations compared to the AutoHotkey implementation:
	+ The following options are different:
		+ `S`: Studies the pattern to try improve its performance.
			+ This is not supported. All RegEx objects are internally created with the `PcreOptions.Compiled` option specified, so performance should be reasonable.
		+ `X`: PCRE_EXTRA, which makes a backslash followed by a letter with no special meaning an error.
			+ It is accepted and has no effect: PCRE2 always raises that error, so a needle such as `a\yb`, which AutoHotkey reads as `ayb` without `X`, does not compile.
		+ `u`: This new option disables optimizations PCRE2_NO_AUTO_POSSESS, PCRE2_NO_START_OPTIMIZE, and PCRE2_NO_DOTSTAR_ANCHOR. This option can be useful when using callouts, since these optimizations might prevent some callouts from happening.
	+ Callouts differ in a few ways:
		+ A callout names a top-level function, or a nested function or closure held in a variable of the function calling `RegExMatch` or `RegExReplace`.
		+ A named callout must be enclosed in `""`, `''`, or `{}`.

### Additions and Improvements
* Modified/extended functions:
	+ `ComObjConnect()` takes an optional third parameter as a boolean (default: `false`) which specifies whether to write additional information to the debug output tab when events are received.
	+ `DateAdd()` and `DateDiff()` support taking a value of `"L"` for the `TimeUnits` parameter to add miLliseconds or return the elapsed time in milliseconds, respectively.
		+ See the new accessors `A_NowMs`/`A_NowUTCMs`.
	+ `Exit(ExitCode?)` exits the current pseudo-thread, as in AHK.
		+ Terminating a *different* pseudo-thread is `threadObj.Exit(ExitCode?)`, reached via `A_Thread.Underlying` or `A_RealThread.Threads[i]`.
		+ Targeting an underlying pseudo-thread marks it to exit when it next resumes and reaches a cooperative event/message check (`TryDoEvents`). It does not asynchronously abort managed code.
		+ A later request made before the target exits replaces its pending exit code.
	+ `FileGetSize()` supports `G` and `T` for gigabytes and terabytes.
	+ Per-device physical key state on Linux is read through `Device.GetKeyState(KeyName)`, where `Device` comes from `Input.Devices` or `A_EventInfo.Device`. Global `GetKeyState()` follows AHK's `L`/`P`/`T` modes; the numeric device-ID mode is no longer accepted.
	+ `Log(Number, Base := 10)` is by default base 10, but it can accept a double as the second parameter to specify a custom base.
	+ In `SetTimer()`:
		+ `A_EventInfo` returns the originating `Ks.Timer` object (AutoHotkey: 0). Use `SetTimer(, 0)` or `SetTimer(A_EventInfo.Callback, 0)` to stop it.
		+ Timers continue while tray, popup, or menu-bar menus are open.
	+ `Run/RunWait()` can take an extra string for the argument instead of appending it to the program name string. However, the original functionality still works too.
		+ The new signature is: `Run/RunWait(Target [, WorkingDir, Options, &OutputVarPID, Args])`.
	+ `SubStr()` uses a default of 1 for the second parameter, `StartingPos`, to relieve the caller of always having to specify it.
	+ `MouseMove(X, Y, Speed?, Relative?)` accepts `"D"` or `"Delta"` for relative input counts, alongside the existing `"R"` relative cursor movement. Delta mode sends one report with X/Y unchanged and ignores `Speed` and `CoordMode`. It supports Event/Input sending and Play through a registered sender provider. Windows journal Play cannot carry it and raises `UnsupportedError`. On Linux and macOS, all Play input requires a registered sender provider; a send without one raises a continuable `UnsupportedError` before emitting input.
		+ Native Windows sends signed mickeys with no absolute-position flag. Native Linux sends `keysharp-input` `EV_REL` counts, bypassing compositor pointer motion, and requires that service and InputControl permission. Native macOS sets Quartz X/Y event deltas independently of the cursor's desktop bounds and requires Accessibility permission. A sender provider receives Delta counts unchanged with `MOUSEEVENTF_MOVE` and no `MOUSEEVENTF_ABSOLUTE` flag; the usual input-control permissions still apply. These units do not guarantee a pixel distance, physical distance or camera angle, and synthetic input is not promised to be equivalent to hardware raw input.
* New miscellaneous functions:
	+ `Collect()`: Calls `GC.Collect()` to force a memory collection.
		+ This rarely ever has to be used in properly written code.
		+ Calling `Collect()` may not always have an immediate effect. For example if an object is assigned to a variable inside a function and then the variable is assigned an empty string then calling `Collect()` after it will not cause the object destructor to be called. Only after the function has returned will the object be considered to have no references and `Collect()` starts working.
	+ `EnvUpdate()`: Retained from AutoHotkey v1 as a cross-platform environment notification mechanism. Windows broadcasts `WM_SETTINGCHANGE`; Linux publishes pending `EnvSet()` changes to the D-Bus activation environment and systemd user manager; macOS publishes them to the current launchd session. Linux and macOS updates affect future session-managed processes only and are not persistent.
	+ `Format()` of the `Ks:DotNet` module: An alternative to the global `Format()`, with the syntax of `string.Format()` in C#, except with 1-based indexing.
		+ Full documentation for the C# formatting rules can be found [here](https://learn.microsoft.com/en-us/dotnet/api/system.string.format).
	+ `Mail(Recipients, Subject, Message, Options)`: Sends an email through an SMTP server. Returns once the server has accepted the message.
		+ `Recipients`: One address as a string, or several as an `Array` of strings. An empty `Array`, an empty address, or an entry which is not a string raises.
		+ `Subject`: Subject of the message.
		+ `Message`: Message body.
		+ `Options`: A `Map`. `host` and `from` are required, because SMTP has no default for either. An unrecognized key raises rather than becoming a header. `host`, `from` and `replyto` each also accept a one-element `Array`, so a script assembling options can use one shape throughout.
			+ "host": Required. The server as "hostname" or "hostname:port". Port 25 if none is given; a bracketed IPv6 literal keeps its own colons.
			+ "from": Required. The sender's address.
			+ "cc": A further recipient, or an `Array` of them.
			+ "bcc": A blind-copy recipient, or an `Array` of them. These reach the server but do not appear in the message headers.
			+ "replyto": The address replies should go to, when it differs from `from`.
			+ "attachments": A file path, or an `Array` of them. A path which cannot be read raises.
			+ "headers": A `Map` of additional SMTP header names and values.
		+ Raises `TypeError` for `Recipients` or `Options` of the wrong type, `ValueError` for a missing or misshapen option or an address or port which cannot be parsed, and `OSError` when an attachment cannot be read or the server rejects the message or cannot be reached.
		+ The connection is unauthenticated and unencrypted, so this reaches a relay which accepts the script's machine rather than a provider requiring a login.
	+ `RandomSeed(Integer)`: Reinitializes the random number generator for the current thread with a specified numerical seed.
	+ `RequestCapabilities(capabilities*) => Object`: Requests one or more platform permissions and returns an object describing the outcome.
		+ `capabilities`: zero or more capability name strings, each optionally comma- or space-delimited. Recognised names are the same as for `#Requires capability` above.
		+ When called with no arguments, returns the current status of all capabilities without prompting.
		+ Returns an `Object` with a property for each capability (`"Granted"`, `"Denied"`, `"NotApplicable"`, or `"Unsupported"`) and an `IsGranted` property (`1`/`0`) indicating whether every *requested* capability was granted or not applicable.
		+ On Linux, `InputMonitoring` belongs to `keysharp-input`, while the desktop scopes belong to `keysharp-desktop`. With system installations, both helpers can manage the shared `InputControl` grant: it is batched with `InputMonitoring` when both are requested, or with desktop scopes when requested alongside them. A request spanning both helpers may require one polkit authentication per helper. Successful grants persist until manually revoked. A foreground controlling terminal can authenticate through polkit's terminal agent; see [permission prompts](install-linux.md#permission-prompts).
			```
			caps := RequestCapabilities("InputMonitoring", "ScreenCapture")
			if caps.IsGranted
				MsgBox "All permissions granted"
			MsgBox caps.ScreenCapture   ; "Granted", "Denied", "NotApplicable", or "Unsupported"

			; Query current status without prompting:
			caps := RequestCapabilities()
			```
		+ Prefer `#Requires capability` for scripts that need permissions from startup. Use `RequestCapabilities` directly when you need to check or request permissions at a specific point in script execution, or when you want to inspect the current status.
	+ `IsComponentAvailable(Capability)`: Returns true when the fixed first-party `"parser"` or `"compiler"` deployment unit is installed or embedded, compatible, and loadable. The aliases `"parsing"` and `"compilation"` are accepted. This check loads the requested unit, so checking `"compiler"` can load Roslyn. Unknown names raise a `ValueError`.
	+ `ValidateScript(Code)` and `CompileScript(Code)`: Check a script without running it, as the `--validate-syntax` and `--validate` switches do. `Code` is a script file path when a file by that name exists, and script source otherwise. `ValidateScript` only parses in the calling process, with the parser component, so it is fast and loads no Roslyn; `CompileScript` compiles in memory with the compiler component, which also catches lowering and C# errors. It prefers an existing compatible daemon when enabled (see `--daemon` below) and never restores packages. Both return `{IsValid, Errors, Warnings}`, where `Errors` and `Warnings` are Arrays of messages (from `ValidateScript`, each prefixed with its file, line and column), and local parsing or compilation raises an `Error` when its component is not installed.
	+ `RunScript(Code, Async := false, Callback?, Name := "*", Executable?, Options?)`: Dynamically compiles and runs source text or a script file, or runs an already-compiled `.cks`/`.dll`. `Async` controls whether the call returns immediately. `Callback`, when present, accepts the returned `ScriptProcess` and is queued on the scheduler of the script thread which called `RunScript`; the pending callback keeps that script alive. `Options` is a command-line string or an Array of individual arguments. Source compilation requires the compiler component and prefers an existing compatible daemon when enabled, falling back to local compilation when unavailable or packages need restoring.
		+ Returns a `ScriptProcess` encapsulating the child and all three redirected streams. It is a `Script` (see below), so `IsExited` reports its state, and it can be messaged and asked to exit. `ExitCode` and `ExitTime` (YYYYMMDDHH24MISS) return `""` in v2.0 mode and unset in v2.1 mode until it exits. `StdOut`, `StdErr` and `StdIn` are `File` objects; standard input remains available to the child because an internal transport carries a dynamically compiled assembly. `Kill()` terminates the child. `Close()` closes the streams, cancels a pending exit callback and releases the process resources without terminating the child.
		+ A synchronous call drains standard output and error concurrently while it waits, so a child cannot deadlock by filling either pipe. For an asynchronous call, read both streams while a verbose child is running.
* New `Script` class (available from the `KS` module) with which scripts find each other, exchange messages and ask each other to exit. Discovery and messages use the current user's socket folder, separated by logon session on Windows.
	+ `Script.Running` returns a snapshot Array of the running scripts, oldest first, including the calling one, which `s.PID = ProcessExist()` picks out. Each has `PID`, `FullPath` (its `A_ScriptFullPath`), `Name` (the file name in `FullPath`) and `IsExited`. Each object stays bound to its original process: a reused PID never redirects its messages or exit requests to a new process, and `IsExited` remains true. `RunScript`'s `ScriptProcess` is a `Script` too; its `Name` and `FullPath` are unavailable until the child starts listening.
	+ `s.Send(Data, Timeout := 5000)` sends a message and returns the reply, serving events while it waits, as `SendMessage` does, so two scripts can send to each other. It raises a `TimeoutError` when the timeout runs out and a `TargetError` when the script is not running. `s.Post(Data)` returns at once with a `Task` carrying the reply, as `RealThread.Post` does, with no timeout. `Data` is a String, or a Buffer-like object whose `Size` bytes at `Ptr` are sent, and a message holds at most 64 MB. A message to a `RunScript` child waits for the child to start listening.
	+ `Script.OnMessage(Callback, AddRemove := 1)` calls `Callback(Data, Sender)`, where `Data` is the sent String or Buffer and `Sender` is the sending `Script`. The first nonempty return, including numeric zero, answers the message.
	+ `s.Exit()` asks the script to exit as closing an AutoHotkey script's main window does: its `OnExit` callbacks run with the reason `"Close"` and can refuse. It returns a `Task` that settles once the script's process has ended, with no timeout if an `OnExit` callback prevents the exit.
	+ Messages and `Script.Exit` requests travel over a local socket in a folder of the user's: `%LOCALAPPDATA%\Keysharp\Scripts\<session>` on Windows, `$XDG_RUNTIME_DIR/keysharp` on Linux (or `keysharp-<uid>` in the temporary folder without it), and `$TMPDIR/keysharp` on macOS (or `/tmp/keysharp-<uid>` without it). Where another user could replace that folder, as with `sudo -E` or WSLg's runtime folder `/mnt/wslg/runtime-dir`, the sockets are in `/tmp/keysharp-<uid>` instead. A message is served where the auto-execute section lets events in, or after it.
	+ On Linux and macOS a script uses only a socket folder that belongs to its effective user and that no other user can write or replace, and it exchanges requests only with that user's processes, as the compile daemon does. So root and another user, for example under `sudo -E`, do not see each other's scripts. Where no such folder exists, as in a user namespace that shows `/` as another user's, scripts cannot reach each other: `Script.Running` is empty, `#SingleInstance` finds no previous instance, and `Reload` ends the replacement with exit code 2. Unverified on macOS.
	+ Every script opens its socket as its auto-execute section starts. `Script.Running` finds scripts through those sockets, independently of the main window titles. `#SingleInstance` uses sockets on Linux and macOS and during headless launches on Windows when the previous instance has no main window. `Reload` uses the socket when the previous instance has no Windows main window.
* New `Clipboard` class (available from the `KS` module) covering everything the clipboard holds, not just text. `A_Clipboard`, `ClipboardAll()`, `ClipWait()` and `OnClipboardChange()` are unchanged and remain the AutoHotkey-compatible surface.
	+ There is one clipboard per session, so the class has no instances — every member is used directly, and `Clipboard()` raises an error.
	+ **Every getter returns `""` when the clipboard does not hold that content**, so `if (files := Clipboard.Files)` is the idiom.
	+ Typed content — the portable surface:
		+ `Clipboard.Text` (get/set): identical to `A_Clipboard`. Setting `""` clears the clipboard.
		+ `Clipboard.Image` (get/set): gets an `Image`; the setter accepts anything `Image(source)` does — an `Image`, a file path, a bitmap handle, or `"HBITMAP:n"`. `Image.FromClipboard()` is an alias of the getter.
		+ `Clipboard.Files` (get/set): an `Array` of paths. The setter publishes them with copy semantics.
		+ `Clipboard.Html` (get/set): the HTML **fragment**. On Windows the `CF_HTML` header is added on write and stripped on read, so what a script sets is what other applications paste.
		+ `Clipboard.Rtf` (get/set): RTF source.
	+ State:
		+ `Clipboard.IsEmpty`, `Clipboard.Clear()`.
		+ `Clipboard.Formats => Array`: every advertised format, under the names **this** platform uses (`"HTML Format"`, `"FileDrop"` on Windows; `"text/html"`, `"text/uri-list"` elsewhere). Deliberately not normalized — a script reading it is platform-specific by construction.
		+ `Clipboard.Has(Kind) => Boolean`: `Kind` is `"Text"`, `"Image"`, `"Files"`, `"Html"`, `"Rtf"`, or a platform-native format name.
	+ Raw access — the escape hatch, as non-portable as the format names themselves:
		+ `Clipboard.GetData(Format) => Buffer`: one format's bytes exactly as the platform stores them. This is how private/application formats (Excel's `Biff12`, Visual Studio's `MSDEVColumnSelect`) are read.
		+ `Clipboard.Set(Bag)`: publishes several formats in **one** transaction, so they coexist and the change fires once — `Clipboard.Set({ Text: "Hello", Html: "<b>Hello</b>" })`. Keys are kind names or native format names; values are a String, Buffer, Image, or Array of paths. A `Map` is accepted as well as an object, because an object-literal key must be an identifier and a name like `"HTML Format"` can only be spelled as a Map key.
	+ Save and restore: `Clipboard.All` (get/set) is the `ClipboardAll()` / `A_Clipboard := saved` pair spelled so the round trip is visible:
		```
		saved := Clipboard.All
		Clipboard.Text := "temporary"
		Clipboard.All := saved
		```
	+ Waiting and events:
		+ `Clipboard.Wait(Timeout?, WaitFor?)`: as `ClipWait`, and additionally accepts a kind name — `"Text"`, `"Any"`, `"Image"`, `"Files"`, `"Html"` or `"Rtf"`. `ClipWait` accepts those too.
		+ `Clipboard.OnChange(Callback, AddRemove := 1)` is an exact alias of `OnClipboardChange`, sharing its registry and `Callback(DataType)` contract.
	+ Platform notes: on a Wayland session driven through a shell extension (Cinnamon/Muffin) the compositor's selection source can advertise only one type, so `Clipboard.Set` and `ClipboardAll` restore a single, most-useful representation rather than every format.
* New debugging functions:
	+ `ShowDebug()`: Shows the main window and focuses the debug output tab.
	+ `ClearDebug()`: Empties the debug output tab. Text already sent to a debugger is unaffected.
* New `Crypt` class, holding hashing, key derivation, symmetric encryption and cryptographically secure random values (`#Import "Ks" { Crypt }`):
	+ A String or `StringBuffer` is taken as its **UTF-8** bytes, so a digest is the one any other tool prints for the same text. Pass an `Encoding` — the names `A_FileEncoding` takes — to use a different one, and note that a name which cannot be resolved raises rather than falling back. A `Buffer` is used as it stands; an open `File` is accepted by anything that hashes, but not by `Crypt.Encrypt`.
	+ A digest is returned as uppercase hexadecimal; compare digests case-insensitively, since the tool a checksum came from may print it in lowercase.
	+ `Crypt.Hash(Value, Algorithm := "SHA256", Encoding := "UTF-8") => String`: hashes with `MD5`, `SHA1`, `SHA256`, `SHA384`, `SHA512` or `CRC32`, spelled with or without the `-`. An open `File` is read as a stream and left at the position it was on.
	+ `Crypt.HashFile(Path, Algorithm := "SHA256") => String`: the same over a file, read as a stream so that its size does not matter.
	+ `Crypt.CRC32(Value, Encoding := "UTF-8") => Integer`: Calculates the CRC32 polynomial of an object. `Crypt.Hash(Value, "CRC32")` returns the same checksum as hexadecimal.
	+ `Crypt.Encrypt(Value, Key, Algorithm := "AES", Mode := "CBC", IV?, Encoding := "UTF-8") => Buffer` and `Crypt.Decrypt(...)` with the same parameters: symmetric encryption. `AES` is the only cipher so far and `Mode` is `CBC`, `ECB` or `CFB`; the cipher is a parameter rather than part of the method name so that another one is a value this accepts, not a new method.
		+ With *IV* omitted, each call draws a random 16-byte initialization vector and writes it in front of the ciphertext, where `Crypt.Decrypt` reads it back. Encrypting the same text twice therefore gives different results, which is the point: a fixed vector lets anyone holding the output see which encrypted values are equal. Supply *IV* only to match a format defined elsewhere — it is then used as it stands and is **not** written to the result, so `Crypt.Decrypt` needs the same one back.
		+ `Mode := "GCM"` **authenticates** as well as encrypts: an altered message is detected on decryption and raises, where a chaining mode would decrypt it to rubbish without complaint. Its nonce is 12 bytes rather than 16, and its authentication tag is appended to the result. Prefer it unless a format defined elsewhere dictates otherwise.
		+ `Mode := "CFB"` is CFB8, the feedback size .NET and Windows CNG both default to — not the CFB128 that OpenSSL's plain `-aes-256-cfb` means.
	+ `Crypt.RandomBytes(Count) => Buffer` returns cryptographically secure bytes for a vector, a salt or a key.
	+ `Crypt.PBKDF2(Password, Salt, Iterations := 600000, Length := 32, Algorithm := "SHA256", Encoding := "UTF-8") => Buffer` stretches a password into key material, which is what makes a passphrase usable as a key: `Crypt.Encrypt` otherwise takes the key exactly as it is given, zero-padded to the cipher's key size. *Algorithm* is `SHA1`, `SHA256`, `SHA384` or `SHA512` — .NET rejects `MD5` for derivation on every platform, so it is not offered. The salt need not be secret but must differ per password, and must be stored alongside whatever the key protects.
	+ `Crypt.SecureRandom(Min, Max) => Double`: Generates a secure cryptographic random number.
		+ Returns an `Integer` if neither argument is a `Double`. The range includes *Max*, as `Random`'s does.
	+ Data encrypted by the earlier `AES()` function does **not** decrypt with `Crypt.Decrypt` as it stands. That function derived its vector from the key instead of storing one, which is what made it deterministic, and that derivation has been removed. The vector it used was the first 16 bytes of SHA-1 over the 32-byte zero-padded key — with the key taken as UTF-16, since that was the old default encoding — so old data can still be read by rebuilding that vector and passing it as *IV* along with `Encoding := "UTF-16"`. The key padding, CBC mode and PKCS7 padding are otherwise unchanged.
* New file functions:
	+ `FileFullPath(Filename) => String`: Returns the full path to `Filename`.
	+ `FileCreateTemp() => String`: Creates an empty temporary file and return its full path.
* New math functions:
	+ `Sinh(Number) => Double`
	+ `Cosh(Number) => Double`
	+ `Tanh(Number) => Double`
* New RegEx functions:
	+ `RegExMatch()` and `RegExReplace()` of the `Ks:DotNet` module, which use the C# style regular expression syntax rather than PCRE2.
		+ `OutputVar` in `DotNet.RegExMatch()` will be of type `RegExMatchInfo`, and a miss stores an empty value, as in the global function.
		+ PCRE exceptions are not thrown when there is an error, instead C# regex exceptions are thrown.
		+ To learn more about C# regular expressions, see [here](https://learn.microsoft.com/en-us/dotnet/standard/base-types/regular-expressions).
		+ The following options are different from PCRE:
			+ `-A`: Forces the pattern to be anchored; that is, it can match only at the start of Haystack. Under most conditions, this is equivalent to explicitly anchoring the pattern by means such as `^`.
				+ -This is not supported, instead just use `^` or `\A` in your regex string.
			+ `-C`: Enables the auto-callout mode.
				+ -This is not supported. C# regular expressions don't support calling an event handler for each match. You must manually iterate through the matches yourself.
			+ `-D`: Forces dollar-sign ($) to match at the very end of Haystack, even if Haystack's last item is a newline. Without this option, $ instead matches right before the final newline (if there is one). Note: This option is ignored when the `m` option is present.
				+ -This is not supported, instead just use `$`. However, this will only match `\n`, not `\r\n`. To match the `CR/LF` character combination, include `\r?$` in the regular expression pattern.
			+ `-J`: Allows duplicate named subpatterns.
				+ -This is not supported.
			+ `-S`: Studies the pattern to try improve its performance.
				+ -This is not supported. All RegEx objects are internally created with the `RegexOptions.Compiled` option specified, so performance should be reasonable.
			+ `-U`: Ungreedy.
				+ -This is not supported, instead use `?` after: `*, ?, +, and {min,max}`.
			+ `-X`: Enables PCRE features that are incompatible with Perl.
				+ -This is not supported because it's Perl specific.
			+ ``` `a `n `r ```: Causes specific characters to be recognized as newlines.
				+ -This is not supported.
			+ `\K` is not supported, instead, try using `(?<=abc)`.
* New string functions:
	+ `ReplaceLineEndings(Str, EndOfLine?) => String`: Makes all line endings in a string (CR LF, CR, LF, form feed, NEL, U+2028 and U+2029) match `EndOfLine`, which defaults to `` `n `` on every platform.
* Window functions:
	+ `WinFromPoint(X, Y)`: Gets the window at a specific screen position. On macOS, all top-level windows use window-server IDs (`CGWindowID`); its return value and the window output from `MouseGetPos()` match `Gui.Hwnd` for a GUI owned by this script.
	+ `WinMinimizeAllUndo()`: Unminimizes top-level windows without clearing maximization; respects `DetectHiddenWindows`. Unlike AHK's shell undo, needs no preceding `WinMinimizeAll()` call.
* Keysharp-only members on AutoHotkey classes:
	+ They need no `#Import`, but AutoHotkey v2.1 does not define them, so a script using one is not portable to AutoHotkey.
	+ `Array`:
		+ As in AutoHotkey v2.1-alpha.35, `__Item`, `Get`, `Has`, `Delete`, `InsertAt` and `RemoveAt` require an integer index in v2.1 mode. A Float, including `1.0`, a float numeric string such as `"1.0"`, a nonnumeric string or an object raises `TypeError`. Integer strings remain accepted. v2.0 mode keeps truncating floating-point indices and its existing errors for invalid indices.
		+ All comparisons compare the actual underlying values, so `"1" != 1`.
			+ This differs from the comparison rules in conditional statements, but makes more sense when searching arrays.
		+ On an empty array, `Filter` and `Map` return an empty array and `FindIndex` and `IndexOf` return 0, whatever `StartIndex` is. On any other array, a `StartIndex` of 0 or whose absolute value exceeds the length throws.
		+ `Contains(Value) => Boolean`: Returns `true` if `Value` is contained in the array, else `false`.
		+ `Filter(Callback: (value [, index]) => Boolean, StartIndex := 1) => Array`: Applies a filter to each element of the array and returns a new array consisting of all elements for which `Callback` returned `true`.
		+ `FindIndex(Callback: (value [, index]) => Boolean, StartIndex := 1) => Integer`: Returns the index of the first element for which `Callback` returned `true`, starting at `StartIndex`. Returns 0 if `Callback` never returned `true`.
			+ If `StartIndex` is negative, the search starts from the end of the array and moves toward the beginning.
		+ `IndexOf(Value, StartIndex := 1) => Integer`: Returns the index of the first item in the array which equals value, starting at `StartIndex`. Returns 0 if value is not found.
			+ If `StartIndex` is negative, the search starts from the end of the array and moves toward the beginning.
		+ `Join(Separator := ',') => String`: Joins together the string representation of all array elements, separated by `Separator`.
		+ `Map(Callback: (value [, index]) => Any, StartIndex := 1) => Array`: Maps each element of the array, starting at `StartIndex`, into a new array where the mapping in `Callback` performs some operation.
			```
			lam := (x, i) => x * i
			arr := [10, 20, 30]
			arr2 := arr.Map(lam) ; [10, 40, 90]
			```
		+ `Remove(Value) => Boolean`: Removes the first occurrence of `Value` and returns `true` if one was found and removed, else `false`. Omitting `Value` removes the first element which has no value. A match is decided by `IndexOf`'s rule, which `Contains` uses too.
		+ `Sort(Callback: (a, b) => Integer) => this`: Sorts the array in place. The callback returns a negative number when `a` belongs before `b`, 0 when they are equal and a positive number otherwise; only the sign counts, and equal elements keep their order, as `Sort`'s callback does.
		+ `ToString() => String`: Returns the array as `[a, b, c]`, with strings quoted, a missing element as `unset` and an object element as the string its `ToString` method returns or, without one, its type name, and one whose `ToString` raises as `<ERROR>`, the error contained.
	+ `Buffer`:
		+ `__Item[]`: Indexer which can be used to read a byte at a 1-based offset.
			+ Throws an `IndexError` if the offset out of range.
		+ `Clone() => Buffer`: Returns a buffer of the same class and size holding a copy of the bytes, where AutoHotkey raises a `TypeError`.
	+ `Func`:
		+ `IsClosure`, `IsMethod` and `Params` expose Keysharp function metadata.
	+ `InputHook`:
		+ `KeyOpt("{All}", ...)` affects keyboard input only. Keysharp adds composable `{Keyboard}` and `{Mouse}` (buttons and wheels); mouse movement uses `VisibleMouseMove`.
		+ On macOS, either Option key, alone or with Shift, can produce text without `M`; combinations with Control or Command require `M`.
	+ `Map`:
		+ Float keys remain Float keys in both compatibility modes, distinct from Integer and String keys: `1`, `1.0` and `"1.0"` can identify separate entries. AutoHotkey converts Float keys to String in v2.0 mode and rejects them with `TypeError` in v2.1-alpha.35's v2.1 mode.
		+ `ToString() => String`: Returns the map as `[key: value, ...]`, its keys and values formatted as `Array.ToString()` formats elements.
	+ `Object`:
		+ `Clone()` also copies array elements and map entries into independent storage; contained objects remain shared. AutoHotkey raises `TypeError` for `Object.Prototype.Clone.Call(ArrayOrMap)`.
	+ `String`:
		+ `Length`: The number of characters in the string.
		+ `StartsWith(Token [, CaseSense]) => Boolean` and `EndsWith(Token [, CaseSense]) => Boolean`: Determines whether the string begins or ends with a given string.
* Modified/extended accessors:
	+ `A_EventInfo` is not limited to positive values when reporting the mouse wheel scroll amount.
		+ When scrolling up, the value will be positive, and negative when scrolling down.
* New accessors:
	+ All of these live in the `KS` module, so a script must import the ones it uses: `#import KS { A_DirSeparator }`.
	+ `A_PeekFrequency` gets or sets the current thread's message-check interval in milliseconds.
	+ `A_ClipboardTimeout` can be used at any point in the program to get or set the value normally specified by `#ClipboardTimeout`.
	+ `A_DefaultHotstringCaseSensitive` returns the default hotstring case sensitivity mode.
	+ `A_DefaultHotstringConformToCase` returns the default hotstring case conformity mode.
	+ `A_DefaultHotstringDetectWhenInsideWord` returns the default hotstring word detection mode.
	+ `A_DefaultHotstringDoBackspace` returns the default hotstring backspacing mode.
	+ `A_DefaultHotstringDoReset` returns the default hotstring resetting mode.
	+ `A_DefaultHotstringEndCharRequired` returns the default hotstring ending character mode.
	+ `A_DefaultHotstringEndChars` returns the default hotstring ending characters.
	+ `A_DefaultHotstringKeyDelay` returns the default hotstring key delay length in milliseconds.
	+ `A_DefaultHotstringNoMouse` returns whether mouse clicks are prevented from resetting the hotstring recognizer because `#Hotstring NoMouse` was specified.
	+ `A_DefaultHotstringOmitEndChar` returns the default hotstring ending character replacement mode.
	+ `A_DefaultHotstringPriority` returns the default hotstring priority.
	+ `A_DefaultHotstringSendMode` returns the default hotstring sending mode.
	+ `A_DefaultHotstringSendRaw` returns the default hotstring raw sending mode.
	+ `A_DirSeparator` returns the directory separator character which is `\` on Windows and `/` elsewhere.
	+ `A_GuiTheme` gets/sets the application-wide GUI theme. Accepted values are `Classic`, `System`, and `Dark`. `System` selects the operating-system theme; Eto follows later system-theme changes, while WinForms resolves the setting when it is applied. On Linux and macOS, `Classic` selects Eto's light theme.
	+ `A_KsCorePath` provides the full path to the Keysharp.Core.dll file. An executable built by `--compile:exe` carries that file inside itself, so there it names a path in the executable's folder where no file is, which Keysharp's icon functions still read.
	+ `A_LoopRegValue` which makes it easy to get a registry value when using `Loop Reg`.
	+ `A_MaxThreads` returns the value `n` specified with `#MaxThreads n`.
	+ `A_NoTrayIcon` returns whether the tray icon is hidden, including when its startup state was selected by `#NoTrayIcon` or `#TrayIcon`.
	+ `A_NowMs`/`A_NowUTCMs` returns the current local/UTC time formatted to include milliseconds like so "YYYYMMDDHH24MISS.ff".
		+ These can be used with `DateAdd()`/`DateDiff()` using `"L"` for the `TimeUnits` parameter.
	+ `A_RealThread` is the real OS thread the current pseudo-thread runs on, as a `RealThread` object.
		+ On the main thread it is literally the same object as `RealThread.Main`, so `A_RealThread == RealThread.Main` is the test for "am I on the main thread". See the `RealThread` class under *New classes*.
	+ `A_Thread` is the current pseudo-thread as a `Thread` object.
		+ Every per-pseudo-thread fact is a property on the object rather than its own importable global, so the surface extends without new names. See the `Thread` class under *New classes*.
		+ There is exactly one object per pseudo-thread, so "is this the one I am in" is `thr == A_Thread`.
	+ `A_WinActivateForce` returns whether the forceful method of activating a window is in effect because `#WinActivateForce` was specified.
	+ `A_Timers` returns a snapshot `Array` of live `Timer` objects for enabled timers on the calling real thread, in registration order.
	+ `A_Modules` returns a `Map` of every module object to its qualified name, such as `Parent:Child`: the script's own, nested ones included, and the built-in ones.
* New classes:
	+ `Timer`: Nonconstructible, read-only metadata shared by `A_Timers` and `A_EventInfo` for one timer lifetime. Exposes `Callback`, `Period`, `Priority`, `RealThread`, `Elapsed`, `InProgress` and `EndReason`; control remains with `SetTimer`.
	+ `Audio`: Cross-platform polyphonic playback, device discovery and endpoint control. Import with `#Import Ks { Audio }`. The AutoHotkey `Sound*` functions retain their fuzzy device selector and monophonic playback.
		+ `Audio.Clip` is an immutable decoded sound, from `Audio.Load(path)` or `Audio.FromPcm(buffer, rate, channels, format)`. `FromPcm` copies the bytes synchronously, so the caller may reuse its `Buffer` immediately. Only WAV is decoded without a platform codec; `Audio.IsFormatSupported()` reports what this host can actually decode, and every other container is refused by name rather than played as noise.
		+ `Audio.Output` is an explicit mixer and one native stream. `Open()`, `Prepare(clip)` and then `Play(clip)` — after preparation a play performs no decode, resample or blocking call, so it is safe to call from a frame timer. `VoicePolicy` is `"Oldest"`, `"RoundRobin"` or `"Reject"`, and `StopAll()` silences every voice immediately. One script may hold 16 outputs open. `Close()` releases one at once; an output nothing references is closed only when it is collected.
		+ `Audio.Play(source)` is the one-line convenience: it plays a clip or a path through a hidden per-script output and raises rather than returning blank, since a convenience call has nowhere to report a bounded refusal.
		+ Every admitted play returns a stable `Audio.Playback` with `Volume`, `Pan`, `Loop`, `Mute`, `PositionMilliseconds`, `Peak`, `Pause`, `Resume` and `Stop`. Its identity never rebinds, so a handle kept after its voice was stolen controls nothing rather than controlling a stranger. A bounded refusal from `Audio.Output.Play` is a blank return; callers who do not need control ignore the result.
		+ `Audio.Devices` returns an Array of `Audio` endpoint snapshots with completed descriptive metadata and live volume, mute and status controls. Filter by `Kind` (`"Output"` or `"Input"`) and `IsDefault`. Device selectors accept an `Audio` instance, an exact `Id`, a unique exact `Name`, or blank for the default; names are case-insensitive, IDs are case-sensitive.
		+ `Status` is `"Running"`, `"Idle"`, `"Unknown"` or `"Missing"`; `IsRunning` is true only for a live stream, including a silent one. An unavailable backend does not establish removal. `Refresh()` updates the endpoint snapshot in place.
		+ `Audio.OnDeviceChange(Callback, AddRemove := 1, Kind := "All")` calls `Callback(Change, Device)` for `"Added"`, `"Removed"`, `"Changed"` and `"DefaultChanged"`. `Kind` is `"Output"`, `"Input"` or `"All"`; re-registering a callback updates its filter in place. `Audio.Sessions()` and `Audio.SetApplicationVolume()` control other applications where the platform has a per-application model; `Audio.Meter` gives native level observation an explicit lifetime; `Audio.Recorder` captures a microphone or system output to a WAV file or to memory.
		+ Levels are 0 through 100 and pan is -100 through 100, matching `SoundSetVolume` rather than the 0..1 the platform APIs use. Out-of-range input raises a `ValueError` rather than being clamped. Unavailable optional properties read as `""` in v2.0 mode and unset in v2.1 mode. Observed zero peaks and zero counters remain values. An unsupported capability raises an `OSError` naming what the host is missing.
		+ Optional properties include `Session.Device`, `ProcessId`, `ProcessName` and `DisplayName`; unresolved `Device` and unavailable `Peak` on output, playback and recorder objects; output `SampleRate`, `Channels`, `LatencyMilliseconds` and `Error`; playback `DurationMilliseconds` and `PositionMilliseconds`; meter `Target`, `Peak` and `Error`; recorder `Path`, `Error` and `Result`; and the unused member of `Recording.Clip`/`Path`. Required identity, status, counters and Boolean predicates keep their declared values.
		+ Platform support: Windows uses WASAPI and is verified on hardware. The Linux libpulse backend compiles and has been exercised against a real PulseAudio server for enumeration, playback and recording, though its volume, session and meter paths have not; the macOS AudioQueue backend compiles against the audio contracts but has never been run. macOS has no public per-application audio model, so `Audio.IsSessionControlSupported` is false there.
	+ `App`: The running application — its identity, its invocation and its exit state. Available from the `KS` module: `#Import Ks { App }`, or `#Import Ks` and then `Ks.App`.
		+ `#App` declares what must be fixed before the application starts; `App` reports the application while it runs. Where they name the same fact, `App` reads the running assembly, not the declaration — normally the same string, but not under a host that supplies its own. Several application facts are AutoHotkey's and keep their `A_` names; several `#App` keys have no script-visible runtime reader at all.
		+ Every member is read-only. `Name`, `Title`, `Description`, `Configuration`, `Company`, `Product`, `Copyright` and `Trademark` are the assembly metadata the matching `#App` key sets, and `Version` is its assembly version — two to four components from 0 to 65534, so never a semver prerelease tag. `A_AhkVersion` is the AutoHotkey compatibility level targeted and `A_KsVersion` is the engine build; `App.Version` is your application's.
		+ An undeclared assembly attribute returns `""` in v2.0 mode and unset in v2.1 mode. In v2.1, use `IsSet(App.Company?)` to check whether the assembly supplies it; `HasOwnProp` reports the property even when no value is available. An explicitly supplied empty attribute remains an empty string. `App.Name` is an identity: without the key it is the script's file name without its extension and is never blank.
		+ `App.Title` is assembly metadata, not the default dialog or window title, which remains `A_ScriptName`.
		+ `App.CommandLine` is the *process's* invocation: the host executable followed by every argument. In an interpreted run token 0 is the Keysharp executable and any engine switches precede the script path, so it is not the script's own input — that is `A_Args`.
		+ `App.ExitReason` and `App.ExitCode` report an exit in progress to code that is **not** an `OnExit` callback — a `__Delete`, a timer, a library — and stay readable through the whole teardown. `ExitReason` is unavailable when nothing is exiting or a callback cancels an exit: `""` in v2.0 mode and unset in v2.1 mode. Inside a callback the pending code for that exit is the callback's second parameter, which remains the authority; `App.ExitCode` reports the status currently armed, including zero.
		+ The `#App` keys `Icon`, `TrayIcon`, `GuiTheme`, `ConsoleApp`, `ErrorStdOut`, `SingleInstance`, `HookMutexName`, `ApplicationId` and `Files` are deliberately absent: each either already has a live spelling that would disagree with the declared one, or is a build decision with no runtime state to report.
	+ `Base64`: Converts between binary data and Base64 text. Available from the `KS` module: `#Import "Ks" { Base64 }`.
		+ `Base64.Encode(Value [, Encoding := "UTF-8"]) => String`: Converts a `Buffer` — or a string or `StringBuffer`, taken as its **UTF-8** bytes unless another `Encoding` is named — to Base64 text.
		+ `Base64.Decode(Text) => Buffer`: Returns the bytes Base64 text stands for. Text which is not well-formed Base64 raises a `ValueError`.
	+ `Url`: Percent-encoding, as URLs and form bodies use it. Available from the `KS` module: `#Import "Ks" { Url }`. Named `Url` rather than `Uri` because the CLR's own `Uri` is reachable through `Clr` and the two should not collide.
		+ `Url.Encode(Text [, Encoding := "UTF-8"]) => String`: Percent-encodes everything outside the RFC 3986 unreserved set (`A-Z a-z 0-9 - . _ ~`), which is what a path segment, a query value and a form field each need. A space becomes `%20` and never `+`, since `+` means a space only inside a form body and would corrupt a path or a query value. Escaping is per byte, so `Url.Encode("ä")` is `%C3%A4` by default and `Url.Encode("ab", "UTF-16")` is `a%00b%00`.
		+ `Url.Decode(Text [, Encoding := "UTF-8"]) => String`: Resolves percent-escapes. A `%` which is not followed by two hexadecimal digits stands for itself, since a real URL commonly carries one, and `+` stands for itself for the same reason it is never produced.
		+ There is no query-string builder: with these, one is `"?q=" Url.Encode(q)`.
	+ `Boolean`: The type of a truth value, extending `Integer`. Available from the `KS` module.
		+ Every built-in operator that yields a truth value yields a `Boolean` (a custom operator may return any set value): a comparison (`a > b`, `a = b`, `a != b`), a negation (`!a`), and `Map.Has()`. The `true` and `false` keywords are `Boolean` values too.
		+ It behaves as the Integer 1 or 0 everywhere: `Type()` reports `"Integer"`, `x is Integer` is true, it compares equal to 1 and 0, it does arithmetic as one, and it converts to `"1"` and `"0"`. AutoHotkey v2 has no boolean type and the global namespace is AutoHotkey's, which is why the name is in `KS` rather than global — but only the *name* needs the import, never the values.
		+ `x is Boolean` is the only thing that distinguishes one from an ordinary Integer, and `Ks.Json.Encode` is the one place the distinction is visible in output: a `Boolean` is written as JSON `true`/`false` where the Integer 1 is written as `1`.
			```
			#Import "Ks" { Boolean, Json }
			Type(1 > 0)              ; "Integer"
			(1 > 0) is Boolean       ; 1
			(1 > 0) is Integer       ; 1
			1 is Boolean             ; 0
			Json.Encode(Map("ok", 1 > 0))   ; {"ok":true}
			Json.Encode(Map("ok", 1))       ; {"ok":1}
			```
		+ `Boolean(Value) => Boolean`: converts a value, deciding it exactly as `if` would — `Boolean("")` and `Boolean("0")` are false, `Boolean("x")` and `Boolean([])` are true. An unset value raises, as `if` on an unset variable does.
	+ `Clr`: Experimental CLR interop with regular AutoHotkey syntax, meaning easy access to CLR libraries.
		+ `Clr.Load(AssemblyOrPath)` loads a CLR assembly from a dll file or assembly name, and returns a `Clr.Assembly` or `Clr.Namespace` object. Example: `System := Clr.Load("System")`
			+ `Clr.Namespace` can be accessed with property access syntax to get namespaces and types (`Clr.Type`). Example: `linq := System.Linq.Enumerable`
			+ `Clr.Type` may be accessed for static methods/properties, or called to create a new `Clr.Instance`.
			+ `Clr.Instance` may be accessed with normal AutoHotkey syntax for properties, methods, and indexer access. Example: `linq.Where(nums, isOdd)`
			+ Basic type marshalling between AutoHotkey and CLR is supported (including function objects), more complicated types may not currently work.
			+ A script function handed to a CLR API runs on the script thread that created it, in its own pseudo-thread, so `A_*` values, `Critical` and GUI access all behave normally and an error in it is reported rather than killing the process. One the CLR invokes on its own thread — `Parallel.ForEach`, PLINQ, `Task.Run` — is therefore queued rather than run in place, and the CLR caller receives the return type's default value instead of the script's answer. A comparer or predicate passed into a synchronous call still runs inline and still returns normally.
			+ An enum-typed parameter or property takes a plain Integer, since a script has no enum type: `File.SetUnixFileMode(path, 0x180)`. The value does not have to be a declared member, so a flag combination can be built in script with `|`. The member itself works equally well when fetched through `Clr` (`System.StringComparison.OrdinalIgnoreCase`), and an enum coming back from CLR stays a wrapped member rather than widening to an Integer — take its name with `.ToString()`. A value with no numeric reading raises a `TypeError`, as it does for any other integral parameter.
			+ A `Buffer` or any object exposing numeric `Ptr` and `Size` properties passed to a `byte[]` parameter, property or field arrives as a copy of its bytes: `System.Convert.ToBase64String(buf)`. The CLR code receives a new array, so writes to it never reach the source. `Span<byte>` and `ReadOnlySpan<byte>` parameters view the original storage directly. The `byte[]` overload is preferred over a span overload. The same rules apply at the `#CSharp` boundary. Invalid generic signatures raise a `ValueError`.
		+ `Clr.GetNamespaceName(Namespace)` returns the full internal name of the namespace wrapped by a `Clr.Namespace`.
		+ `Clr.GetTypeName(Type)` returns the full internal name of the type wrapped by a `Clr.Type`.
		+ `Clr.GetType(TypeName)` returns the `Clr.Type` for a full type name, and raises an `Error` for a name it cannot resolve.
		+ `Clr.Wrap(Value)` returns any value as an ordinary `Ks.Clr` object, so its own full CLR surface is reachable late-bound. This is how a `Map` and an `Array` reach theirs — a `Map` is a CLR `IDictionary<object, object>` and an `Array` an `IList`, so a CLR API declaring one accepts them directly. The result is always a view over the value itself, and wrapping something already wrapped is the identity.
		+ To reach the .NET object a built-in is a facade over, call that type's own `ToClr()`. It exists only on the types which have one, so its presence is the signal that there is a native object behind the class: `Ks.Task` (the underlying CLR task), `Gui`, `Gui.Control` and `Menu` (the backing toolkit object, whose concrete type is platform-dependent and unspecified), `Ks.Http` and `Ks.Http.Response` (the `HttpClient` and `HttpResponseMessage`), `Ks.Image` (the live underlying bitmap, with pending work materialized; stale after the next transform or `Destroy`), and `Ks.Audio` and `Ks.Audio.Session` (the platform's own object, or an `OSError` where the platform has none). `ToClr()` is a deliberate escape hatch: work done through the result bypasses the owning class's own state and event wiring.
		+ Inline C# (`#CSharp`) holding a `Clr.Instance` reads the raw wrapped object from its `Native` property. Script member access on a wrapper always dispatches to the wrapped object, so `Native` is unreachable from script.
		+ Managed libraries can call `Keysharp.Runtime.Script.TheScript.RegisterKeyStateProvider(Provider)` with a `Keysharp.Components.Input.IKeyStateProvider` for subsequent `GetKeyState` and `KeyWait` keyboard/mouse-button queries, including `#HotIf`. Load and configure the library through `Clr.Load` or `#Package`, optionally using a `#CSharp` adapter; use `#Startup` to register it before capability checks and hotkey setup. Registration transfers ownership to the script and returns an `IDisposable` handle which restores native queries when disposed; returning false from `TryGetKeyState` requests native fallback for one query. See [managed key-state providers](https://keysharp-org.github.io/KeysharpDocs/lib/Clr.htm#KeyStateProvider) for the contract, lifetime and deployment.
	+ `Font`: A font as a value object, carrying the same information `Gui.SetFont(Options, FontName)` takes but addressable one property at a time. Available from the `KS` module: `#Import "Ks" { Font }`.
		+ `Font(Options := "", Name := "")` takes SetFont's two arguments in SetFont's order, so an existing call converts by moving its arguments across.
		+ Properties: `Name`, `Size`, `Color`, `Weight`, `Quality`, `Bold`, `Italic`, `Underline`, `Strike`. Each is independently optional and reads as `""` in v2.0 mode and unset in v2.1 mode when unspecified. Explicit false styles and black text remain specified. `Bold` is `Weight` viewed as a boolean (reading is `Weight >= 700`, writing sets 700 or 400).
		+ `Options` renders the font back into a SetFont option string containing **only** the properties that are set — a font that names nothing but a family yields `""`. The family is not part of it, because SetFont takes the name separately: `SetFont(f.Options, f.Name?)`. A `norm` is emitted first when some style is explicitly off, since that is the only way an option string can turn one off.
		+ `Font.UiDefault` queries the desktop interface font; `Font.GuiDefault` describes a new GUI's font. `Font.Emoji` selects the preferred installed emoji family or falls back to the interface font. Each read returns an independent object with size and styles when native lookup succeeds; before toolkit initialization it may contain only a fallback family. On Linux, an unavailable GTK theme family resolves to Pango's installed substitute. These selections do not set text color.
		+ `Font.Monospace` is the platform's fixed-pitch family — the first of the usual candidates that is actually installed.
		+ `Font.Exists(name)` reports whether a family is installed, and `Font.Families` lists them. The native macOS system family is included even when AppKit omits it from its public enumeration, so a GUI or control can switch back to `Font.UiDefault.Name`. Worth asking: a missing family renders silently in a fallback face, so nothing else will tell you.
		+ Two fonts describing the same thing compare equal, so `f1 = f2` works on value rather than identity. The family compares case-insensitively.
		+ Size must be finite, positive and fit native precision; Weight is an integer from 1 to 1000, and Quality from 0 to 5. Color is opaque RGB. A missing GUI family preserves the current family. macOS GUI sizes round to whole native points after 96/72 scaling; for example, size 14 reads back as 14.25.
		+ GUI/image weights below 700 render as normal, otherwise bold; Windows RichEdit preserves numeric weights. On Windows, Quality controls both GUI fonts and image text. Linux and macOS accept and ignore Quality; per-range RichEdit formatting raises Error for a non-default Quality on every platform.
		+ `Options` emits `norm` to clear a style, resetting all styles. Pass the Font object directly in the options position to preserve unspecified styles.
		+ `Gui.FontHandle` is a read-only native handle describing the current GUI font: an HFONT on Windows, a `PangoFontDescription*` on Linux and an `NSFont*` on macOS. It is borrowed: do not free it or retain it across font changes or GUI destruction. Repeated reads return the same handle until the font changes; a colour-only `SetFont` keeps it.
		+ `Font` can be extended: `class MonoFont extends Font { __New() => super.__New("s10", "Consolas") }`.
		+ `Gui.Font` and `Gui.Control.Font` get and set a `Font`. Reading returns a detached **snapshot**: mutating it changes nothing until it is assigned back, and one `Font` can be handed to any number of controls without aliasing them together. Assigning applies only the properties the font actually sets, including an explicit false style without resetting unrelated styles. `SetFont` also accepts a Font in its options position; an explicit font name overrides the object's Name.
			```
			#Import "Ks" { Font }
			f := MyGui.Font          ; detached copy
			f.Size := 14
			f.Bold := true
			MyGui.Font := f          ; now it applies
			MyCtrl.Font := Font("s20 italic cBlue", "Georgia")
			```
		+ `Image`'s text calls take a `Font` in the options position, supplying its font attributes and seeding `DrawText`'s colour argument when omitted. An explicit font-name argument overrides the object's family and must be a string.
			```
			img.DrawText("hi", 10, 10, , Font("s14 bold cRed", "Verdana"))
			sz := img.MeasureText("hi", Font.Monospace)
			```
	+ `HashMap`: Extends `Map` without sorting before enumeration, so its enumeration order is unspecified.
	+ `Http`: HTTP requests. Available from the `KS` module: `#Import "Ks" { Http }`. Either the static shortcuts, which share one stateless client, or a session — `Http(Options)` — which carries default headers, credentials and a cookie jar across its own requests.
		```
		class Http
		{
			static Get(Url [, Options])            => Http.Response
			static Post(Url [, Body, Options])     => Http.Response
			static Request(Method, Url [, Body, Options]) => Http.Response
			static Download(Url, Path [, Options]) => Http.Response   ; straight to a file
			static GetAsync / PostAsync / RequestAsync / DownloadAsync   ; the same four, returning a Task
			__New([Options])                       ; a session
			Headers => Map                         ; live session defaults, all four readable and writable
			Timeout => Number                      ; seconds; -1 waits indefinitely
			BaseUrl => String
			OnData  => Func                        ; "" when there is none
			Get / Post / Request / Download / *Async ; as above, through this session
			Close()                                ; release this session's connections
			ToClr()  => Any                        ; the underlying HttpClient
		}
		class Http.Response
		{
			Status     => Integer                  ; 200
			StatusText => String                   ; "OK"
			IsSuccess  => Boolean                  ; 2xx
			Headers    => Map                      ; case-insensitive, response and content headers together
			Text       => String                   ; decoded per the response charset, else UTF-8
			Body       => Buffer                   ; the raw bytes
			Url        => String                   ; where the response came from, after redirects
			Json()     => Any                      ; the same as Json.Decode(Text)
			ToClr()    => Any                      ; the underlying HttpResponseMessage
		}
		```
		+ **A non-2xx status is not an error.** The server answered, and the body of a failed request is usually where the reason is; `IsSuccess` is the test. What does raise:
			+ an `OSError` when the request never reached a reply — the host does not resolve, the connection is refused or drops, TLS fails;
			+ a `TimeoutError` when nothing arrives within `Timeout`;
			+ a `ValueError` for an empty or non-absolute URL that no `BaseUrl` completes, a scheme other than http and https, an unusable method, header, proxy or option value, an unrecognized option key, a session option given per request, and `Handler` given alongside the options it would override;
			+ a `TypeError` for a `Body` that is an object other than a `Buffer`, `Headers` that is not a `Map`, an `OnData` that is not callable, or a `Handler` that is not an `HttpMessageHandler`;
			+ an `Error` when a session has been closed, or when `OnData` stopped the transfer — the task is canceled, and the synchronous form raises what `Await` raises for canceled work.
		+ Options are given as a `Map` or an object, with **PascalCase** keys. An unrecognized key raises a `ValueError` rather than being ignored, so a typo is reported where it is written.
			+ `Headers`, `Timeout`, `OnData` and `BaseUrl` may be given per request or as session defaults, and a session reads and writes each of them back as a property. A request's own value wins, and `Headers` merges key by key — a request value of `""` removes a header for that request.
			+ `Body` and `Json` describe **one** request, so giving either to `Http(Options)` raises.
			+ `Auth`, `Proxy`, `IgnoreCertificateErrors` and `Handler` configure the connection, which .NET freezes once a request has been sent, so giving one **per request** raises.
			+ `Headers`: a `Map` of header names to values, compared case-insensitively as HTTP compares them. `Content-Type` is applied to the body, and a request with no body ignores every `Content-*` name because there is nothing to describe; every other name is sent as given, including one .NET's own parser would refuse. Unless it is overridden a request carries `User-Agent: Keysharp/<version>`, which `""` removes like any other header.
			+ `Body`: a String, sent as UTF-8 `text/plain`, or a `Buffer`, sent as `application/octet-stream`. Any other object raises a `TypeError`, since it would otherwise be stringified into the request. `Post(Url, Body)` and `Request(Method, Url, Body)` take the same thing positionally.
			+ `Json`: any value, encoded with `Json.Encode` and sent as `application/json`. Giving both `Body` and `Json` raises, since each *is* the body.
			+ `Timeout`: a positive number of seconds, default 30, or `-1` to wait indefinitely; anything else raises. It bounds the wait for the response headers and then each further piece of the body — an **idle** timeout, not a total one, so a slow large download is not cut off while a dead connection still is.
			+ `OnData`: see below.
		+ The connection options:
			+ `Auth`: `[User, Password]`, or the documented string `"Default"` for the logged-in user's credentials. The server's challenge then selects Basic, Digest, NTLM, Negotiate or Kerberos — which is also the only way to reach the latter two. An API that answers with something other than a 401 challenge never gets asked, so preemptive Basic is `Headers` with `"Basic " Base64.Encode(user ":" password)`.
			+ `Proxy`: a proxy URL, with credentials in the usual `http://user:pass@host:port` userinfo form. `""` forces a direct connection; omitting it uses the system proxy.
			+ `IgnoreCertificateErrors`: accepts any server certificate, for a self-signed host on a private network.
			+ `Handler`: an `HttpMessageHandler` built through `Clr`, used as-is. Client certificates, TLS version pinning, a custom validation callback, redirect policy, connection limits and HTTP/2 settings are all reachable this way rather than through options of their own. It **is** the connection, so giving `Auth`, `Proxy` or `IgnoreCertificateErrors` with it raises rather than silently doing nothing, and a handler the script built is not disposed by `Close`.
		+ `OnData(Chunk, Received, Total)` receives the body as it arrives, so a large response never has to be a large script value. `Chunk` is a `Buffer`, `Received` counts the bytes so far, and `Total` is the declared length or `-1` when the server declares none. Bytes accumulate for about 100 ms, or up to 1 MB, before each call — the two bounds keep the callback rate off a fast link and the chunk size off a slow one, without ever dropping a byte. Since the body went to the callback, `Body` and `Text` on the response are then empty.
			+ It runs as a pseudo-thread on the script thread that asked for the request, so `A_*`, GUI access and error reporting all behave normally, and the transfer waits for it — which is what keeps memory bounded. The wait does not occupy a thread, and the idle `Timeout` is not charged for the callback's own runtime, so a slow callback is never reported as a dead server. It is admitted unconditionally, as a message AutoHotkey *sends* rather than posts is: `Critical`, an exhausted `#MaxThreads` and a higher-priority thread neither delay it nor lose it, because the transfer is already waiting on it and a synchronous request would otherwise be waiting on the very thread that has to serve it. As with any callback, it may declare fewer than three parameters.
			+ **Returning a non-zero Integer stops the transfer**, as it prevents an exit from `OnExit`. The task is then canceled, and the synchronous form raises what `Await` raises for canceled work. Take care with a fat arrow, whose value is its last expression: `(chunk, *) => f.RawWrite(chunk)` returns the byte count and therefore stops after the first chunk. Write `(chunk, *) => (f.RawWrite(chunk), 0)`.
		+ `Http.Download(Url, Path [, Options])` fetches straight to a file, carrying the session's headers, credentials and timeout — which the global `Download` cannot. The file is the body's sink, so giving `OnData` with it raises; a session's `OnData` default belongs to that session's other calls and is simply not applied here. An error page is a body like any other, so a non-2xx status is saved and `IsSuccess` is the test before trusting the file. The file is opened only once the response headers arrive, so a request that never reaches a reply leaves an existing file alone, and the `Response` it returns carries the status and headers with an empty `Body`. The global `Download` is the same thing with AutoHotkey's signature and its `ftp` support. Streaming to any other sink is `OnData`:
			```
			#Import "Ks" { Http, Url }

			r := Http.Get("https://api.github.com/search/issues?q=" Url.Encode("repo:x/y is:open"))
			if r.IsSuccess
			    MsgBox r.Json()["total_count"]

			api := Http({BaseUrl: "https://example.com/api/", Headers: Map("Authorization", "Bearer " token)})
			api.Post("items", , {Json: {Name: "x"}})       ; session headers and cookies apply
			Await(api.GetAsync("items")).Text

			f := FileOpen("big.iso", "w")
			Http.Get(url, {OnData: (chunk, got, total) => (f.RawWrite(chunk), pb.Value := 100 * got / total, 0)})
			f.Close()
			```
		+ There is no WebSocket, HTTP server, multipart body, cookie inspection or retry policy. `System.Net.WebSockets` and `System.Net.Sockets` are reachable through `Clr` on every platform.
	+ `Json`: Converts between JSON text and script values. Available from the `KS` module: `#Import "Ks" { Json }`, then `Json.Encode(Value)` and `Json.Decode(JsonText)`.
		+ `Json.Encode(Value [, Indent, NullValue]) => String`: Returns the JSON text for a script value.
			+ A `Map` becomes a JSON object, an `Array` becomes a JSON array, and any other object contributes its own value properties (a dynamic property is skipped rather than invoked, because encoding a value must not run script code). A `Map` enumerates in sorted key order, so encoding one sorts its keys and the same map always produces the same text regardless of insertion order.
			+ `Indent` follows the convention of JavaScript's `JSON.stringify` and Python's `json.dumps`: omitted, `""` or `0` writes the compact single-line form (the default); a number writes that many spaces per level; a string of spaces **or** of tabs is used as the indent unit itself, as in ``Json.Encode(Value, "`t")``. The widest indent is 127; a mix of spaces and tabs, or any other string, raises a `ValueError`.
			+ Indented output separates lines with a single line feed on every platform — deliberately not the platform line ending, so that the same value always produces the same bytes and a hash taken over encoded JSON (a lock file, a cache key) is not host-dependent.
			+ Quotes are escaped but non-ASCII text is not, so `Json.Encode("äöü")` is `"äöü"` rather than a run of `\uXXXX` escapes.
			+ A reference cycle, or nesting deeper than 128 levels, raises a `ValueError`. Two distinct but equal containers are not a cycle.
		+ `Json.Decode(JsonText [, CaseSense := true, NullValue])`: Returns the script value for JSON text.
			+ A JSON object becomes a `Map` and a JSON array becomes an `Array`. An integral number becomes an `Integer`, and anything else — including a value too large for a 64-bit integer — becomes a `Float`.
			+ `CaseSense` is the case sensitivity given to **every** `Map` in the result, spelled as for `Map.CaseSense`: `true` (the default, matching `Map()`), `false`, or `"Locale"`. It has to be chosen here because `Map.CaseSense` cannot be assigned once a map holds entries. With `false`, keys differing only in case collapse into a single entry, as they do in any case-insensitive `Map`.
			+ Trailing commas and `//` and `/* */` comments are accepted, because hand-written configuration files commonly carry them. Everything else follows the JSON grammar; malformed text, or nesting deeper than the 128 levels `Encode` also allows, raises a `ValueError`.
		+ A `Boolean` — the `true` and `false` keywords, or any comparison, negation or `Map.Has()` result — is written as JSON `true`/`false`, where the Integer 1 or 0 is written as a number. That is what makes booleans survive a round trip, and `x is Boolean` is what tells the two apart in a decoded document.
		+ Nulls: JSON has a `null`; the language has no value a container can hold for it. With no marker a JSON `null` decodes to **unset**, which means what `unset` means everywhere else — a `Map` key is simply absent, and an `Array` element is a hole that keeps the array's `Length`.
			+ So `Json.Decode('{"a":null,"b":""}')` gives a Map with only `b`, and `Json.Decode('[1,null,3]')` gives a 3-element Array whose element 2 is a hole. `Has()` is the test, and a `null` no longer collides with an empty string.
			+ `NullValue` overrides that on `Decode` — it is what a JSON `null` becomes — and on `Encode` it is the value written back out as `null`. Supply the same marker to both to tell a `null` apart from an *absent* key, which is the one distinction unset cannot carry.
			+ `Encode` has no default marker, because defaulting it to anything would silently turn every occurrence of that value into a null.
			+ An object marker is matched by identity, so it cannot collide with data; any other value is matched by value, which is a caller deliberately nominating every occurrence of it.
			```
			#Import "Ks" { Json }
			NULL := Object()

			Json.Decode('{"a":null}').Has("a")            ; 0 — the key is simply not there
			Json.Decode('[1,null,3]').Length              ; 3 — element 2 is a hole

			cfg := Json.Decode(FileRead("config.json"), caseSense: false, nullValue: NULL)
			if (cfg["Timeout"] == NULL)
				cfg["timeout"] := 30       ; the key lookup is case-insensitive
			FileOpen("config.json", "w").Write(Json.Encode(cfg, 2, NULL))

			Json.Encode(Map("a", NULL))            ; {"a":{}} — no marker, so it is just an object
			Json.Encode(Map("a", NULL), , NULL)    ; {"a":null}
			```	+ `StringBuffer`: Can be used for passing string memory to `DllCall()` which will be written to inside of the call.
		+ There are two methods for creating a `StringBuffer`:
			+ `StringBuffer(str := "") => StringBuffer`: Creates a `StringBuffer` with a string of `str` and a capacity of at least 256.
			+ `StringBuffer(str, capacity) => StringBuffer`: Creates a `StringBuffer` with a string of `str` and a capacity of `capacity`, grown to fit `str` if it is longer. A negative capacity raises a `ValueError`.
		+ `StringBuffer` holds UTF-16 text, and may be passed as `Ptr`, `Str` or `WStr`; as `AStr` or `BStr` it raises a `TypeError`.
		+ `StringBuffer` is implicitly castable to `String`.
			```
			sb := StringBuffer("hello")
			MsgBox(sb) ; Shows "hello".
			```
		+ As an alternative to passing a `Buffer` object with type `Ptr` to a function which will allocate and place string data into the buffer, the caller can instead use a `StringBuffer` object to hold the new string.
			+ This relieves the caller of having to create a `Buffer` object, then call `StrGet()` on the new string data.
			+ `wsprintf()` is one such example.
				```
				; Using a Buffer:
				ZeroPaddedNumber := Buffer(20)
				DllCall("wsprintf", "Ptr", ZeroPaddedNumber, "Str", "%010d", "Int", 432, "Cdecl")
				MsgBox(StrGet(ZeroPaddedNumber)) ; Shows "0000000432".

				; Using a StringBuffer:
				sb := StringBuffer()
				DllCall("wsprintf", "Ptr", sb, "Str", "%010d", "Int", 432, "Cdecl")
				MsgBox(sb) ; No need to use StrGet() anymore.
				```
	+ `Thread`: The current pseudo-thread, obtained from `A_Thread`.
		+ `Thread` is a **class**, not a function, and calling it runs the AHK sub-functions unchanged — `Thread "NoTimers"`, `Thread "Priority", n`, `Thread "Interrupt", n`. One name therefore covers the thread settings and the thread object, which is what lets `A_Thread`'s type simply be `Thread`. It stays a global name (no import needed for `thr is Thread`) because `Thread` was already global as a function; the consequence is that `Thread is Func` is now false.
			```
			class Thread          ; script name; the CLR type is KeysharpThread, as Func is KeysharpFunc
			{
				static Call(SubFunction [, Value1, Value2])   ; the AHK Thread() function
				Id => Integer            ; 48-bit creation sequence << 16 | 16-bit zero-based stack position
				Index => Integer         ; 1-based stack position; 1 is the oldest active pseudo-thread
				IsActive => Boolean      ; false once this pseudo-thread has ended
				Kind => String           ; what launched it: Auto, Hotkey, Hotstring, Timer, Event, Message,
				                         ; Callback, Input, WinEvent, Com, Clr, RealThread, or "" when the
				                         ; launch site does not name one. Event covers every other
				                         ; registered handler: GUI, menu, OnExit, OnClipboardChange, the
				                         ; Monitor, Clipboard and Audio hooks, and Overlay pointer handlers.
				Elapsed => Integer       ; ms since launch
				Priority => Integer      ; get/set; same storage as Thread "Priority"
				Critical => Boolean      ; get/set; the object form of the Critical function
				Paused => Boolean        ; get/set; the object form of Pause. Setting it takes effect when
				                         ; that thread next resumes. A_IsPaused is this on Underlying
				IsInterruptible => Boolean ; read-only
				Underlying => Thread     ; the pseudo-thread this one interrupted, or ""
				Exit([ExitCode := 0]) => Integer   ; cooperative; returns the target's Id
				ExitCode => Integer | "" | unset ; armed exit code, including zero; unavailable before Exit
			}
			```
		+ Pseudo-thread state is pooled and reused, so a `Thread` object captures its ID and re-checks it on every access. Once its pseudo-thread ends, `Id`, `Index` and `ExitCode` still answer from captured values and `IsActive` reports false, while everything else throws `TargetError` — a stored object can never silently describe a later pseudo-thread that reused the slot.
		+ Before an exit code is armed, `Thread.ExitCode` returns `""` in v2.0 mode and unset in v2.1 mode. Once armed, a code of zero remains zero.
		+ Boolean members follow the library-wide naming rule: `IsActive`/`IsInterruptible` are read-only, `Critical`/`Paused` are settable.
		+ `Critical` and an exhausted `#MaxThreads` refuse a *thread launch*; they do not stop message dispatch. A posted continuation, and on the main thread a pending `__Delete`, are still served at the uninterruptible thread's pump points, matching AHK, where a Critical thread inside `Sleep` still processes sent messages. Queued timers and hotkeys wait until launches are admitted again, in the order their own queue holds them. `RealThread.Send` is not in this group: its callback runs as a thread of its own on the target, so an uninterruptible target refuses it outright rather than deferring it.
		+ Outside a loop `A_Index` is a value of the current pseudo-thread, 0 when it starts, which a script may assign.
		+ There is deliberately no `IsCurrent` property, and likewise no `IsMain` on `RealThread` — identity comparison answers both questions. `RealThread.IsAlive` reports whether the OS thread has not yet terminated.
		+ `Exit(n)`, or `thr.Exit(n)` on a Thread object, ends that thread with code n, which becomes its `ExitCode` and, as AutoHotkey's pending exit code, the code the script exits with if it exits when that thread ends; a launched thread's code is otherwise dropped, while the auto-execute section's stays pending until the next thread ends.
		+ A `Thread` object may be read from any real thread, but every setter and `Exit` throw `TargetError` when called from a real thread other than its owner. Pseudo-thread stacks are per real thread and are mutated without locking.
	+ `RealThread`: Manages real threads which are not related to the green threads that are used for the rest of the project.
		+ A `RealThread` is created by calling the `RealThread` class static instance.
			```
			class RealThread
			{
				static Call(Callback [, Arguments*]) => RealThread ; Runs `Callback` on a new real thread.
				RealThread(Callback [, Arguments*])
				static Main => RealThread ; The script's main thread.
				Id => Integer             ; Managed id of the backing OS thread.
				IsAlive => Boolean        ; True while the OS thread has not terminated.
				Task => Task              ; The entry function's eventual result (workers only).
				Terminated => Task        ; Completes when the OS thread is gone (workers only).
				Threads => Array          ; The active ScriptThreads of this real thread, oldest first.
				Post(Callback [, Arguments*]) => Task      ; Queue work there; the Task is its result.
				Send(Callback [, Arguments*]) => Any       ; Run work there now, block, return its value.
				Exit([ExitCode := 0]) => Task              ; Shutdown request; returns Terminated.
			}

			ThreadFunc(obj)
			{
				; Long running operation to run on a real thread.
			}

			theThread := RealThread(ThreadFunc, 1)  ; Create and start the thread, passing 1 as obj.
			result := Await(theThread.Task)         ; Wait for the body and take its value.
			```
		+ **A worker has two completions and they are not the same event.** `Task` is the entry function's result and settles the moment the body leaves. `Terminated` settles when the OS thread is gone. A worker that registered a timer, hotkey or callback keeps serving them long after its body returned, so `Await(worker.Task)` returns while `worker.IsAlive` is still true; `Exit` is how such a worker is shut down.
		+ `Task` follows the ordinary `Task` rules: it succeeds with the body's return value, fails with the body's error — which is carried by the task without calling `OnError` at the throw site, rethrows when awaited, and is reported as an unobserved failure if nobody ever looks — or is canceled if `Exit` ended the body first. `Task.Status` and its `Is*` predicates report which. The same boundary applies to `Post` and `Send`: queued work faults its task, while the synchronous form rethrows to its caller.
		+ `Post` queues work and hands back the `Task` carrying its result: ignore it for fire-and-forget, `Then` it to react, or `Await` it to wait. Because it queues as a thread launch, an uninterruptible target or an exhausted `#MaxThreads` **defers** the work.
		+ `Send` is not `Await(Post(...))` spelled differently. A call to your own thread is a direct call, the main thread is reached through the UI framework, and the request is served past queued work whose launch is parked — after which an uninterruptible target refuses it outright. Use `Send` when a busy target should fail fast and `Await(Post(...))` when it should be waited for.
		+ `RealThread.Main.Post(fn)` and `RealThread.Main.Send(fn)` are the supported ways to move work back onto the main thread from a worker. `A_RealThread` is the calling thread's object; on the main thread it is literally the same object as `RealThread.Main`, so `A_RealThread == RealThread.Main` is the test for "am I on the main thread".
		+ `Task`, `Terminated` and `Exit` throw `TargetError` on `RealThread.Main` and on adopted threads, which have no body and no end this class controls. `Post` and `Send` raise on a thread that is no longer alive.
		+ `Exit` called on the worker's own thread (`A_RealThread.Exit()`) unwinds immediately and does not return, so its task is unobservable there.
	+ `Task`: Work that finishes later. Every CLR call returning a .NET `Task` hands one of these back, so `Ks.Clr` and `#CSharp` agree on what work-in-flight looks like.
		```
		class Task
		{
			static Call(Value) => Task          ; wrap native work or an object implementing __Await()
			Status => String                    ; "Pending" | "Succeeded" | "Failed" | "Canceled"
			IsPending => Boolean                ; true until a terminal outcome
			IsSucceeded => Boolean              ; true only after successful completion
			IsFailed => Boolean                 ; true only after completion with an error
			IsCanceled => Boolean               ; true only after cancellation
			Result => Any                       ; the successful value, "" otherwise. Never waits.
			Error => Any                        ; the failure as a catchable error object, "" otherwise
			ToClr() => Any                      ; the underlying CLR task, for IsCompleted/ContinueWith/…
			Wait([Timeout := -1]) => Boolean    ; true if it finished; false only on timeout; never cancels it
			Then(OnSuccess [, OnFailure]) => Task ; handle a value or error on this script thread
			                                      ; cancellation propagates; returned work is flattened
			static WhenAll(Tasks*) => Task      ; finishes when all do; Result preserves input order
			static WhenAny(Tasks*) => Task      ; transfers the first value, failure or cancellation
			static Create(Producer) => Task      ; Producer receives Succeed, Fail and Cancel callbacks
		}
		```
		+ `Status` is the canonical value — **one read, one instant**, so a decision spanning more than one state gets a consistent snapshot. The four `Is*` predicates ask the same question one at a time; each is its own read, so two of them read in sequence can straddle a transition. Use a predicate for a single question and `Status` when it matters that the answers agree. Prefer them to comparing `Status` against a string literal: `t.IsFaild` raises, `t.Status = "Faild"` is silently false, and `==` compares case-sensitively where `=` does not.
		+ `Result` is a snapshot and never blocks. `Await(task)` and `Wait` are the waiting forms, and both pump, so timers, hotkeys and the GUI stay alive while a script waits.
		+ `Then` reacts without blocking. `OnSuccess` receives the unwrapped value after success; optional `OnFailure` receives the same catchable `Error` exposed by `Task.Error` and can recover the returned chain. Either may declare no parameter. Requiring more than one raises `ValueError` immediately when the target signature can be resolved; a method bound by name is checked when its concrete member can be found, otherwise invocation performs the check. Cancellation invokes neither callback and propagates unchanged. The selected callback runs as a pseudo-thread on the script thread where `Then` was called. Tasks and CLR tasks or value tasks returned at any depth are flattened, and a custom awaitable returned directly is adopted. A `RealThread` is not awaitable, so return `worker.Task` (or `worker.Terminated`) rather than the worker itself. Raw `task.ToClr().ContinueWith` instead uses CLR scheduling and provides neither this script affinity nor result flattening.
		+ A pending `Then` keeps its owner alive until its callback has run. Background work returned by that callback does not itself make a script persistent; a downstream `Then` registers its own callback and therefore its own lifetime root. If the owner is torn down before a pending callback can run, the returned task fails instead of hanging.
		+ `Task.Create(Producer)` turns a callback-shaped API — a hotkey, a GUI control, a device notification — into a task. `Producer` runs synchronously before `Create` returns and receives only the positional prefix it declares, up to `Succeed`, `Fail` and `Cancel`; its own return value is ignored. Each settlement function returns true only if it won: `Succeed([Value])` settles from `Value` and adopts asynchronous work's eventual value, failure or cancellation, `Fail([Reason])` accepts an `Error` or description, and `Cancel()` produces a canceled task. A producer error before settlement fails the returned task; after settlement it has no effect.
			```
			gate := Task.Create(Succeed => Hotkey("Esc", (*) => Succeed("user")))
			winnerValue := Await(Task.WhenAny(gate, Download()))
			```
		+ A task has no public `Cancel()` because a consumer cannot safely cancel work it did not create. Cancellation belongs to the producer: use the `Cancel` callback inside `Task.Create`, or pass a cancellation token to CLR work. Likewise there is no `Delay`/`Completed`/`Run`: CLR tasks cross the ordinary boundary, and `RealThread(Callback)` runs script code on another thread.
		+ A producer or `Then` callback error becomes that operation's failed Task without calling `OnError` at the throw site. A failure nobody ever looks at is reported as an ordinary script error when the task is collected — the same terms .NET reports one on, so a task you are about to `Await` is never reported out from under you.
		+ `Wait` returns true when the task reaches any terminal outcome before the timeout and false only when the timeout elapses first. It neither rethrows nor marks the task's failure observed; inspect `Status` or the `Is*` predicates, while `Error` and `Await` observe a failure and expose the same error object. A timeout stops only that wait and does not cancel the work. `WhenAny` transfers only the winner's outcome; it neither observes nor cancels the losers. `WhenAll` fails if an input fails, or is canceled if at least one input is canceled and none fail.
		+ `Await`, `Task(Value)`, `WhenAll` and `WhenAny` also accept a script object implementing `__Await()`. The zero-argument method must return a `Task`, CLR task or value task, or another object implementing `__Await()`; protocol chains are followed until native work is reached. It is called synchronously on each consumption, so an implementation should cache stable work rather than create a fresh operation each time, especially for a `ValueTask`. An exception raised there is synchronous unless `Then` or `Succeed` is consuming it, in which case it becomes that operation's outcome. This lets a domain object expose asynchronous work without inheriting from `Task`. A `RealThread` is deliberately not accepted: it has two completions, so `worker.Task` and `worker.Terminated` must be named apart.

	+ `Await(value [, timeout := -1])`: Waits for work that finishes later — a `Task`, a CLR task reached through `Ks.Clr`, or an object implementing `__Await()` — and returns what it produced. This is Keysharp's `await`.
		+ It does not suspend the way C#'s `await` suspends a method: a Keysharp pseudo-thread runs to completion on its own frame. Instead it blocks the calling thread and pumps everything else, exactly as `Sleep` and `WinWait` do, so timers, hotkeys and the GUI stay alive throughout.
		+ Because it pumps, it is an interruption point: another pseudo-thread can start while it waits, just as inside `Sleep`. That matters most around `Lock`, whose ownership is per real thread and reentrant — a timer that acquires and releases the same lock during an `Await` releases the waiting thread's acquisition. Use `Critical` to hold a section closed across a wait.
		+ A failure is rethrown as its catchable Keysharp error; canceled work raises a base `Error` (cancellation is not failure, so `Task.Error` stays empty). A timeout raises `TimeoutError` without canceling the work. `task.Wait(timeout)` is the non-throwing form and returns false only on timeout. Passing something that does not finish later raises a `TypeError` rather than silently handing the value back.
		```
		#import KS { Task, Await }
		docx := Await(MakeDocx(html))                 ; block here, stay responsive
		d := MakeDocx(html), p := MakePdf(html)       ; or run both, then join
		results := Await(Task.WhenAll(d, p))
		MakePdf(html).Then(path => FileAppend(path, out))       ; or never block at all
		```
	+ `Lock`: Guards code shared between real threads. This is the whole mechanism — the free function `LockRun` has been removed, because a lock that accepts any object has to document which objects are bad locks (a number boxes afresh per call site; a string literal is shared process-wide), and a type that can only be a lock cannot be misused that way. The scoped form is ordinary script code:
		```
		LockedCall(lock, callback, args*)
		{
		    lock.Acquire()
		    try
		        return callback(args*)
		    finally
		        lock.Release()
		}
		```
		```
		class Lock
		{
			static Call() => Lock
			Acquire([Timeout := -1]) => Boolean ; true once held, false if the timeout elapsed first
			Release()                           ; once per successful Acquire, from the acquiring real thread
		}
		```
		+ The lock belongs to a *real* thread and is reentrant. `Acquire` blocks the whole real thread, so acquiring on the main thread stalls the message loop — pass a timeout there.
	+ New class `Image` provides cross-platform image capture and manipulation. Capture with `Image.FromDesktop()`, `Image.FromMonitor(Number)`, `Image.FromRect(X, Y, Width, Height)` or `Image.FromWindow(WinTitle [, Options, WinText, ExcludeTitle, ExcludeText])`; load with `Image.FromFile(Path)`, `Image.FromBitmap(Handle)` or `Image.FromClipboard()` (the `Clipboard.Image` getter, returning `""` when no image is available). `Image.Create(Width, Height [, Background, Scale := 1])` creates an ARGB canvas; omitted or empty `Background` is transparent. A positive finite `Scale` multiplies bitmap dimensions, drawing coordinates, line widths and text sizes; `MeasureText()` stays in logical units. Use `Gui.PixelScale` for GUI pictures.
		+ `FromWindow` accepts a mode string or an object containing `Mode` and optional `Decorations`. The supported modes are `"BitBlt"`, `"BitBltOpaque"`, `"PrintWindow"`, `"PrintWindowOpaque"` and `"FullContent"` (the default). The Opaque modes temporarily turn off window transparency; FullContent uses PrintWindow with PW_RENDERFULLCONTENT. Names are case-insensitive; empty strings, numbers and unknown names raise `ValueError`. Linux and macOS validate the mode but use their own capture technique. `Decorations` defaults to false and requests client-area-only capture on KWin; other backends capture a fixed extent. Capture availability and occlusion behavior depend on the backend. `FromRect` and the other capture factories use absolute screen coordinates and ignore Pixel `CoordMode`.
		+ Paint with `Clear`, `DrawLine`, `DrawRect`/`FillRect`, `DrawRoundRect`/`FillRoundRect`, `DrawEllipse`/`FillEllipse`, `DrawImage`, and `DrawText(Text, X, Y [, Color, Options, FontName])`. Text options use Gui font syntax such as `"s16 bold italic"` and are validated when `DrawText` is called; `MeasureText(Text [, Options, FontName])` returns `{Width, Height}`. A font size is in points at 96 DPI whatever resolution the bitmap carries, so text drawn on a loaded or copied image matches `MeasureText`. Colors accept names, opaque `0xRRGGBB`, and `0xAARRGGBB`; preserve a fully transparent alpha with an eight-digit string or `"Transparent"`, because numeric `0x00RRGGBB` is indistinguishable from opaque RGB. Any other color string raises `ValueError`. Raster geometry transforms (`Scale`, `Resize`, `Rotate`, `Flip`, `Crop`) and color transforms (`Grayscale`, `Alpha`, `Brightness`, `Contrast`) are chainable and applied lazily. Save with `Save(Filename)` or `ToBitmap()`, preview with `Show([Title, Wait])`, and duplicate with `Copy()`.
		+ Build reusable vector geometry with `Image.Path([FillRule])`. A path provides `MoveTo`, `LineTo`, `CubicTo`, `ArcTo`, `Close`, `AddRect`, `AddRoundRect`, `AddEllipse`, `AddPolygon`, `AddPath`, `Clear`, and `Clone`; paint it with `FillPath` or `DrawPath`. `Image.Brush.LinearGradient` and `Image.Brush.RadialGradient` create immutable gradient descriptions accepted by both path methods and by `DrawText`'s Color parameter.
		+ `Image.Transform` is the drawing coordinate system. It reads as a detached `{ScaleX, ScaleY, OffsetX, OffsetY, SkewX, SkewY}` object, and assignment changes only the supplied own data properties. `Clip(Path)` intersects a path captured under the current transform, while `Clip()` resets clipping. `SaveState()` captures both drawing transform and clip for `RestoreState(State)`. Existing shapes, text, and `DrawImage` use the transform and clip captured when each call is queued; `Clear`, pixel access, and raster transforms ignore them. `Copy()` starts with identity drawing state and is the supported way to duplicate an Image.
		+ `Search(Needle [, X, Y, Width, Height, Variation, Trans, Direction])` returns `{X, Y}` or `""`; `SearchAll` takes the same parameters and returns an array of `{X, Y}` objects, empty when none match. `SearchPixel(Color [, X, Y, Width, Height, Variation, Direction])` returns `{X, Y, Color}` or `""`, where `Color` is the matched full ARGB pixel. Region parameters default independently to the origin/far edge and are clamped to the image. Coordinates remain absolute image pixels. Matching is RGB-only; `Variation` is a per-channel tolerance clamped to 0 through 255 and `Trans` is a needle color that matches anything.
		+ Image search `Direction` is `"TopLeft"` (default), `"TopRight"`, `"BottomLeft"` or `"BottomRight"` for row scans; `"LeftTop"`, `"LeftBottom"`, `"RightTop"` or `"RightBottom"` for column scans; or `"Center"` for the match nearest the region center. The first word selects the outer scan order and the second the inner order. `SearchPixel` supports only the four row-scan names. All names are case-insensitive; empty strings, numbers and unknown names raise `ValueError`. The screen `ImageSearch` function takes the same names as its Keysharp-only `*Dir` option, such as `*DirBottomRight`, and raises `ValueError` for a missing, numeric or unknown name.
		+ `GetPixel(X, Y)` returns full ARGB and `SetPixel(X, Y, Color)` writes a pixel. `GetPixelData([BytesPerPixel := 4, Buffer])` returns tightly packed bytes; 4 means RGBA and 1 means grayscale. `GetPixelData(1)` uses the same 0.299R + 0.587G + 0.114B luminance rounded half up as `Grayscale()`, calculated with `(299R + 587G + 114B + 500) / 1000` integer arithmetic; alpha does not affect the luminance byte. An optional destination exposing `Ptr` and `Size` must hold at least `Width * Height * BytesPerPixel` bytes; the same object is returned and bytes beyond the required length are untouched. `SetPixelData(Data [, BytesPerPixel := 4])` and `Image.FromBuffer(Data, Width, Height [, BytesPerPixel := 4])` consume the same layout. `OriginX`/`OriginY` and `ScaleX`/`ScaleY` describe the capture's screen origin and pixel scale. Rotate and Flip invalidate the origin, and Rotate also invalidates the scale; invalid metadata reads `""` in v2.0 mode and unset in v2.1 mode, and `SetOrigin` restores it explicitly. A valid origin of zero remains zero. Using a disposed Image raises an error.
		* New KS class `Overlay` provides a click-through, always-on-top image surface. Use `Overlay()` when `SetImage` will supply its size, `Overlay(x, y, width, height)` for a drawable blank canvas, or `Overlay.FromImage(source [, x, y, width, height])` to start with a copied image. Geometry uses native screen units while the platform chooses the backing-pixel density. Draw through the borrowed `Canvas` image and call `Present()` to publish a completed frame without changing visibility. `SetImage(source [, x, y, width, height])` copies an image and applies geometry together; `Redraw(callback [, x, y, width, height])` gives `callback(canvas)` a private target-sized canvas and presents it as one completed frame. Canvas operations that replace or transform its pixels are refused; use `Canvas.Copy()` for an independent image. `Show`, `Move`, `Hide`, and `Destroy` control the surface; `Width`/`Height` resize its display rectangle without discarding the canvas. `Opacity` is clamped to 0 through 255; `ClickThrough`, `IsVisible`, `Hwnd`, and `OnEvent` expose presentation and pointer state. One pointer event's handlers run as one chain under the `Gui.OnEvent` rule: a non-empty return, 0 included, or an uncaught error stops the rest. The OnEvent registration method returns no value. Registrations are keyed to the registering real thread, run on that thread, and a removal affects only that thread's matching registration. `Highlight` and, on Linux/macOS, `ToolTip` use the same primitive. GNOME/Cinnamon Wayland draw a click-through overlay inside the shell itself, so it is not a window and takes no taskbar entry; its frames are transferred as bounded PNG data. An interactive overlay (`ClickThrough := false`) has to be a real surface there and does appear in the window list. macOS behavior is unverified.
		* New KS class [`CoordWindow`](https://keysharp-org.github.io/KeysharpDocs/lib/CoordWindow.htm) is a coordinate scope: `CoordWindow([WinTitle, WinText, ExcludeTitle, ExcludeText])` finds a window once and makes `Client` and `Window` coordinates relative to it for mouse, pixel, caret, tooltip and menu calls.
			```
			using CoordWindow("ahk_exe notepad.exe") {
				MouseMove(10, 10)	; In that window's client area, whichever window is active.
			}
			```
			+ A scope belongs to the pseudo-thread which made it, and scopes nest. Read-only `CoordWindow.Current` returns the innermost scope object, or an empty string in v2.0 mode and unset in v2.1 mode when none exists. Read-only `Hwnd` keeps the selected window identity after cleanup.
			+ It starts with all five coordinate modes at `Client`. What `CoordMode` and `A_CoordMode...` change inside it ends with it.
			+ It ends by `using`, `__Delete()`, its collection or the end of its thread. Collection comes at no fixed time, so prefer `using`.
			+ The selected window supplies the origin whenever a function converts relative coordinates. `Screen` mode uses desktop coordinates.
			+ Each mouse operation and `Send` call holds a reference to its starting scope until it finishes. Window geometry is read at the usual conversion points.
			+ A scope may be created for a minimized window. Relative coordinate use raises `TargetError` if the selected window is missing or minimized, `OSError` if Windows fails to read its geometry, or `UnsupportedError` if the platform cannot provide its origin. A continued error stops that call.
			+ A search sees the screen as it is, and input goes where the system sends it.
			+ AutoHotkey's `Client` and `Window` modes use the active window, as they do here outside a scope. `Screen` uses desktop coordinates in either implementation.
			+ Verified on Windows. Linux and macOS are unverified.
* Syntax:
	+ The [`using` statement](https://keysharp-org.github.io/KeysharpDocs/lib/Using.htm) cleans up objects when its body is left, by any means, instead of when they are collected: each one's `__Delete()` is called, then a built-in object releases what it holds.
		```
		using f := FileOpen(path, "w") {
			f.Write(text)
		}	; The file is closed here.
		```
		+ `using` is not a reserved word, as AutoHotkey has no such word. It starts the statement only where a function of that name would be called without parentheses and with an argument, so `using := 1` and `using(x)` keep their meaning, and `using(x) {` defines a function.
	+ The spread operator `*` may be used multiple times in one function call: `MyFunc(arr1*, arr2*)`.
	+ Hotstring abbreviations have no length limit; AutoHotkey v2 limits them to 40 characters.
	+ Hotstrings accept the Keysharp-specific `I<n>` option (0 through 100). Precedence is per-hotstring `I<n>`, then a `#Hotstring I<n>` or `Hotstring("I<n>")` default, then `#InputLevel`. Omitting `I` when updating a hotstring preserves its level.
	* Reference parameters for functions using `&` are supported with the following improvements and caveats:
	+ Passing class members, array indexes and map values by reference is supported.
		+ `func(&classobj.classprop)`
		+ `func(&myarray[5])`
		+ `func(&mymap["mykey"])`
	+ Reference parameters in functions work for class methods, global functions, built in functions, lambdas and function objects.
	+ Preprocessor directives are supported using the familiar syntax of C#.
		+ `#if symbol` is used to enable a section of code if symbol is defined.
		+ By default, the following are defined:
			+ `WINDOWS` if you are running the script on Microsoft Windows.
			+ `LINUX` if you are running the script on linux.
			+ `KEYSHARP`
		+ `#else` can be used to take an alternate path if the preceding `#if` evaluates to `false`.
		+ `#elif symbol` can be used to evaluate another symbol if the preceding `#if` or `#elif` evaluate to `false`.
		+ All preprocessor blocks must end with an `#endif`
		+ New preprocessor symbols can be defined using `#define symbol`.
		+ Logical statements can be evaluated using the operators `&&`, `||` and `!`.
		+ Evaluation of preprocessor statements are case insensitive.
		+ Some examples are:
			```
			#if WINDOWS
				MsgBox("Windows")
			#elif LINUX
				MsgBox("linux")
			#else
				MsgBox("Unsupported OS")
			#endif

			#if !(WINDOWS || LINUX)
				MsgBox("Unsupported OS")
			#endif

			#if 1
				MsgBox("Always true")
			#endif

			#if 0
				MsgBox("Always false")
			#endif

			#define NEW_DEFINE
			#if NEW_DEFINE
				MsgBox("True because of new definition")
			#endif
			```
* Miscellaneous behavior:
	* In addition to the `AHK` module, a `KS` module has been added which contains extra variables and methods added to Keysharp. Accessing them requires using the `import` statement, eg `#import KS { HashMap, Sinh }`.
		+ These include all new classes, functions and variables mentioned here (eg `HashMap`, `Sinh` etc).
		+ Note: class method/property additions are always included and do not need to be imported (eg `String` or `Buffer` extra methods).
	* Finite choices:
		+ Public states, kinds, reasons and modes use stable documented strings. AHK spellings and numeric contracts remain part of compatibility. Keysharp additions accept case-insensitive names and reject unknown choices with `ValueError`; internal enum names do not define the public vocabulary.
		+ Read-only Boolean predicates answer frequent, unambiguous questions and remain Boolean. Read the canonical status once when a decision distinguishes several changing states. There are no public enum objects or constant containers.
	* Boolean property naming:
		+ On a class, an `Is` prefix marks a read-only predicate (`Thread.IsActive`, `Thread.IsInterruptible`, `Func.IsBuiltIn`, `Func.IsVariadic`).
		+ A settable boolean is named for the state itself (`Thread.Critical`, `Thread.Paused`), so it reads as `obj.Paused := true` rather than as a question.
		+ This follows AutoHotkey, which never prefixes a settable boolean property — `InputHook.VisibleText`, `InputHook.CaseSensitive`, `GuiControl.Enabled`, `GuiControl.Visible` — while using `Is` on some read-only ones (`Func.IsBuiltIn`, `Func.IsVariadic`, alongside unprefixed `InputHook.InProgress`, `File.AtEOF`, `GuiControl.Focused`).
		+ The `A_Is*` variables are a separate namespace and keep their AHK spelling: `A_IsCritical`, `A_IsPaused`, `A_IsSuspended`.
	+ A compiled script can be reloaded.
		+ AutoHotkey does not support reloading a compiled script.
	+ When sending a string through `SendMessage()` using the `WM_COPYDATA` message type, the caller is no longer responsible for creating the special `COPYDATA` struct.
		+ Instead, just pass `WM_COPYDATA (0x4A)` as the message type and the string as the `lparam`, and `SendMessage()` will handle it internally.
		+ Note, this will send the string as UTF-16 Unicode. If you need to send to a program which expects ASCII, then you'll need to manually create the `COPYDATA` struct.
	+ New preprocessor directives:
		+ `#Module` starts or reopens a module, and `#Import` binds module objects or selected members. Script globals are implicitly wildcard-exportable; names beginning with `_` require an explicit import. Ordinary imported aliases remain explicitly importable and visible through the module object, but only `#Import Export` forwards them to wildcard consumers. Bare imports bind the module object; default exports and standalone `Export` declarations do not exist.
			+ Imports are resolved from the last-declared module first, in source order within each module, and each imported file's imports finish before the next sibling file loads. Static hotkeys, hotstrings and remaps register one module at a time in module load order, with each module's fragments in source order. This registration order determines precedence between matching declarations.
			+ Module names and imported aliases use ordinal case-insensitive comparison, including Unicode case pairs. `#Module Tools` and `#Module tOOLS` add code and definitions to the same module.
			+ `Module` is the class of every module object, as in AutoHotkey: `Mod is Module`, and `Module.Prototype` holds `__Ref`.
			+ A module object is enumerable: `for Name, Value in Mod` gives the names the module declares, in name order, without what it imports. A module's own `__Enum` takes precedence, as in AutoHotkey, where a module is otherwise not enumerable.
			+ Every module's body runs at startup, a module's imports before it. The `AHK` module's body runs first.
			+ The body of a module other than `AHK` and `__Main` runs as a thread of its own: `Exit` ends only that body, and a setting it makes, such as `SendMode` or `SetTitleMatchMode`, ends with it. Only the bodies of `AHK` and `__Main` set the defaults new threads start with. In AutoHotkey every module's body runs in the auto-execute thread and sets those defaults.
			+ `Module.Import(ModuleName)`, a Keysharp extension, imports a module while the script runs and returns its module object. The name resolves as an `#Import` of it in the calling file would, and a module the script has loaded already is returned as it is.
			+ The modules `Module.Import` loads start before it returns, each body as a thread of its own, and an error in their startup reaches the code that called it.
			+ A module imported at run time can reopen a loaded module, `__Main` and `AHK` included. Its sections assign the module's variables and add their declarations to the module's names, which code compiled earlier reaches only dynamically, such as with `%Name%`.
			+ Reopened sections run in their module's context, each body as a thread of its own, and have their file's own declaration settings, as described below. A run-time import cannot add a nested module to a loaded module.
			+ `Module.Import` compiles through the compile daemon or the compiler component.
			+ `#HotIf`, `#SuspendExempt`, `#Hotstring`, `#InputLevel`, `#UseHook`, `#MaxThreadsPerHotkey` and `#MaxThreadsBuffer` apply to the following declarations of the same module in the same file. A file is the main script or a file that `#Import` or `Module.Import` loads, each with what it `#Include`s. Returning to a module within the file resumes its settings. A file's first section in any module starts with no `#HotIf` and the defaults, also when it reopens another file's module, so import order never changes how a file is read or what it declares. In AutoHotkey every module switch clears `#HotIf`, including reopening a module, and the other settings carry from one module into the next. The end characters and mouse reset stay script-wide.
				- A module is owned by the file that declares it, and a nested module by the file that owns its outermost parent. `__Main`, the modules nested in it and `AHK` are the main script's, also when only imported files create them. `Hotkey` and `Hotstring` calls, `A_MaxThreadsPerHotkey`, `A_MaxThreadsBuffer` and the `A_DefaultHotstring*` variables use the calling module's `#InputLevel`, `#UseHook`, `#MaxThreads*` and `#Hotstring` settings from the owning file, or the defaults where it sets none. Another file's directives in the module apply to its declarations only.
				- `#HotIf` and `#SuspendExempt` apply to declarations only: a call uses `HotIf()`, and is exempt from suspension only through its own `S` option or, for `Hotstring`, the module's `S` default.
				- What a module's `#Startup` changes, such as with `Hotstring("?")`, is the default that every file's declarations in that module start from, without affecting how hotstring bodies are read. A later change, such as `A_MaxThreadsPerHotkey := 5` in the body, acts on the module's later `Hotkey` and `Hotstring` calls and on no file's declarations, also not on those of a file that `Module.Import` loads afterwards.
			+ A resolved file is imported once: equivalent specifiers such as `"Lib"` and `"./Lib.ahk"` share one module object and variable store. Each imported file has its own group of module names, so separate files may define the same module name. File paths compare without case on Windows and macOS, and with case on Linux; identifier names use the rule above.
			+ `#Import "Lib.cks"` imports a compiled script's main module without its source. Extensionless imports prefer `.ahk`/`.ks`, then `.cks`: where the source exists, a `.cks` beside it is ignored, and only an import that names the `.cks` uses it. The library keeps its compiled definitions, dependencies and custom `AHK` module; the importer cannot reopen it. Its modules join normal startup. Repeated imports of the same file share state; copies at different paths have separate state and class identities. Compiling the importer bundles the imported code and embedded files and deploys its packages and required scripting components, so the original `.cks` is no longer needed. Shared packages must resolve to one version.
			+ `#Import "Path:ModuleName"` selects a module in another file's group, while `#Import ":ModuleName"` selects one in the current group. `__Init` names the group's initial module and `__Main` names the main script module. File lookup begins in the directory of the source file containing the import, including when that source was included with `#Include`.
			+ `#Module A:B` declares or reopens the module `B` nested in `A`, creating `A` if needed, and `#Import A:B` imports it by that path, binding the leaf `B` when unquoted. A nested module is a member of its parent only when the parent imports it.
			+ `"a:b:c"` is the file `a`, its module `b` and that module's nested module `c`, where AutoHotkey reads the path `a:b` and the sub-module `c`. A path ending in `:name`, such as the drive-relative `C:Lib`, is written with its extension: `"C:Lib.ahk:Sub"`.
			+ `AhkLibPath` supplies semicolon-separated additional directories shared by imports and library includes. Imports always search the source file's directory, module-root directory and main script directory first; library includes retain module-root/Lib and main-script/Lib. If `AhkLibPath` is empty, the remaining defaults are Documents/Keysharp/Lib, Documents/AutoHotkey/Lib and the executable's Lib directory. An elevated script searches the two Documents folders too, as in AutoHotkey, so a library there that other processes of the user can change runs elevated. Relative entries and `%A_LineFile%` are based on the module's root file, including for named modules in that group.
			+ `#Include` skips a file already included in the same module by the same file or by what it includes, and a file which switches modules cannot be included twice. Another file includes it again, so two files contributing one file to the same module declare its names twice. `#Include <LibName>` looks for a `Lib` directory beside the current module's file, also in a file which reopens that module, and `AHK` is the main script's module for this and for `#Import`. In v2.1 mode, `#Include <LibName>` searches the source file's directory first, checks exact filenames before .ks and .ahk suffixes and has no underscore fallback. In v2.0 mode, it searches the library directories with suffixes, then repeats after removing the last underscore and its suffix. These are load-time rules. The lookup mode is set by `#Requires`: one written inside braces lasts to the matching closing brace in the same file, whatever the braces belong to, and one outside all braces to the end of its file, or until `#Module` creates a module, which starts in the `__Init` module's mode. An included file starts in the mode of its `#Include` line. This scoping is for the lookup alone and differs from AutoHotkey: the mode of the definitions continues past a block's or class's brace. Only imports load directory `__Init.ks` or `__Init.ahk` files.
			+ A dynamic reference (`%"Name"%`) resolves local declarations and imported names, including names supplied only by a wildcard import.
			+ A wildcard import of the `Ks` module supplies no name the module assigns, as with any wildcard, so `A_PeekFrequency := 35` after `#import KS { * }` creates the module's own variable, and assigning the built-in takes `#import KS { A_PeekFrequency }`. `#Import Ks:DotNet { * }` supplies none of its functions, as no wildcard of a built-in module supplies a name a global built-in has; name them instead.
			+ An `#Import` in a function binds its names within that function and its nested functions. A wildcard there supplies no name the scope assigns or declares, and assigning a variable imported by name writes through to it. Function imports do not become module exports. The `Export` modifier and explicit imports conflicting with declarations in the same function, including local variables and parameters, raise load-time errors. Names imported by an enclosing scope can still be shadowed. Keysharp also allows imports in class bodies and ordinary statement blocks; module initialization remains eager.
			+ A named import of an undeclared variable creates unset storage in the source script module or AHK. Normal AHK-module variables are available through implicit global lookup unless the current module declares or assigns the same name; this does not make them members of other module objects.
			+ An explicit import alias can use a built-in variable name. Reads use the alias; assignments and explicit references use it at module scope, in an assume-global function, or through a function-scoped explicit import. Other function assignments and references use the built-in, even with a named `global` declaration.
			+ A wildcard `Export` enables export lookup through all the module's wildcard imports. Ordinary named bindings remain hidden, including indirect source names resolved by another module's named import. Repeating the same named import uses the final directive's `Export` flag.
			+ `Module.__Ref(Name)` and `&Module.Member` return the referenced module variable's `VarRef`, including through chained imports and wildcard imports. Bare and dynamic references to an explicitly imported variable share that reference and its native string memory. Taking a variable reference does not read or unwrap its value, even when it holds another reference or an object with `__Value`. A name the module cannot resolve returns unset without creating a variable.
			+ Each module has its own `#Warn` settings, as in AutoHotkey. A file's first module starts from the defaults whatever imports it, a new `#Module` copies the module open before it, and files contributing to one module share its settings, where the last directive loaded wins. `#Warn All, StdOut` in the main script therefore does not reach what it imports: a script which must not show a dialog also needs `#Warn StdOut`, which sets the whole program's default mode.
			+ `#StructPack` outside a class sets the default for the classes after it in the open module. It returns to 0 when another module is opened, and a class's own setting ends with the class.
			+ `#Warn NamedArg` checks a call by name against what the name binds to, an import included, so `Overlay(nosuch: 1)` after `#import KS { Overlay }` warns, as `Buffer(nosuch: 1)` does.
			+ `extends` resolves a base class as any name in the module does, so a class of the `Ks` module or of another module is a base class only through an import or a module object, as in `class MyMap extends HM` after `#Import Ks { HashMap as HM }`.
		+ `#CSharp` embeds C# members in the script assembly for hot loops, buffer work and interop.
			+ Use `#CSharp` … `#EndCSharp` for an inline block, `#CSharp "helper.cs"` for a file on the module search path, or `#CSharp <Helper>` for `Helper.cs` in the same Lib folders searched by `#Include <Helper>`. The library form uses a .cs suffix and underscore fallback in either compatibility mode. Blocks may appear at module scope or directly in a class.
			+ At module scope, `public static` methods are callable locally, through the module object and by an explicit `{ Name }` import. `[Export]` additionally exposes one to `{ * }`; the `Default` option is no longer supported.
			+ `[UserDeclaredName("Name")]` supplies a public member's script name for direct access, dynamic access and imports, while C# retains its declared member name. Renamed fields, properties, functions and types keep their original storage or identity. The attribute accepts C# constant expressions, including `const` values and `nameof`; using aliases and constants from referenced packages are supported.
			+ In class blocks, public methods and property accessors are script-visible; non-public members remain C# helpers, `init` is read-only, and fields are not exposed. `[Static]` selects the class-static side.
			+ Values use the same conversions as `Ks.Clr`. Unsupported public signatures are rejected, and CLR exceptions are mapped to catchable Keysharp errors where possible, whose `What` names the member and whose `Line` is the line which called it.
			+ Usings are shared within a module but isolated between modules. C# `unsafe` is supported. A block sees those of the script's preprocessor symbols at it that its C# names, and `DEBUG` and `TRACE` if defined, so a name put together in C#, as in `Conditional("PRO" + "BE")`, is not seen. Line breaks in the C# are LF, also in a verbatim string. Calls use normal script dispatch, so group substantial work across the boundary.
			+ `[CallerFilePath]` gives the file name of the module the C# is in, also for a block in an included file or a `#CSharp "file.cs"`, and `[CallerLineNumber]` a line of the generated C#, which can change between releases. The full name of a generated type, as C# reads it with `GetType().FullName`, differs between a run from source and a compiled script. In a run from source on Windows, where the files without C# load as one assembly, the types the C# compiler adds to each file's code, such as `<PrivateImplementationDetails>`, are in that file's generated namespace.
			+ A run from source compiles each file on its own, and `--compile` the files with C# each on their own and the others together. In both, the file of a class with C# in it, in a `#CSharp` block or declared in C#, is compiled together with the files of every class it extends and of each class that extends it directly. C# sees another file's `internal` members only along such a chain of base classes, so a run and `--compile` accept the same C#. A `--transpile` project is one assembly, which also accepts other uses of `internal` members across files.
			+ A class declared in C# can extend a script class of its own module only, as C# cannot name a class of another module. Declare such a class in the script, as `class Kid extends Other.Base`, with its C# in a `#CSharp` block inside it.
			+ A C# compile error or warning gives a line of the generated C#, which it names after the module's file, as in `lib.ahk.inline.cs(14,34)`, followed by the module's name for a module other than the file's first.
		+ `#Package [*i] id [version]` resolves a NuGet package for `Ks.Clr` and inline C# at compile time. It follows `NuGet.Config` and supports managed, resource and native assets, but not package build hooks. `*i` makes a missing package optional. The resolved package graphs are kept in the per-user cache folder, `%LOCALAPPDATA%\Keysharp\Cache\packages` on Windows, `$XDG_CACHE_HOME/Keysharp/packages` (by default `~/.cache/Keysharp/packages`) on Linux and `~/Library/Caches/org.keysharp.Keysharp/packages` on macOS, and the packages in NuGet's global packages folder.
			+ An elevated process restores no package, reads no `NuGet.Config` and loads nothing from those folders, which other processes of the user can change. A run, `--validate` or `Module.Import` that needs a package from them stops with an error, also for a package of an imported `.cks`, and `Clr.LoadPackage` raises one, or returns unset when optional. Compile the script with `--compile` and run the `.cks`, with its package assets deployed beside it, from a folder only administrators can write, or run the script unelevated. Assets deployed beside a `.cks` or executable that is run, or with the installation, load as before. Elevated is above medium integrity on Windows, and on Linux and macOS a process whose home or cache folder another user than its effective one can change, as root's under `sudo -E`.
			+ When Keysharp loads a deployed package native library on Windows, the library's own imports are taken only from its folder and System32. A missing deployed file raises an error instead of falling back to a search. A package assembly that registers its own native-library resolver is refused with a clear error above medium integrity and in an executable built by `--compile:exe`. Ordinary medium-integrity source and `.cks` runs leave the package's resolver in place.
		+ [`#Startup Expression`](https://keysharp-org.github.io/KeysharpDocs/lib/_Startup.htm) evaluates a module-level expression once after runtime and package setup. All modules' `#Startup` expressions finish in dependency order before capability checks and declaration setup; all modules' static declarations finish registering in module load order before any module body runs. Bodies then run in dependency order. Within a module, source order includes its reopened sections and included files. Use normal expression continuations or call an ordinary multiline function; results are ignored. Auto-execute assignments have not run, and an uncaught error stops startup.
		+ [`#DllLoad`](https://keysharp-org.github.io/KeysharpDocs/lib/_DllLoad.htm) expands supported path variables at launch, before `#Startup`, and loads libraries after `#Startup`, before module bodies run. Compiled scripts also use launch-time paths and environment values.
		+ `Clr.LoadPackage(id, version?, optional?)` loads a NuGet package at runtime. Prefer `#Package` for known dependencies. In an elevated process it only returns packages the script's deployed `#Package` assets already loaded (see `#Package`).
		+ `#App { key: value, ... }` declares final application facts: identity and metadata, packaged assets, generated host shape, presentation defaults, and fixed integration identifiers. Its blocks merge into one key/value map; no key acts as a source command or observes intermediate state.
			```
			#App {
				Name: "MyTool",              ; assembly identity (Assembly.GetName().Name)
				Title: "My Tool",            ; assembly metadata attributes, read back by the App class
				Description: "Does things",
				Company: "Acme Corp",
				Product: "MyTool",
				Copyright: "© Acme",
				Trademark: "Acme™",
				Configuration: "Release",
				Version: "1.2.0",            ; AssemblyVersion + FileVersion; visible in Explorer properties
				Icon: "assets/app.ico",      ; application presentation icon; also stamped into a compiled exe
				GuiTheme: "Dark",            ; presentation default applied before runtime UI and auto-execute errors
				ConsoleApp: false,           ; Windows executable subsystem; macOS bare executable instead of an .app
				HookMutexName: "MyMutex",    ; fixed hook-interoperability namespace
				ApplicationId: "com.acme.MyTool", ; Linux desktop file ID and Wayland app_id; macOS bundle identifier
				Files: ["assets/*.wav"],     ; embedded into the compiled script; extracted with FileInstall
			}
			```
			+ The block uses normal object-literal syntax (comments, multi-line, trailing commas), but every value must be a compile-time constant: a quoted string, a number, `true`/`false`, scalar `.` concatenation, or an array. Concatenation spells booleans as `1`/`0`; unary minus accepts numeric constants only. Unknown keys, malformed values and missing `Icon`/`Files` paths are compile-time errors. `Version` has 2–4 decimal components, each from 0 through 65534.
			+ Any number of blocks may appear at the top level of the main module (an `#Include`d file is fine; a `#Module` or an imported module file is not). They are evaluated in source order, and a later occurrence of a key wins, including duplicates within one block. `Files: []` clears an earlier file list.
			+ The compiled script carries the manifest, and the runtime applies the keys before any tray icon, window or dialog exists — regardless of where in the file the block sits. A script that sets none of its keys has no manifest, and an unreadable or malformed one is a hard load error.
			+ `ApplicationId` is the application's identity, such as `com.acme.MyTool`: letters, digits, hyphens and underscores in components separated by single periods, at most 255 characters. Reverse-DNS form, as here, is what the D-Bus naming rules for desktop file IDs recommend; a single component such as `mytool` is also accepted. Any other value is a compile-time error.
				- On Linux it names the installed desktop file without its `.desktop` suffix, which Keysharp appends. It also becomes each Wayland window's `app_id` and the `Taskbar` launcher target, keeping the window, icon, badge and progress under one application identity. The `KEYSHARP_APPLICATION_ID` environment variable lets packagers and launchers set the identity, and applies only when `#App` sets no `ApplicationId`. If neither is present, the identity is `keysharp`, whose desktop file is `keysharp.desktop`.
				- On macOS it is the `CFBundleIdentifier` of the `.app` that `--compile:exe` builds from a GUI script. Without it, the identifier is `org.keysharp.script.` followed by the application's `Name`, or else the executable's name, with each character a bundle identifier cannot hold replaced by a hyphen and hyphens trimmed from both ends, or `app` if nothing is left. A name that is not ASCII also adds a short hash of itself. A compiled application thus never shares Keysharp's own identity. Underscores in a declared `ApplicationId` become hyphens there.
				- On Windows it is not used.
			+ `Icon` and every `Files` entry must be relative to the main script's directory (the program include root), even when the `#App` block comes from an included file. This is the same root used by `FileInstall` in source mode. `\` and `/` are separators on every platform, while the manifest stores one canonical `/`-separated logical path and never the resolved build-machine path. `Files` patterns (`*`/`?`) expand in the file-name segment only. Files are embedded only for artifact-producing compile modes; source/in-memory execution retains and validates the logical list but `FileInstall` copies the live script-relative file.
			+ Standalone directives select compiler or execution policy. `#ErrorStdOut` changes diagnostic routing when the parser reaches it, while `#SingleInstance` selects launch policy and `#NoTrayIcon`/`#TrayIcon` form a source-ordered tray-state family whose startup values use the internal manifest transport.
		+ `#App Icon` is the application-wide icon for the artifact, windows and dialogs, and is the tray fallback. `#TrayIcon` selects the tray-specific startup state: bare `#TrayIcon` restores that fallback (or Keysharp's built-in default) and makes the tray visible. The file form is `#TrayIcon FileName [, IconNumber]`: `FileName` is relative to the main script's directory even when the directive comes from an included file, and the compiler embeds the selected icon as the tray default restored by `TraySetIcon("*")`, so the source file is not needed at run time. While that default is active, `A_IconFile` is blank and `A_IconNumber` is 1. With no selector, the first icon group is used; a positive integer selects a 1-based icon group, a negative integer selects the absolute resource ID, and a nonnumeric quoted string selects a named resource from a managed .NET assembly. Numeric icon selection from a native module is Windows-only.
			+ `#TrayIcon` and `#NoTrayIcon` are applied in source order. A later `#TrayIcon`, with or without a file, cancels an earlier `#NoTrayIcon`; a later `#NoTrayIcon` hides an icon selected earlier.
	+ Command line switches may start with `/`, `-` or `--`, and must appear before the script. All arguments after it are passed to the script. The exception is `--compile`, which runs nothing: further script paths there are read as additional scripts to compile.
	+ Started with no input at all, Keysharp looks for a script named after its own executable — `Keysharp.ahk`, `Keysharp.ks`, then `Keysharp.cks` — first in the working directory and then beside the executable. Every package ships the Dash as `Keysharp.cks` at the install root, so that probe is what opens it on a bare launch; a script of your own placed alongside takes precedence. AutoHotkey looks only for `<EXEDIR>\<EXENAME>.ahk`; the working directory comes first in Keysharp so that a script of your own there overrides the installed Dash, and an elevated launch looks there too.
		+ On Linux, the Dash handles hover through its picture control's local mouse-move and mouse-leave events, so hovering does not require global cursor or window geometry from the compositor. Its raster density follows the GUI's own `PixelScale`.
	+ Command line switches
		- `--script`
		  Causes a compiled script to ignore its main code and instead executes the provided script. For this to apply, `--script` must be the first command line argument.
		  Example: `CompiledScript.exe /script /ErrorStdOut MyScript.ahk "Script's arg 1"`
		- `--version`, `-v`
		  Displays Keysharp version. On Windows it, `--help` and `--about` show a message box, or print to standard output when it is redirected or `KEYSHARP_FORCE_HEADLESS` is on; on Linux and macOS they print when no display is available or headless mode is forced.
		- `--transpile [--dest <folder>] <script>`
		  Transpiles the script to a C# project in `Scriptname-csharp` beside it (`Script-csharp` in the working directory for source read from stdin), or in the folder `--dest` names, and does not run it. Build and run it with `dotnet run`; the build needs neither the script's source nor Keysharp's parser or compiler. The generated C# can be edited and extended, and the edits take effect on the next build; they are not translated back to the script.
		  - The runtime finds the module classes, the members of `Program`, the `StartupSection`, `RegisterDeclarations` and `AutoExecSection` methods and `Keysharp/Program.metadata` by name, so renaming or removing them stops the program at startup. Error locations still name the script's lines.
		  - The project references a Keysharp runtime through the `KeysharpDir` property (`dotnet build -p:KeysharpDir=<folder>`), by default the one that transpiled it, and targets the platform it was transpiled on.
		  - Before 0.1.0, a project builds and runs only with the Keysharp version that transpiled it. From 0.1.0, it builds and runs with any release of the same major.minor version that is not older than that one: a project 0.1.0 transpiled runs on 0.1.3, and one from 0.2.0 or from a newer 0.1 release is refused when it starts, with a message that names both versions. A `.cks`, `.dll` or executable that `--compile` wrote runs only on the Keysharp version that compiled it.
		  - Within a minor version, Keysharp keeps what a transpiled project depends on: the public members of `Keysharp.Core` that the generated C# calls or names, including `CompiledUnitLoader.RunProgram`, with which its `Bootstrap` class starts the program; the names the runtime looks up, listed above, in the `Keysharp.CompiledMain` namespace; the `Keysharp.CompiledProgram` resource that the project embeds from `Keysharp/Program.metadata`, and the format of that file; and the runtime files the project names relative to `KeysharpDir`, the only ones it deploys beside the program, with the .NET version it targets. A change in what transpiling generates that stops using a runtime member keeps that member until the next minor version. `CSharpProjectExportTests.EarlierExportBuildsAndRuns` builds and runs a project that an earlier release transpiled, which `scripts/refresh-export-guard.ps1` replaces at each release.
		  - The program runs as a `--compile:exe` executable does: `A_IsCompiled` is true, and `A_ScriptFullPath` and `A_LineFile` name the program.
		  - Keysharp also runs the built `.dll`, as it runs a `.cks`: `A_IsCompiled` is then false. It does not look beside the `.dll` for an assembly that the project was edited to reference; start the program itself for that.
		  - Transpiling again replaces an earlier project only while its files are as they were written; editing, adding or removing a file outside the build and IDE folders (`bin`, `obj`, `.vs`, `.vscode`, `.idea`) makes it refuse.
		  - A script that imports a compiled `.cks` module cannot be transpiled to a C# project; import the module's source instead. A script whose generated C# does not compile is not transpiled; Keyview shows that C#.
		  - `Module.Import` is not available in the program, which has neither the script's source nor a compiled file to import against.
		- `--compile:exe [--dest <path>] <script>`
		  Outputs one executable file (`.exe` on Windows, no extension on Linux and macOS) for the operating system and architecture it is built on, without running the script. It needs an installed .NET 10 runtime, on Windows the .NET 10 Desktop Runtime, and on Linux also the system libraries Keysharp itself needs. The file carries the Keysharp runtime, the script's package assets and the scripting components it needs. `--dest` names a folder if it exists as one or ends in a path separator, and otherwise the file, which takes `.exe` on Windows when it has none.
		  - Its managed code runs from inside the file, as in .NET's own single-file mode: the Keysharp runtime, the program, the scripting components and package provider it needs, and the script's package assemblies. None of it is written to disk. The file also carries a copy of the program, which `Module.Import` compiles against once it has checked that the copy is the program running, whatever the executable is called. `A_ScriptFullPath` and `A_ScriptDir` name the executable and its folder. `A_KsCorePath` names `Keysharp.Core.dll` in the executable's folder, where no file is: Keysharp's icon functions, as in `TraySetIcon(A_KsCorePath, "Keysharp_s.ico")`, read it from inside the executable, while file functions find nothing there. A package assembly loaded from inside the executable has no file, so its `Assembly.Location` is empty, as in .NET's single-file mode, and a package that finds its own files from that location does not work there. A script cannot be named after a file the executable carries, such as `Semver` or `Keysharp.Core`; the build reports the clash.
		  - The .NET host extracts nothing. A native library the file carries, Keysharp's own or a package's, has to be a file to load, so when it is first needed it is written to the `natives` folder of the compiled-code cache below the per-user cache folder (see `--daemon`), in a folder named by a hash of its contents and of the libraries beside it, on Windows below a folder of the integrity level of the process that wrote it. There it is an entry as compiled code is: on Windows labelled with the integrity level of the process that wrote it, used only at that level or below, checked against the copy in the executable through the handle that stays open while the process runs, so that nothing can change, rename or delete it, and replaced only when it is damaged or labelled below the writer; on Linux and macOS only in the user's own folder, closed to other users. A library is loaded only from there: Keysharp, its packages and the program resolve a carried library from the store before any search, and on Windows a library's own imports are taken only from its folder and System32, never from the working folder or the path. Its folder and the folder of its level are labelled as its files are, and one labelled below the process is refused. An executable run at low integrity cannot write the store, so it loads no carried native library: `RegExMatch` and the other regular-expression functions raise an error there. An elevated process whose local application data folder is not inside the user's own profile has no cache folder it trusts, so it loads no carried native library: the call that needs one, such as `RegExMatch`, raises an error that names the library and says why. Such a process can run the script as a `.cks` instead. The libraries of a folder count toward the cache's 1 GiB bound as one entry, last used when an executable last loaded them; libraries a running executable holds are kept.
		  - On macOS, a GUI script becomes an application bundle, `Name.app`, holding the executable in `Contents/MacOS`, an `Info.plist` built from the `#App` keys and the `#App` `Icon` converted to `.icns`; the whole bundle is ad-hoc signed. A script with `#App { ConsoleApp: true }` becomes a bare executable instead. `--dest` names the `.app`, with or without its extension, or a folder to put it in. An app started from Finder gets no `DOTNET_ROOT`, so it needs .NET installed in `/usr/local/share/dotnet` or at a registered location, not only in `~/.dotnet`. Its `A_ScriptDir` is inside the bundle, where writing breaks the signature and a rebuild deletes what was written. The bundle has not yet been built or run on macOS, so its layout, signing and permissions are unverified.
		  - Building one needs the .NET 10 SDK for the running Keysharp process's platform, whose apphost template and `Microsoft.NET.HostModel` library write the executable, and a framework-dependent Keysharp: the self-contained MSIX package reports an error instead. The operating system and CPU architecture must match, as must glibc or musl on Linux. Portable and custom SDK installations are supported through `DOTNET_ROOT_<ARCH>` (such as `DOTNET_ROOT_ARM64`) or `DOTNET_ROOT`; the running .NET installation and standard installation locations are also searched.
		- `--compile [--dest <path|*>] <script>...`
		  Outputs one `.cks` containing the script and its imports, plus its package assets and the scripting components it needs beside it, without running it. `--dest` accepts a file, a folder, or `*` for standard output. Several scripts may follow, each compiled to a `.cks` beside its own source; they share one warm parser and compiler, so this is much faster than one invocation per script. `--dest` names a single output and so takes a single script. A compiled script runs only on the Keysharp version that compiled it, and one from another version is refused with a message naming both. On Windows, close a running `.cks` before overwriting it. Each compilation compiles the whole program. Its files without C# go into the `.cks` or executable's own assembly, which fails to compile, with an error that names the limit, when their string literals take more than 16 MB. A script file name or `#App` `Name` that cannot name an assembly, holding `/`, `\`, `:` or NUL or starting with whitespace, is a compile error, which names the file when no `#App` `Name` is given. No compiled program names a folder of the machine that built it. A `.cks` written to standard output gets no package assets beside it, so its packages are found only beside the launcher or where they were deployed by hand.
		  - On Windows, the `.cks` or `.dll` it writes has an icon only if `#App` `Icon` sets one, while an executable or a transpiled project's program otherwise gets Keysharp's. Without one, built-ins such as `LoadPicture` load Windows' generic icon from a `.dll` (they load no icon from any `.cks`), `DllCall` icon extraction finds none in either file, and a shortcut that takes its icon from either shows a blank page.
		- `--validate`, `/validate`
		  Compiles but does not run the script. Can be used to check for load-time errors.
		- `--validate-syntax`
		  Parses without lowering, compiling, or loading Roslyn. `--syntax-only` and `--parse-only` are aliases.
		- `--with-parser`, `--with-compiler`, `--with-component <parser|compiler>`
		  Includes the selected optional first-party deployment unit in a `.cks` or executable. Compiler use by `Ks.RunScript` or `Ks.CompileScript`, and parser use by `Ks.ValidateScript`, is detected and included automatically. The generic form accepts unit IDs, not capability aliases.
		- `--without-parser`, `--without-compiler`, `--without-component <parser|compiler>`
		  Excludes a selected deployment unit, including an automatically detected compiler. This supports capability-gated code which remains usable when the compiler is intentionally absent.
		- `--asm`, `--assembly`
		  Runs a compiled script from the file or StdIn (`*`): a `.cks`, the same output written with `--dest` to a `.dll`, or the `.dll` built from a `--transpile` project. A `.cks` or `.dll` input is run this way even when the switch is omitted.
		  Examples: `Keysharp.exe --asm Script.cks arg1 arg2`, `Keysharp.exe Script.dll arg1 arg2`
		- `--daemon`, `--daemon stop`, `--daemon ping <script>`
		  Starts, stops, or diagnostics-checks the background compile daemon. Plain script runs, `--validate` and all `--compile` modes use it by default in release builds, but not in debug builds. Set `KEYSHARP_DAEMON=1` (or `true`, `yes`, `on`) to force daemon use, or `KEYSHARP_DAEMON=0` (or `false`, `no`, `off`) to bypass it. Compilation uses the caller's working directory, switches and relevant environment values. `--transpile` and `--validate-syntax` run locally. The daemon never restores `#Package` dependencies: runs and artifact compilation retry locally to restore missing packages; `--validate` reports them as unrestored. On Linux and macOS, the daemon runs under the caller's effective user ID, and connections require the same user. Its socket and lock files are in the folder of the scripts' sockets (see `Script`), so in `/tmp/keysharp-<uid>` where another user could replace the runtime or temporary folder, as under `sudo -E` or with WSLg's `/mnt/wslg/runtime-dir`. It is used and started only where that folder belongs to the caller's effective user and is closed to everyone else. Where it is not, as when another user created `/tmp/keysharp-<uid>` first or in a user namespace that shows `/` as another user's, launches compile in their own process, `--daemon` exits with code 1 and `--daemon stop` stops nothing (unverified on macOS). On Windows, a process above medium integrity, elevated or not, neither uses nor starts the daemon, also with `KEYSHARP_DAEMON=1`: its launches, `--validate`, `--compile`, `Module.Import`, `RunScript` and `CompileScript` compile in that process, and `--daemon` exits with code 1 there. No process takes code from a daemon below its own integrity level: it refuses a pipe labelled lower, or whose label it cannot read, and compiles locally, until that daemon exits or `--daemon stop` ends it. By default, the daemon exits after 24 hours without a request and reclaims unused managed memory after a minute of inactivity.

		  Set `KEYSHARP_DAEMON_IDLE_TIMEOUT` to override the idle shutdown timeout (default `86400`, or 24 hours), and `KEYSHARP_DAEMON_GC_DELAY` to override the idle delay before reclaiming unused managed memory (default `60`). Both accept whole seconds from `1` to `2147483`; unset, empty, invalid, or out-of-range values use the default. The shutdown timeout includes the memory-release delay; when it is shorter than or equal to that delay, the daemon exits without a separate collection. These settings are read once when the daemon starts. To change them, set the environment variables, run `Keysharp.exe --daemon stop`, and let the next script launch start a daemon with the new values.

		  Set `KEYSHARP_UNIT_REUSE_REPORT=1` to report, for each unit of a compile with its files, whether it was lowered and emitted, taken from the cache below, or supplied by an imported `.cks` file, as JSON on stderr for source runs, compilation, validation and `--daemon ping`, with or without the daemon. Set `KEYSHARP_LAUNCH_PROFILE=1` to report available launch-stage timings, also on stderr.

		  A run from source, `--validate` and `Module.Import` compile each file, with its `#Include`s, as a unit of its own and keep it in the per-user cache folder: `%LOCALAPPDATA%\Keysharp\Cache\compiled` on Windows, `$XDG_CACHE_HOME/Keysharp/compiled` (by default `~/.cache/Keysharp/compiled`) on Linux and `~/Library/Caches/org.keysharp.Keysharp/compiled` on macOS. A unit is kept under a key made from the Keysharp build, the file's tokens and what it binds in other files, so a later compile of an unchanged file, in any script, from any folder, with or without the daemon and after a restart, takes it from there and compiles nothing of it. Comments, blank lines, indentation, line endings and encoding are not part of the key. An edit compiles its own file, and an importer only where what it uses of the file changed. A file with inline C# also keys its C# text and the metadata of what it compiles against. A Keysharp update compiles everything once again. A failed compile keeps nothing, source without a file (StdIn) is kept in memory only, and ordinary runs write nothing beside the script. `--compile` and its other forms neither use nor fill the cache. The folder is kept within 1 GiB, least recently used first; deleting it is safe at any time, and costs one compile of each script.

		  On Windows the cache serves every integrity level. Each entry is labelled with the integrity level of the process that wrote it and is used only by processes at that level or below; an elevated process therefore compiles what only a lower one compiled, once, and its entries, owned by the user, then serve lower processes too. Entries are read with their label through one handle, on the system volume, and the cache's folders and entries are opened, created, replaced and deleted without following a link. An entry that is damaged or labelled below a writer is replaced; any other is kept. A process that cannot write the folder, such as one at low integrity, still uses entries others wrote. On Linux and macOS the folder is used only when it is the user's own, closed to other users and not replaceable by them, so a process under `sudo -E` compiles without it.

		  On Windows, a run from source, `--validate` and `Module.Import` load the code of the script's files without C# as one assembly, merged from their units by copying their compiled code, which compiles nothing again. A file with inline C#, with the files that inheritance through its C# joins to it, keeps an assembly of its own, as C# accessibility depends on it, and a program whose string literals take more than 16 MB loads as several merged assemblies. Linux and macOS load each file as its own assembly, which costs little there. What a script does is the same either way. The merged image is kept in the same cache under a key made from the build and the units it was merged from, so an unchanged run loads it without merging. `KEYSHARP_UNIT_REUSE_REPORT` lists the merged images, each `merge` or `kept`.

		  A script that has not changed launches without compiling. A run from source, `--validate` or `Module.Import` that compiles a script file keeps a launch record in the same cache, under the script's path, the switches that reach a compile (`--define`, `--cpN`, `--include`) and the Keysharp build. It names the cached code the program loaded and everything that decided it: the parser, compiler and Roslyn of the build, the metadata of every assembly the code was compiled against, the bytes of the script and of each file it includes or imports, and of each `#CSharp` file, `.cks` and icon it reads, the environment values that a directive path or library search used, such as `AhkLibPath` and the documents folder, and every lookup the compile made, those that found nothing included. The next launch checks each of these in the launching process, by content and never by a file's time, before the daemon or the compiler is reached, and loads the recorded program when all of them hold. Anything that differs compiles as usual, which still takes the unchanged files from the cache and records the launch again: an edited file, another build, a cached entry that is missing or labelled below the process, or a file created where a lookup found nothing, such as a source file beside the `.cks` an `#Import` used, a library folder searched earlier or a `<lib>` include there. A compile that read a named pipe or declares `#Package` keeps no record, nor does source read from standard input, and `--compile` neither uses nor replaces one. `Module.Import` in a program launched from its record compiles the running script again, as for a run the daemon compiled. `KEYSHARP_UNIT_REUSE_REPORT` gives the key of the record a launch took as `LaunchRecord`.

		  `Ks.RunScript` and `Ks.CompileScript` follow the daemon policy but only try an already-running compatible daemon; they never start one and compile locally when none is available. Discovery requires the matching Keysharp launcher and compiler payload beside the runtime, so isolated compiled hosts use their local compiler. `RunScript` also compiles locally when packages need restoring; `CompileScript` never restores packages. `ValidateScript` always uses the local parser.
* Gui specific:
	+ Miscellaneous behavior:
		+ When specifying colors for GUI components, the list of supported known colors can be found [here](https://learn.microsoft.com/en-us/dotnet/api/system.drawing.knowncolor).
		+ New Gui option `+AutoScroll` shows scrollbars when a window's contents are larger than its client area.
		+ `Picture` supports clearing the picture by setting the `Value` property to empty.
		+ `UpDown` supports new options to relieve the caller of having to use native Windows API calls:
			+ `IncrementXXX` to specify an increment other than 1.
				+ `MyGui.Add("UpDown", "x5 y55 vMyNud Increment10", 1)`
			+ `Hex` to show the numeric value in hexadecimal.
		+ Gui controls support taking a boolean `Autosize` (default: `false`) argument in the `Add()` method to allow them to optimally size themselves.
		+ Loading icons from .NET DLLs is supported by passing the name of the icon resource in place of the icon number.
			+ To set the tray icon to the built in suspended icon:
				+ `TraySetIcon(A_KsCorePath, "Keysharp_s.ico")`
			+ To set a menu item to the same:
				+ `parentMenu.SetIcon("Menu caption", A_KsCorePath, "Keysharp_s.ico")`
		+ Rich text boxes are supported by passing `RichEdit` to `Gui.Add()`. The same options from `Edit` are supported with the following caveats:
			+ `Multiline` is `true` by default.
			+ `WantReturn` and `Password` are not supported.
			+ `Uppercase` and `Lowercase` are supported, but only for key presses, not for pasting.
			+ `Gui.Control.Value` gets/sets the displayed text only. The control's own members (below) reach everything else, and `Submit()` returns the plain text unless the control has `AltSubmit`, in which case it returns the RTF.
	+ New methods and properties:
		+ `Gui`:
			+ `Visible`: Gets/sets whether the window is visible or not.
			+ `PixelScale`: Read-only backing pixels per GUI unit; Windows `-DPIScale` returns `1`. Use `Image.Create(Width, Height, , MyGui.PixelScale)` for GUI pictures and reread it after display changes. A Picture keeps an image's detail up to the densest display's backing scale, so an image made at `PixelScale` stays sharp at the Picture's size in GUI units; image-list images and menu icons are loaded the same way. 
		+ `Menu`:
			+ `HideItem()`, `ShowItem()` and `ToggleItemVis()`: Shows, hides or toggles the visibility of a specific menu item.
			+ `MenuItemName()`: Gets the name of a menu item, rather than having to use `DllCall()`.
			+ `SetForeColor()`: Sets the fore (text) color of a menu item.
			+ `MenuItemCount`: Gets the number of sub items within a menu.
		+ `ListView`:
			+ `DeleteCol(Column) => Boolean` Removes a column and returns `true` if the column was found and deleted, else `false`.
			+ `SetImageList(ImageListID [, IconType])`: Windows accepts `IL_Create` IDs or valid native `HIMAGELIST` handles; `0` detaches. Returns the previous ID/handle. Omitted `IconType` selects large/small by width. Native lists belong to the control unless `+0x40` shares them; destroy detached/shared handles with `ImageList_Destroy`. Linux/macOS accept only `IL_Create` IDs and use one icon list.
		+ `Gui.Tab`:
			+ `SetImageList(ImageListID)`: Sets the image list the tab icons come from and returns the previous list's ID.
			+ `SetTabIcon(TabIndex, ImageIndex)`: Shows an image of that list on a tab, relieving the caller of having to use `SendMessage()`. Both numbers are 1-based, as tab and icon numbers are elsewhere, and an image number of 0 or past the list removes the icon.
		+ `TreeView`:
			+ `GetNode(ItemID) => TreeNode`: Retrieves a raw Winforms `TreeNode` object based on the passed in ID.
		+ `RichEdit`: the control returned by `Gui.Add("RichEdit", ...)` carries its own members, because a range of characters in it has a font, two colours and a paragraph of its own. Every character position is 1-based and indexes the same text `Value` returns, one character per line break — so a position computed with `InStr()` or `RegExMatch()` over `Value` can be handed straight to `SetFormat()`. A position of `0` means "the current selection" wherever a range is asked for.
			+ Content: `RichText` (the whole control as RTF), `SelectedText`, `SelectedRichText`, `TextLength`, `LineCount`, `Modified`, `ReadOnly`, `WordWrap`, `DetectUrls`, `HideSelection`, `Zoom`.
			+ Selection and caret: `SelectionStart`, `SelectionLength`, `CurrentLine`, `CurrentCol`, `FirstVisibleLine`, `Select(Start [, Length])`, `SelectAll()`, `ScrollCaret()`.
			+ Lines and positions: `GetLine(Line)`, `LineLength(Line)`, `LineFromPos(Pos)`, `PosFromLine(Line)`, `PosFromPoint(X, Y)`, `PointFromPos(Pos) => {X, Y}`.
			+ Editing: `CanUndo`, `CanRedo`, `Undo()`, `Redo()`, `ClearUndo()`, `Cut()`, `Copy()`, `Paste()`, `Append(Text)`, `Replace(Start, Length, Text)`, `Find(Needle [, Start, Options])` where the options are any of `MatchCase`, `WholeWord` and `Reverse`. `Find()` reports the 1-based position or `0` and leaves the selection alone.
			+ Formatting: `SetFormat(Start, Length [, Options, FontName])` and `GetFormat([Start, Length]) => Font`, plus `GetBackColor([Start, Length])` and the paragraph pair `SetParagraph(Start, Length, Options)` / `GetParagraph([Start, Length])`. The formatting options are `Gui.SetFont`'s, extended with `Background<colour>` and `BackgroundDefault`; a `Ks.Font` object is accepted in their place. Anything the options do not mention is left as it was, which is what lets a highlighter colour a token without also deciding its size or weight — and, read back, an attribute that is not the same throughout the range comes back as `""`, the same as an unset one on any other `Ks.Font`. The paragraph options are `Left`, `Center`, `Right`, `Indent<n>`, `HangingIndent<n>`, `RightIndent<n>`, `Bullet` and `-Bullet`; `GetParagraph` reads only the paragraph the range starts in and returns them as a string `SetParagraph` accepts.
			+ Batching: `BeginUpdate()` / `EndUpdate()` freeze the control and remember what was selected and scrolled to, so a re-highlight neither flickers nor drags the caret across the document. Pairs nest. **Wrap a whole highlighting pass in one**: on Windows it is worth roughly 30x, since without it each formatted range repaints.
			+ Files: `LoadFile(Path [, Format])` and `SaveFile(Path [, Format])`, where the format is `"RTF"`, `"Text"`, or omitted to go by the file's extension.
			+ Events: `Change` (as `Edit` has, and formatting does not raise it), plus `SelectionChange(ctrl, start, length)` and `LinkClick(ctrl, text, start, length)`.
			+ Platform differences: only the Win32 control serves the whole surface. Off Windows there is no undo history (`CanUndo`/`CanRedo` are false and `Undo()`/`Redo()` do nothing), `DetectUrls` and `HideSelection` read back as false, `Zoom` scales the control's own font instead of magnifying, `GetFormat()` reports the formatting at the start of the range rather than detecting variation across it, and `SelectedRichText`, `SetParagraph`/`GetParagraph`, `PosFromPoint`/`PointFromPos` and `FirstVisibleLine` raise an error saying so. On Linux specifically, GTK's text widget knows nothing of RTF at all, so `RichText` and the RTF form of `LoadFile`/`SaveFile` raise as well; colours, fonts and styles are unaffected, and they are what syntax highlighting needs.
	+ New classes:
		+ `WinEvent`: Subscribes to window activation, existence, movement, minimize, restore, title and caret events across platforms.
			+ Import it with `#import KS { WinEvent }`. `WinEvent(WinTitle?, WinText?, ExcludeTitle?, ExcludeText?)` returns an idle hook using standard window criteria and the title-matching settings in effect at construction.
			+ Assign `OnActive`, `OnNotActive`, `OnExist`, `OnNotExist`, `OnMove`, `OnMinimize`, `OnRestore`, `OnTitleChange` or `OnCaretMove`, then call `Start()`. Each callback receives `(Hook, Hwnd, Time)` and sets the Last Found Window. Move and caret callbacks also set `A_EventInfo` to `{X, Y, Width, Height}`.
			+ Changing a slot while running restarts event capture with the new set. Clearing the last slot stops the hook. `Start()` records the initial window state without reporting it, so callbacks report subsequent changes only.
			+ A running `WinEvent` keeps the script persistent and ends on `Stop()`, owner-thread exit or script exit. `WinEvent.Hooks` returns a snapshot of all running instances.
			+ Windows uses `SetWinEventHook`; Linux uses keysharp-desktop plus AT-SPI for caret events; macOS uses Accessibility observers. Linux and macOS require their respective window-monitoring permission.
		+ `EventHook`: The nonconstructible base of `WinEvent` and `InputHook`, exposing `Start()`, `Stop()`, `InProgress` and `EndReason`; see the [lifecycle reference](https://keysharp-org.github.io/KeysharpDocs/lib/EventHook.htm).
		+ `Monitor`: Display snapshots, identity, brightness and DDC/CI control. Import with `#Import Ks { Monitor }`; see the [Monitor reference](https://keysharp-org.github.io/KeysharpDocs/lib/Monitor.htm#KS) for members and examples.
			+ Unavailable `Name`, `Model`, `Manufacturer`, `Serial`, `Id`, `Adapter`, `Connection`, physical dimensions, `Dpi`, `RefreshRate` and `IsInternal` read as `""` in v2.0 mode and unset in v2.1 mode. A known external panel reports false for `IsInternal`; an unknown panel type remains unavailable. Geometry, primary status and supported-control predicates keep their declared values.
			+ `Monitor.Devices`, `Primary` and the spatial factories resolve geometry and metadata before returning snapshots. Unreported text and measurements follow the compatibility-mode rule above. Keep a snapshot when reading several fields; use `MonitorGetCount()`, `MonitorGet()` and `MonitorGetWorkArea()` for frequent polling.
			+ `Refresh()` updates the snapshot and returns the same object. It matches name and index first, then searches by a previously known `Id` on mismatch. If the display is unavailable or that identity cannot be verified, it returns `""` and preserves every property.
			+ Filter `Monitor.Devices` by `Id` to find a saved display. Without a panel serial, Windows and Linux identify the connector; macOS identifies the model, so identical displays may share an ID.
			+ Geometry uses native screen coordinates. `Scale` scales authored dimensions, never absolute positions. `Dpi` derives from physical size, using physical pixels on Windows/X11 and logical units on Wayland/macOS; `A_ScreenDPI` remains the system's logical text-size DPI.
			+ Brightness and VCP controls query hardware on every call. `IsBrightnessSupported` performs a brightness read. `SetVCP()` reads the feature before writing; unsupported controls raise `OSError`. Input-source and power codes can disconnect the display; check the monitor's MCCS documentation before writing them.
			+ `Monitor.OnChange(Callback, AddRemove := 1)` calls `Callback(Change)` with `"Topology"` or `"Settings"`, ignoring unchanged notifications. Read `Monitor.Devices` or call `Refresh()` to inspect the new layout.
			+ Platform support:
				+ Windows: DisplayConfig and cached EDID metadata; WMI brightness for built-in panels and DDC/CI for external monitors.
				+ Linux: EDID from `/sys/class/drm/*/edid`; refresh rate and rotation from keysharp-desktop on X11, `wl_output` on Wayland. Built-in brightness uses sysfs or logind. External DDC/CI requires `i2c-dev` and bus access granted by the packaged udev rule.
				+ macOS: CoreGraphics metadata; `Model` and `Adapter` are unavailable, and `Connection` only identifies built-in panels. Metadata and hardware controls require the native display ID captured during enumeration. Brightness uses DisplayServices for built-in and Apple displays, DDC/CI for other external monitors. Intel DDC/CI remains unverified.
				+ Change notifications use Windows SystemEvents, Linux GDK signals and macOS CoreGraphics callbacks; native Linux and macOS notifications remain unverified.

Notification registration uses `AddRemove` 1/-1/0 to append/prepend/remove by callback identity on the registering real thread, without returning a handle. Monitor, device, script-message and CLR registrations do not make a script persistent.

`Monitor.Callbacks`, `Audio.Callbacks`, `Input.Callbacks`, `Clipboard.Callbacks`, `Script.Callbacks` and CLR `Target.Callbacks[EventName]` return detached Arrays of the current real thread's callback objects in dispatch order, without starting monitoring or requesting permissions. Clipboard reads its shared global chain; Audio includes all Kind filters.

CLR objects and types expose `OnEvent(EventName, Callback, AddRemove := 1)` with the event's native callback arguments. Same-thread events can return or cancel synchronously; foreign-thread events queue on the owner and cannot synchronously cancel the raiser.

### Removals
* Removed/reduced functions:
	+ `Download()`: Supports only the `*0` option; any other numerical value raises a `ValueError`. `http`, `https` and `ftp` URLs are supported; a `gopher` URL raises. An HTTP status outside 2xx saves whatever the server sent, as in AutoHotkey. An FTP directory URL saves the server's own plain-text `LIST` output, where WinInet writes an HTML listing; a path that is neither a file nor a directory raises rather than leaving an empty file.
	+ `ListLines()`: Non-functional because C# doesn't support it.
	+ `FormatTime(YYYYMMDDHH24MISS?, Format?)`: The `Dn` and `Tn` options in `YYYYMMDDHH24MISS` are not supported, except for 0x80000000 to disallow user overrides. Specify a particular format or order with `Format`.
	+ When passing `"Interrupt"` as the first argument to `Thread()`, the third argument for `LineCount` is not supported because Keysharp does not support line level awareness.
	* Syntax:
	+ The address of a variable cannot be taken using the reference operator.
		+ It returns a VarRef object as in AutoHotkey. Its read-only `Name` property contains the referenced variable or property name when one is available.
* Miscellaneous behavior:
	+ `Pause`:
		+ A thread marked by `Pause 1` pauses as soon as it resumes, even inside the function it was interrupted in, such as `WinWait`; AHK lets that function finish first.
		+ The Pause Script menu item runs as a new thread, so it cannot unpause a thread which is Critical or has a higher priority.
		+ A paused and suspended script shows the pause icon; there is no combined icon.
		+ A paused thread holds off only the timers of its own real thread.
	+ The `/script` command line switch for compiled scripts does not apply and is therefore not implemented.
	* The `/Debug` command line switch is not implemented.
	+ A script without `#SingleInstance` acts as `Prompt`, as in AutoHotkey. `Prompt` acts as `Off` when no desktop is available. An instance is a script running from the same path. Reopening that document in Finder on macOS applies the same policy. Windows looks for a main window with the script's default title. For scripts run by Keysharp.exe, that title contains the full script path and the Keysharp version. A headless launch can also find a previous instance without a main window through its `Script` socket. A desktop launch can run alongside a previous instance that has no main window. Linux and macOS use the `Script` socket. The replaced instance exits with the `OnExit` reason `"Single"`, as in AutoHotkey.
* Gui specific:
	+ Miscellaneous behavior:
		+ Static text controls do not send the Windows `API WM_CTLCOLORSTATIC (0x0138)` message to their parent controls like they do in AutoHotkey.
		+ Only on Windows does `+Parent` place a GUI inside another window. On Linux and macOS, `+Parent` and `-Parent` act as `+Owner` and `-Owner`.
		+ Off Windows, a `Show` width or height of 0 is treated as 1: GTK cannot map a smaller window, and an empty toplevel left at zero takes the toolkit's 200x200 default. AutoHotkey's zero-sized dummy window, often used as a `HotIfWinExist` target, is therefore a single pixel rather than nothing.
		+ On Wayland, an activating `Show` also asks the compositor backend to focus the window: a client cannot focus itself there, and Mutter refuses focus on map to a window that an always-on-top window overlaps. Without a backend the compositor's own policy decides.
		+ On Wayland, `Menu.Show()` uses native pointer placement when coordinates are omitted. Explicit coordinates follow `CoordMode` and are anchored to the active script-owned window, including `InputBox`; without one, exact screen placement is not guaranteed. The toolkit or compositor can adjust the popup to keep it visible.
		+ `InputBox` supports `W`, `H`, `X`, `Y`, `T` and `Password` off Windows, but its dialog is fixed-size. On Wayland, placement uses the same keysharp-desktop backend as script GUIs: GNOME/Cinnamon require the shell extension, and KDE uses KWin integration. Only explicitly supplied axes are moved; omitted axes retain compositor placement, and omitting both coordinates leaves placement entirely to the compositor. A backend without window movement leaves all placement to the compositor. On X11 and macOS, omitting both coordinates keeps the toolkit default placement.
		+ On Wayland, ordinary dialogs and utility windows exposed by keysharp-desktop can be found and moved with window functions. This includes native `MsgBox`, `FileSelect` and `DirSelect` windows when the compositor exposes them; those functions have no position options. The GNOME/Cinnamon provider rejects independent movement of attached modal dialogs with `UnsupportedError`. Provider tests cover this restriction; live GNOME/Cinnamon verification remains pending.
		+ Tooltips do not automatically disappear when clicking on them.
		+ Double click handlers for buttons are not supported.
		+ UpDown attaches to Edit or Text controls; other predecessors or `-16` produce a standalone number box. `Horz` is Windows-only.
			+ Standalone UpDown controls do not support `Wrap` or reversed ranges.
		+ On Windows, `-Theme` removes visual styles from controls Windows draws itself, while `Button`, `CheckBox`, `Radio` and `GroupBox` keep their themed look. On Linux and macOS the option is accepted and ignored.
		+ `Gui.Flash()` sets the urgency hint on X11 and bounces the Dock icon once on macOS; it has no effect on Wayland.
		+ For slider events, the second parameter passed to the event handler will always be `0` because it's not possible to retrieve the method by which the slider was moved in C#.
		+ Only `Tab3` is supported. Coordinates inside tabs use the window's client area. Tab contents do not contribute to the extents used for automatic placement outside the tab. On Linux and macOS, showing a tab can shift controls added before its frame and header were measured.
		+ When adding a `ListView`, the `Count` option is not supported because C# can't preallocate memory for a `ListView`.
	+ Removed/reduced functions:
		+ `LoadPicture()` does not accept a `GDI+` argument as an option.
		+ `PixelGetColor()` ignores the `Mode` parameter.
		+ `DirSelect()`:
			+ The `1`, `3` and `5` options don't apply and the New Folder button will always be shown.
			+ Modality cannot be configured with `Gui.Opt("+OwnDialogs")` because the folder select dialog is always modal.
			+ Restricting folder navigation is not supported.
		+ `MsgBox()`:
			+ The modality options are ignored.
			+ The message box will block the window that launched it by default. If `+OwnDialogs` is in effect, then all GUIs in the script are blocked until it is dismissed.
			+ System modal dialog boxes are no longer supported on Windows.
			+ The help option `16384` is ignored.
		+ `OnMessage()` doesn't observe any of the behavior mentioned in the documentation regarding the message check interval because it's implemented in a different way.
			+ On Windows, `OnMessage()` monitors messages received by the script's hidden main window (`A_ScriptHwnd`) and its GUI windows and controls. A script does not need to construct a `Gui` object to monitor messages sent to `A_ScriptHwnd`, including registered shell-hook messages.
			+ Windows tray-icon notifications use `AHK_NOTIFYICON` (`0x0404`), addressed to `A_ScriptHwnd`, with the icon ID (`0x0404`) in `wParam` and the mouse or balloon notification in `lParam`. A callback that runs before dispatch can suppress the notification's default behavior with a non-empty numeric return, including `0`; a callback deferred while the script is uninterruptible runs after default processing.
			+ Standard tray-menu and main-window File, View and Help menu actions use `WM_COMMAND` (`0x0111`), addressed to `A_ScriptHwnd`, with the command ID in the low word of `wParam` and `lParam` set to `0`. Tray command IDs match AutoHotkey's `65300` through `65307`, with the Keysharp extension `65308` for Accessibility Spy on Linux and macOS. Main-window command IDs match the corresponding AutoHotkey actions, with `65413` for Clear debug log and `65414` for About. `OnMessage()` can claim an action before it runs. On Windows, sending or posting the same command also invokes its action. On Linux and macOS menu events synthesize the same messages; constructing a separate `Gui` is not required for these menu events. The synthesized menu interception is verified on Linux X11 under Xvfb; Wayland and macOS menu interception remain unverified. A script-defined `Menu` item keeps its registered callback contract.
			+ A posted message numbered above `0x0311` which arrives while the script is uninterruptible is processed first and its callbacks are called once the script is interruptible again, so a non-empty return only stops the remaining callbacks. AutoHotkey leaves such a message in the queue until then, so a callback can still claim it.
			+ Off Windows there is no native message queue to monitor, so GUI input messages are synthesized from the toolkit events the script's own GUI raises: `WM_MOUSEMOVE`, `WM_MOUSELEAVE`, the left/right/middle button down, up and double-click messages, `WM_MOUSEWHEEL`, `WM_KEYDOWN`/`WM_KEYUP`, `WM_SYSKEYDOWN`/`WM_SYSKEYUP` and `WM_CHAR`. They carry the same payloads as on Windows — the control's handle, `MK_*` flags and packed coordinates in `wParam`/`lParam`, a virtual key code for the key messages — and the callback's last-found window is the GUI the control belongs to. `WM_MOUSELEAVE` (`0x02A3`) reports the pointer leaving the window or control, with both `wParam` and `lParam` set to zero. Messages sent to windows the script does not own cannot be observed at all, and a click on a single-line `Edit` is missed because GTK's entry consumes the button press before the toolkit raises an event for it. `Gui.OnMessage()` and `GuiCtrl.OnMessage()` are fed from the same source after the global monitors, and are addressed the way Windows addresses them: a message that went to the GUI window reaches the former, one that went to a control reaches the latter. Motion, button, wheel and key delivery is verified on X11 and Wayland; native `WM_MOUSELEAVE` delivery is verified on X11 under Xvfb and remains unverified on Wayland. macOS runs the same code but is untested.
			+ On Linux and macOS, `SendMessage()` and `PostMessage()` reach monitors for script-owned windows and controls, including `A_ScriptHwnd`. Sent control messages reach only `GuiCtrl.OnMessage()`; posts also reach global monitors. Posts run in UI-loop order and are dropped if the target is destroyed. `A_EventInfo` is zero for sends and the post time for posts. Default processing supports window close, `WM_GETTEXTLENGTH` and multiline-edit selection/scrolling; foreign windows accept only `WM_CLOSE`. Cross-thread sends honor `Timeout`. Verified on Linux X11; Wayland and macOS remain unverified.
			+ Off Windows, a toolkit tray activation synthesizes `AHK_NOTIFYICON` (`0x0404`), addressed to `A_ScriptHwnd`, with icon ID `0x0404` in `wParam`. Its `lParam` is `WM_LBUTTONUP` (`0x0202`) for the first activation and `WM_LBUTTONDBLCLK` (`0x0203`) for a second within 400 milliseconds. These are activation events, not raw mouse notifications; right/middle/button-down/mouse-move/balloon notifications are not synthesized. A non-empty numeric return can suppress the default menu item, but cannot prevent the toolkit from opening the tray menu. The current Linux AppIndicator backend raises no activation events, so it delivers menu commands but no tray activation notifications. The macOS backend has an activation event, but delivery with an attached menu remains unverified.
		

### HMAC, Base32 and hexadecimal conversion

`#Import Ks { Crypt, Base32, Hex }` exposes the Keysharp extensions `Crypt.Hmac(Value, Key, Algorithm := "SHA256", Encoding := "UTF-8")`, `Base32.Encode(Value, Encoding := "UTF-8")` and `Base32.Decode(Text)`.

HMAC accepts `SHA1`, `SHA256`, `SHA384` and `SHA512` with the same case-insensitive, hyphen-tolerant names as `Hash`; `MD5` and `CRC32` raise `ValueError`. Its result is uppercase hexadecimal, matching `Hash`. Use `Hex.Decode()` to convert a digest to raw bytes in a Buffer. String and `StringBuffer` inputs use the chosen encoding; Buffers retain their bytes. A File is accepted as `Value` with the same streaming and position-preservation rules as `Hash`, but cannot serve as `Key`.

`Hex.Encode(Value, Encoding := "UTF-8")` accepts the same input types as Base32 and Base64 and returns uppercase hexadecimal without separators or a prefix. `Hex.Decode(Text)` accepts an even number of hexadecimal digits in either case and returns a Buffer, including an empty Buffer for empty text. Whitespace, `0x` prefixes, odd lengths and other invalid characters raise `ValueError`. Text can be read from the decoded bytes with `StrGet(Bytes, Bytes.Size, "UTF-8")`.

Base32 encodes with the RFC 4648 alphabet and `=` padding. Decode accepts lowercase and unpadded secrets, returns a Buffer, and rejects invalid characters (including whitespace), malformed padding, impossible lengths and nonzero unused bits with `ValueError`. The RFC 4648, RFC 2202, RFC 4231 and RFC 6238 script vectors are verified on Windows; Linux and macOS remain unverified. The user-facing Crypt reference includes a TOTP example that uses `Hex.Decode(Crypt.Hmac(...))` for dynamic truncation.

### ListView row and cell colours

`Gui.ListView.SetRowColor(Row, TextColor?, BackColor?)`, `SetCellColor(Row, Column, TextColor?, BackColor?)` and `ClearColors()` are Keysharp extensions. Setters accept the existing GUI colour names, hexadecimal strings and RGB integers. Rows and columns are existing 1-based indices. An omitted, empty or `"Default"` colour clears that component's override; a cell inherits the row component and then the control default. An invalid index or malformed colour string raises `ValueError` without applying either colour. All three methods return the control.

Colours are indexed assignments: every successful `Insert`, `Delete`, `InsertCol`, `DeleteCol` and sort clears all row and cell colours. An unsorted `Add` or ordinary `Modify` retains them; adding into a sorted control can invalidate them through sorting. Reapply assignments after changing row or column structure. WinForms uses native row/subitem colours without owner drawing; Eto uses cell formatting. Selected-row rendering follows the platform's selection theme. Windows native colour properties and invalidation are verified without showing a window; Linux/macOS rendering remains unverified.

### Input device discovery

`#Import Ks { Input }` exposes the Keysharp extension `Input.Devices`, a fresh Array of keyboard and mouse descriptors with read-only `Id`, `Kind`, `Name`, `VendorId`, `ProductId`, `HardwareId`, `Manufacturer`, `Connection`, `Location` and `IsInternal` properties. `Kind` is `"Keyboard"` or `"Mouse"`. Unavailable metadata reads as `""` in v2.0 mode and unset in v2.1 mode, including an unknown `Id` and `IsInternal`. Reported vendor/product IDs of zero and an explicit false `IsInternal` remain values. Entries describe system interfaces, which need not correspond one-to-one with physical devices; their identity strings are not guaranteed unique or permanent.

`Id` is an opaque Integer scoped to the current input source, not a permanent hardware identity; values can change or be reused and need not be comparable across sources. Native Windows returns Raw Input handle values and reads SetupAPI metadata, using native HID attributes for numeric vendor/product IDs when available. Native Linux queries keysharp-input through its existing authorization and query connections without requesting a grant; unavailable device access raises `OSError`.

Native macOS uses each HID service's IOKit registry entry ID. Its 64-bit pattern is exposed as a signed Integer and identifies the registry entry only for its lifetime within the current boot. An unavailable or zero registry ID yields an unavailable `Id`. Product name, vendor/product IDs, manufacturer, transport, location and serial are read from the service or its ancestors; `HardwareId` contains the reported serial when available. `IsInternal` uses only the HID service's own `Built-In` flag. Driver and hardware capture remain unverified.

The shared metadata properties describe the same concepts across platforms; `Location` is an opaque platform string and should not be parsed as a portable path.

| Property | Windows | Linux | macOS |
|---|---|---|---|
| `Manufacturer` | SetupAPI manufacturer text | Unavailable | IOKit manufacturer text |
| `Connection` | Unavailable | Bus name from keysharp-input, such as `USB`, `Bluetooth`, `I2C` or `PS/2` | IOKit transport; Bluetooth Low Energy is reported as `Bluetooth` |
| `Location` | SetupAPI location text | keysharp-input physical location string | IOKit `LocationID` as a hexadecimal string |
| `IsInternal` | Unavailable | Unavailable | The service's explicit `Built-In` Boolean, when reported |

`Device.GetKeyState(KeyName)` reads that device's physical keyboard or mouse-button state through managed capture, or through native Linux keysharp-input using an existing InputMonitoring grant. It does not request access or install a hook. Managed capture tracks reported physical events; a detected `HardwareId` change clears tracked state until another transition arrives. Slot reuse with an unchanged `HardwareId` or before the first metadata lookup cannot be detected. Capture resets, loss and removal invalidate descriptors. A removed device, retired source or unavailable state raises `OSError`, as do the unsupported native Windows and macOS implementations. Invalid key names, controller controls and wheel directions raise `ValueError`. Third-party driver and hardware capture remain unverified.

Identified native Linux input events and managed capture expose an `Input` descriptor through `A_EventInfo.Device`, replacing `DeviceId`. Device metadata is resolved only on first access to `.Device`; other event-property reads do not query devices. A descriptor retains the originating script and source, so it cannot query a replacement source after disconnection. Unknown or zero event IDs omit `Device`; native Windows and macOS hooks do not identify devices.

`Input.OnDeviceChange(Callback, AddRemove := 1)` calls `Callback(Change, Device)` with `"Added"`, `"Removed"` or `"Changed"` and an `Input` snapshot; notifications coalesce inventory differences. Linux requires keysharp-input client ABI 1.1 and an existing InputMonitoring grant; subscribing neither prompts nor installs input hooks. Windows and macOS watch arrivals/removals, discovering property-only metadata changes during a later refresh.

### Managed input capture

A managed library can call `Script.TheScript.RegisterHookProvider(Provider)` with a `Keysharp.Components.Input.IHookProvider` once per script, on its startup thread before hooks or hotkeys are installed. Use `#Startup` with `Clr.Load(...).InterceptionBackend.Install()` or the library's own installation method. Registration transfers ownership and returns an `IDisposable` handle which restores native capture when disposed. Reported events use the existing hotkey, hotstring and `InputHook` processing. On Windows the provider reports physical input and native hooks observe injected input; on Linux and macOS the provider supplies its observed stream, marking injected events, without starting native capture. Sending and its capability requirements remain native, and `IKeyStateProvider` remains a separate query contract. Providers call `IHookHost.ResetState()` after gaps in capture or session changes. See [managed input capture](https://keysharp-org.github.io/KeysharpDocs/lib/Clr.htm#HookProvider) for the host contract and lifetime rules.

`SendPlay()` and sends using `SendMode("Play")` require native Windows journal playback or a registered sender provider. On Linux and macOS, sending in Play mode without a provider raises a continuable `UnsupportedError` before emitting input. `InputThenPlay` raises that error only when another hook forces the send to fall back to Play. Use Event or Input for native sending on those platforms.

A managed library can call `Script.TheScript.RegisterSenderProvider(Provider)` with a `Keysharp.Components.Input.ISenderProvider`, usually from `#Startup`, to carry Play mode on any platform. The provider receives each Play send's events as Input mode would send them, through `KeybdEvent` and `MouseEvent`, with the Play delays between them. Scan codes use the platform's code space, as for `IHookProvider`. A relative cursor move (`R`) goes by pixels, arriving as a normalized absolute virtual-desktop move to the cursor position plus the offset. `MouseMove(..., "D")` instead preserves signed relative input counts with `MOUSEEVENTF_MOVE` and no `MOUSEEVENTF_ABSOLUTE` flag. Ignore X/Y when `MOUSEEVENTF_MOVE` is absent. The CapsLock toggles of `SetStoreCapsLockMode` travel in the same batch. A send containing Unicode text or a key without a scan code goes to the native Input path as built, even where Input would otherwise fall back to Event. On Windows, the hook recognizes the provider's output by its `ExtraInfo` marker once the script has registered a provider; on Linux and macOS, that marker reaches the hooks only through the event source or a hook provider. Linux and macOS execution is unverified. Unlike native SendInput, a provider send returns before the operating system has necessarily processed its output, so state read straight afterwards — `GetKeyState`, `KeyWait`, `MouseGetPos`, and the modifiers an immediately following send starts from — can lag; scripts that depend on it sleep briefly after the send. A provider failure raises a continuable `OSError` after attempting to release the keys and buttons that send had pressed and to restore CapsLock; modifier holds it never submitted are not kept. Registration transfers ownership and returns an `IDisposable` handle; disposal restores native Play, and the provider is released once active sends finish. See [managed sender providers](https://keysharp-org.github.io/KeysharpDocs/lib/Clr.htm#SenderProvider) for the contract.

Capture providers can implement `IInputDeviceProvider` to supply `Input.Devices` and event metadata using their own source-scoped IDs. Without that interface, enumeration retains the native inventory; an implemented interface's empty inventory is authoritative. The provider's existing `InputDeviceInfo` constructor and getters remain compatible. Its optional init properties supply `Manufacturer`, `Connection`, `Location` and nullable `IsInternal`. `HasVendorId` and `HasProductId` default to whether the corresponding number is nonzero; a provider sets a flag to true to report a known zero. Device-change callbacks still require the native watcher and compare the selected inventory when it reports a change; provider-only changes do not themselves trigger a refresh. Installing provider hooks and blocking their mouse movement use the provider's own access mechanism instead of requesting native capture permissions.

The separate [Interception package](https://github.com/keysharp-org/Packages/tree/main/packages/Keysharp/Interception) requires Windows x64 and a separately installed kernel driver. It supplies capture and a sender provider for Play mode; plugin DLLs and dependencies are deployed normally beside scripts or applications. Actual Interception driver and hardware delivery remain unverified.

## Code acknowledgements

* The initial IronAHK developers 2010 - 2015
* [Cross platform INI file processor](https://www.codeproject.com/articles/20053/a-complete-win-ini-file-utility-class)
* [Eto.Forms](https://github.com/picoe/Eto)
* [Logical string comparison](https://www.codeproject.com/Articles/22175/Sorting-Strings-for-Humans-with-IComparer), [cddl 1.0](https://opensource.org/licenses/cddl1.php)
* [NAudio](https://github.com/naudio/NAudio)
* [P/Invoke calls](https://www.pinvoke.net)
* [PictureBox derivation](https://www.codeproject.com/articles/717312/pixelbox-a-picturebox-with-configurable-interpolat)
* [Program icon](https://thenounproject.com/icon/mechanical-keyboard-switch-2987081/) is a derivative of work by [Bamicon](https://thenounproject.com/bamicon/)
* [Scintilla editor for .NET](https://github.com/desjarlais/Scintilla.NET)
* [Scintilla setup code in Keyview](https://github.com/robinrodricks/ScintillaNET.Demo)
* [Semver version parsing](https://github.com/WalkerCodeRanger/semver)
* [Using SendMessage() with string](https://gist.github.com/BoyCook/5075907)
* Various posts on [Stack Overflow](https://stackoverflow.com/)

## Contributing and Support

Please use the [issue tracker](https://github.com/keysharp-org/Keysharp/issues) for bug reports, compatibility gaps, and feature requests.
