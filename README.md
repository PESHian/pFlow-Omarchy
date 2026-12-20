# pFlow for Omarchy

Local, offline speech-to-text dictation for Omarchy and Arch Linux.

**Website:** https://peshian.github.io/pFlow-Omarchy/

> **Early initial build:** This is a first public preview. Dictation works, but the app is not finished and rough edges are expected.

## Download

Check your architecture first:

```bash
uname -m
```

Pick the package that matches your output (`x86_64` for Intel/AMD PCs, `aarch64` for 64-bit ARM):

- **x86_64**
  - Package: [pflow-2026.2.0-16-x86_64.pkg.tar.zst](https://github.com/PESHian/pFlow-Omarchy/releases/download/v2026.2.0-16/pflow-2026.2.0-16-x86_64.pkg.tar.zst)
  - Checksum: [pflow-2026.2.0-16-x86_64.pkg.tar.zst.sha256](https://github.com/PESHian/pFlow-Omarchy/releases/download/v2026.2.0-16/pflow-2026.2.0-16-x86_64.pkg.tar.zst.sha256)
- **aarch64**
  - Package: [pflow-2026.2.0-16-aarch64.pkg.tar.zst](https://github.com/PESHian/pFlow-Omarchy/releases/download/v2026.2.0-16/pflow-2026.2.0-16-aarch64.pkg.tar.zst)
  - Checksum: [pflow-2026.2.0-16-aarch64.pkg.tar.zst.sha256](https://github.com/PESHian/pFlow-Omarchy/releases/download/v2026.2.0-16/pflow-2026.2.0-16-aarch64.pkg.tar.zst.sha256)

## Install

Download both the package and its `.sha256` file into a new empty folder, verify the checksum, then install with `pacman`:

```bash
mkdir -p pflow-download && cd pflow-download
# Download the package and .sha256 file for your architecture into this folder, then:
sha256sum -c pflow-2026.2.0-16-$(uname -m).pkg.tar.zst.sha256 && sudo pacman -U ./pflow-2026.2.0-16-$(uname -m).pkg.tar.zst
```

If the check says `FAILED`, stop and download the files again.

Installing enables the `pflow-keyd` system service so pFlow can listen for your dictation key across Wayland and X11, and sets pFlow to start when you log in.

## First dictation

1. Open **pFlow** from your app launcher, or run `pflow` in a terminal.
2. Click inside any text field.
3. **Hold Right Ctrl** to talk, then let go to insert your words.
4. **Double-tap Right Ctrl** for hands-free mode, and tap it again to stop.

You can change the activation key in Settings to Right Super, Right Alt (when not used as AltGr), or any function key (F1-F24). Speech runs offline on your machine.

## Updates

pFlow does not update itself. To update, download the newer `.pkg.tar.zst` and `.sha256` files from [Releases](https://github.com/PESHian/pFlow-Omarchy/releases) into an empty folder, then run:

```bash
sha256sum -c <file>.sha256 && sudo pacman -U ./<file>
```

If the check says `FAILED`, stop and download the files again.

## Uninstall

```bash
sudo pacman -R pflow
```

Shared speech listeners in `/var/lib/pflow/Listeners` and your personal settings/history in `~/.config/pflow` and `~/.local/share/pflow` are left alone so reinstalling keeps them.

## Known limitations

- **Initial unfinished build:** Expect bugs and missing polish.
- **Whisper accuracy:** Whisper can occasionally miss end punctuation or drop the last few words.
- **Report model and templates:** The optional local report model and templates feature is experimental and has not been tested yet.
- **Omarchy / Arch only:** Packages and support here are for Omarchy and Arch Linux only. Debian and Ubuntu are not supported in this preview.

## Build from source

Requires the .NET 10 SDK, Python 3, CMake, Ninja, a C/C++ compiler, GTK4, `gtk4-layer-shell`, PipeWire/PulseAudio, Wayland/X11 dev headers, and `fcitx5` or `ibus` headers for the native helpers.

```bash
dotnet build PFlow.Linux.sln -c Release
dotnet run --project tests/PFlow.Linux.Tests -c Release
```

To also build the native speech workers and stage bundled models, run `./scripts/build-native.sh`, then build the native helpers and Arch package from `packaging/arch/PKGBUILD`.

## Support and license

This repo is pFlow for Omarchy's home for source, downloads, and help, even though the app's built-in package info still names an older private address. Report bugs or feedback in [GitHub Issues](https://github.com/PESHian/pFlow-Omarchy/issues).

Licensed under the [MIT License](LICENSE).

Third-party notices: Released packages include the SCOWL English word list. See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md), [SCOWL-NOTICE.txt](https://github.com/PESHian/pFlow-Omarchy/releases/download/v2026.2.0-16/SCOWL-NOTICE.txt), `core/pflow/windows/PFlow.App/Licenses/`, and `core/pflow/THIRD-PARTY-LICENSES.txt`.
