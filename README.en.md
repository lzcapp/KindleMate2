# Kindle Mate `2`

![](docs/images/banner.png#gh-light-mode-only)
![](docs/images/banner_dark.png#gh-dark-mode-only)

[![GitHub License](https://img.shields.io/github/license/lzcapp/KindleMate2?style=for-the-badge)](https://github.com/lzcapp/KindleMate2/blob/main/LICENSE) &ensp; [![GitHub Release](https://img.shields.io/github/v/release/lzcapp/KindleMate2?style=for-the-badge)](https://github.com/lzcapp/KindleMate2/releases/latest) &ensp; [![GitHub Release](https://img.shields.io/github/v/release/lzcapp/KindleMate2?include_prereleases&style=for-the-badge)
](https://github.com/lzcapp/KindleMate2/releases)

**Kindle Mate 2** 是一款Kindle标注/笔记、Kindle生词本内容管理程序，旨在在 [Kindle Mate](https://web.archive.org/web/20231205072358/https://kmate.me/) 停止更新后提供替代的解决方案。

**Kindle Mate 2** is a program for managing Kindle's clippings/notes and Kindle's vocabulary list, aiming to provide an alternative solution after the [Kindle Mate](https://web.archive.org/web/20231205072358/https://kmate.me/) stopped updating.

<img src="https://github.com/user-attachments/assets/cfaeb54e-f237-4803-af61-23beb77a65f8" width="35px">**README** &ensp; [![中文](https://img.shields.io/badge/README-%E4%B8%AD%E6%96%87-red?style=for-the-badge
)](README.md) &ensp; [![English](https://img.shields.io/badge/README-English-blue?style=for-the-badge
)](#)

## Why Kindle Mate 2

- **Free and open source**: GPL-3.0, no paywall and no feature gating.
- **No usage limits**: highlights, vocabulary and lookups live in a local SQLite file (`KM2.dat`) with no count limits.
- **No account required**: no sign-up or login, and no cloud service dependency.
- **Three desktop platforms**: native packages for Windows, macOS and Linux.
- **Local data**: books, highlights and vocabulary stay on your computer; only the update check and dictionary lookups use the network — see "Network access" below for when and what is sent.
- **KMate migration**: built-in one-click import of KMate's `km3.dat`; merges with de-duplication, never overwrites the current library, and leaves the source file untouched (see "Migrating from KMate" below).

If you use KMate and run into capacity limits, platform-specific payment, or want to use Linux, you can bring your existing data over directly.

## System Requirements

- **Windows**: `Windows 10 1809` or later (required by .NET 10) — `KindleMate2_{arm64,x64,x86}[_runtime].zip`
- **macOS**: `macOS 11` (Apple Silicon) / `macOS 10.15` (Intel) or later — `KindleMate2_macos-{arm64,x64}.dmg`
- **Linux**: `KindleMate2_{linux-x64,linux-arm64}[_runtime].tar.gz`
- **Architecture**: `x86` or `x64` or `ARM64`
- **Kindle device sync is supported on all three platforms** (USB mass storage + MTP): Windows natively, macOS with a bundled libmtp (see "Third-party components"), Linux with the system's libmtp (see below)

The runtime-dependent builds require the platform's [.NET 10 runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (Desktop Runtime on Windows); builds with the `_runtime` suffix are **self-contained** and need no runtime installation. macOS ships self-contained only.

### Download & Run

Windows and Linux each ship two flavours: `_runtime` = **self-contained** (no .NET runtime needed); without that suffix = requires the runtime above.

- **Windows**: unzip the `.zip` and run `KindleMate2.exe` (use `KindleMate2_x64[_runtime].zip` on 64-bit); the library lives next to the program (same as older versions)
- **Linux**: extract, then run `./kindlemate2` — the launcher switches to the data directory for you, no manual `cd`
  ```bash
  mkdir -p ~/KindleMate2 && tar -xzf KindleMate2_linux-x64_runtime.tar.gz -C ~/KindleMate2
  ~/KindleMate2/kindlemate2
  ```
  The library lives in `~/.local/share/KindleMate2/` (XDG; override with the `KINDLEMATE2_HOME` environment variable).
  The archives preserve the executable bit; if a GUI extractor drops it, run `chmod +x kindlemate2 KindleMate2`.
  > **Upgrading from an older tar.gz**: your library is still in the old extracted folder — move it once:
  > `mkdir -p ~/.local/share/KindleMate2 && cp <old-dir>/KM2.dat ~/.local/share/KindleMate2/`
- **macOS**: open the `.dmg` and drag `KindleMate2.app` into Applications. The build is **not notarized**
  (no Apple Developer account), so clear the quarantine attribute first, or right-click the app and choose Open:
  ```bash
  xattr -dr com.apple.quarantine "/Applications/KindleMate2.app"
  ```
  The library lives in `~/Library/Application Support/KindleMate2/`.

### Verifying downloads

Every release ships `SHA256SUMS` (the SHA-256 manifest), `SHA256SUMS.asc` (the maintainer's GPG signature) and the public key `KindleMate2-release-key.asc`:

```bash
gpg --import KindleMate2-release-key.asc
gpg --verify SHA256SUMS.asc SHA256SUMS
sha256sum -c SHA256SUMS        # on Windows, use Get-FileHash
```

The in-app "Check for updates" also verifies the downloaded package against `SHA256SUMS` automatically.

### Upgrading from an older version

The library (`KM2.dat`) lives next to the program, so **extracting the new build over your existing folder is all it takes** —
clippings and vocabulary carry over, with nothing to import or reconfigure.

- **From the Windows Forms build (≤ `2026.09.07`)**: extract the new archive over the old folder — you still double-click
  `KindleMate2.exe`, whose name is unchanged. Prefer the `_runtime` (self-contained) build: the old shell depended on the
  .NET 8 runtime, while builds without that suffix now require .NET 10. Files that share a name with the new build are
  overwritten; other leftovers from the old shell (e.g. `DarkModeForms.dll`, `ReaLTaiizor.dll`) are harmless but can be
  deleted.
- **From a build between `2026.09.13` and `2026.09.23` (inclusive)**: that build's executable was named
  `KindleMate2.Avalonia.exe`; after upgrading, use `KindleMate2.exe` in the same folder. The new Windows package also
  ships a same-named **one-shot compatibility launcher** (identical to `KindleMate2.exe`), so old shortcuts and the
  restart performed by the old in-app update both land on the new build; once you have migrated you can delete it
  together with the old `KindleMate2.Avalonia.dll`.
- **From an older Linux tar.gz**: your library is still in the old extracted folder — move it once (see the Linux section above).
- **Moving the program to a new folder**: **on Windows** the data directory *is* the program folder — the first run in a
  new folder creates an empty library; copy your old `KM2.dat` into the new folder, or use Manage → Import Kindle Mate 2
  Database to merge the old library in. **On Linux / macOS the data directory is fixed** at `~/.local/share/KindleMate2/` /
  `~/Library/Application Support/KindleMate2/` (see the per-platform sections above) — moving the program does **not**
  create an empty library or move the library with it; put `KM2.dat` into the data directory instead.

> **App won't start after upgrading (`Method not found`)?** If it fails with
> `Method not found: 'Void … ImportManager..ctor(…)` (in the Chinese UI shown as `打开失败: …`),
> it is still launching the leftover old `KindleMate2.Avalonia.exe`: close the error dialog and run
> `KindleMate2.exe` in the same folder instead; your `KM2.dat` data is not affected.

> Theme and language do **not** travel with the library: the old shell stored both inside the database, while the new build
> keeps them in the platform's application-data directory (on Windows: `%APPDATA%\KindleMate2\settings.json`).
> You will need to pick them once more.

## Migrating from KMate

![Diagram: km3.dat → Kindle Mate 2 → KM2.dat, merged and de-duplicated, data stays local](docs/images/kmate-migration.svg)

The top bar in the app has a prominent **Migrate from KMate** button (Manage → Import KMate Database opens the same flow):

1. **Find `km3.dat`**: quit KMate completely, then locate `km3.dat` in KMate's data directory (or its program folder).
2. **Choose the file**: click "Migrate from KMate" to read the illustrated guide, then "Choose km3.dat and migrate". Kindle Mate 2 only reads the source file and leaves it untouched, and keeps a copy under `Imports` in the data directory.
3. **Merge and de-duplicate**: highlights (with original lines), vocabulary and lookups are merged into the current library; duplicates are skipped and deleted words are not brought back.
4. **Review the result**: open Manage → Data safety & import history (or Data safety at the bottom of the sidebar) to see this batch, its source file and counts.

> Migration **merges** instead of overwriting: existing data in the current library is kept. We recommend a manual backup via Manage → Backup before migrating.

## Data safety & long-term preservation

Reading data is worth keeping. Kindle Mate 2 provides the following protections and traceability, and Manage → Data safety & import history shows the current status in the app:

- **Recycle bin**: deleted **highlights** go to the recycle bin first and can be restored at any time; only "Empty recycle bin" is irreversible. Deleted words are not restorable.
- **No resurrection of deleted items**: deleted words and lookups keep a tombstone in the library, so re-importing the same file will not bring them back.
- **Automatic backups on exit**: every exit writes a backup of the current library to `Backups/OnExit` (under the data directory), keeping the latest 3; manual and pre-maintenance backups stay in `Backups`.
- **Import provenance**: every import records its source type, source path, time, parsed and inserted counts, so you can tell where data came from.

## Building

Requires .NET SDK 10 or later (Avalonia 12's XAML source generator needs Roslyn ≥ 4.14;
on SDK 8/9 Roslyn **silently skips** it, so every generated member disappears behind
`CS0103: The name 'InitializeComponent' does not exist`).

```bash
dotnet build KindleMate2.sln -c Debug
dotnet test  KindleMate2.Tests/KindleMate2.Tests.csproj
```

> **This repository contains no git submodules** — the `DarkModeForms` submodule was retired along
> with the old shell, so no `submodule update` is needed.

### Projects

The solution contains 10 projects: `Shared` / `Domain` / `Infrastructure` / `Application` /
`Devices.Windows` / `Devices.Posix` / `Devices.MacOS` / `Devices.Linux` / `Avalonia` (**the only desktop UI**) / `Tests`. See [`arch.md`](arch.md) for the
layering, and [`KindleMate2.Avalonia/README.md`](KindleMate2.Avalonia/README.md) for building, running
and the headless self-checks.

> The earlier Windows Forms / WPF shells have been retired. To compare against the old behaviour use the
> read-only tag **`winforms-final`**; a ready-to-use old build is Release **`2026.09.07`**
> (WinForms, single file, no install).

## Features

- [x] Import Highlights (`My Clippings.txt`)
- [x] Import Vocabulary List (`vocab.db`)
- [x] Import Kindle Mate Database (migrate an old library)
- [x] Import Kindle Mate 2 Database (`KM2.dat` — merge another library into the current one)
- [x] One-click migration from KMate (`km3.dat`): prominent top-bar entry + illustrated guide, merges with de-duplication without touching the source file
- [x] Import from a connected Kindle device (highlights + vocabulary)
- [x] Sync to a connected Kindle device
- [x] About window shows connected-device info (connection / volume path / firmware / storage)
- [x] Edit Highlights
- [x] Rename words (renaming merges all lookups of that word; a name clash is merged silently)
- [x] Delete (single / whole book / single word); the **recycle bin** restores **highlight** deletions (deleted words cannot be restored)
- [x] No resurrection of deleted items (tombstones keep re-imported files from bringing deleted words and lookups back)
- [x] Data safety & import history panel (recycle-bin count, tombstones, exit backups, import provenance)
- [x] Rename books (title + author)
- [x] Share a selected highlight as an image (PNG share card)
- [x] Clean / Rebuild / Backup / Clear database; automatic backup to `Backups/OnExit` on exit (keeps the latest 3)
- [x] Export Function (Markdown / CSV / JSON / Obsidian vault; CSV importable to Anki; Anki deck `.apkg` you can drag straight into Anki)
- [x] Statistics Function
- [x] Night Mode (Dark Mode)
- [x] Language Switch (简体中文 / 繁體中文 / English, or follow the system)
- [x] Search Function (book / author / content / note)
- [x] **Cross-platform** (official packages for Windows / Linux / macOS; device sync supports USB mass storage + MTP on all three)

## Network access

There are **only two things that need the network by default**, and neither sends your books, your highlights, or any local data.
A third action — **"Export as CSV (with definitions)"** — reaches the network only when you explicitly pick it and confirm.

| Action | When | What is sent | How to turn it off |
|---|---|---|---|
| Update check | **Checked once at startup** (prompts with an Update button when a new, installable version is available for this platform; silent when there is none, the check fails, or the release has no asset for this platform), or manually via Help → Check for Updates | One HTTPS request to GitHub Releases; only public release metadata is read | No separate switch (the update prompt offers a "Skip this version" checkbox; that version won't be auto-prompted again — uncheck it to restore prompts) |
| Online definitions | When you select a word in the **vocabulary list** (right-hand detail panel) | **The word itself**, to Youdao Dictionary's public endpoint | No switch (it only happens when you browse the vocabulary list and select a word) |
| Export as CSV (with definitions) | When you click "Export as CSV (with definitions)" and confirm | **Every word in your vocabulary list**, to Youdao Dictionary's public endpoint, to fill the Definition column | **Off by default**: skip this menu item and nothing is sent; plain "Export as CSV" is fully offline |

When a request fails, **nothing is shown** in the UI (no error dialog, no error message). Definitions are cached
for the current session only and are **never written to the database**.

Everything else works fully offline: your data is a local SQLite file (`KM2.dat`) and device access goes over USB.

The first two cannot be turned off; the definition export is off by default and only happens if you pick it. If you need a
**fully offline** build, compile it yourself with these calls removed — the project is open source (GPL-3.0).

## Screenshots

<img src="docs/screenshots/01.png" width="100%">
<img src="docs/screenshots/02.png" width="100%">
<img src="docs/screenshots/03.png" width="100%">
<img src="docs/screenshots/04.png" width="100%">
<img src="docs/screenshots/05.png" width="100%">

## Star ⭐ History

<a href="https://star-history.com/#lzcapp/KindleMate2&Date">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=lzcapp/KindleMate2&type=Date&theme=dark" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=lzcapp/KindleMate2&type=Date" />
   <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=lzcapp/KindleMate2&type=Date" />
 </picture>
</a>

## Third-party components

The macOS package bundles the following libraries (**unmodified**, dynamically linked) to talk to Kindles
in MTP mode (Kindles released in 2024 and later — 12th-gen Paperwhite, Colorsoft, Scribe — do not mount as
a disk on macOS):

| Library | Version | License | Purpose |
| --- | --- | --- | --- |
| [libmtp](https://libmtp.sourceforge.io/) | 1.1.23 | LGPL-2.1-or-later | MTP implementation |
| [libusb](https://libusb.info/) | 1.0.30 | LGPL-2.1-or-later | USB transport used by libmtp |

As required by LGPL-2.1: the full license texts ship inside the bundle at
`KindleMate2.app/Contents/Resources/licenses/`, and the **corresponding sources are published on the same
release page** (`libmtp-1.1.23.tar.gz`, `libusb-1.0.30.tar.bz2`). Under LGPL-2.1 clause 6b you may replace
the dylibs in `Contents/Frameworks` with your own compatible builds (re-sign afterwards with an ad-hoc
signature: `codesign --force --deep --sign - "/Applications/Kindle Mate 2.app"`).

Building and bundling is done by [`scripts/bundle-libmtp.sh`](scripts/bundle-libmtp.sh) (builds universal
binaries from the upstream sources above, covering both osx-arm64 and osx-x64) and can be run locally
outside CI.

**Linux does not bundle these libraries**: libmtp / libusb are available as distribution packages, and
shipping another copy would both bloat the package and duplicate the LGPL obligations. Install them from
your distribution instead:

```bash
sudo apt install libmtp9 libusb-1.0-0        # Debian / Ubuntu
sudo dnf install libmtp libusb1              # Fedora / RHEL
sudo pacman -S libmtp libusb                 # Arch
```

Without them, USB mass storage (pre-2024 Kindles) still works; only MTP devices will be unavailable, and
the reason is written to the log.
