<div align="center">

# 🏹 RobinHood

**Modern Windows GUI for Goldberg Steam Emulator (`gbe_fork`)**  
Everything built in: drop a game folder, click once, and play.

[![Windows x64](https://img.shields.io/badge/Platform-Windows%20x64-0078D6?style=for-the-badge&logo=windows)](https://github.com/Yoqaizo/RobinHood/releases/latest)
[![.NET 8 WPF](https://img.shields.io/badge/.NET%208-WPF-512BD4?style=for-the-badge&logo=dotnet)](https://dotnet.microsoft.com/)
[![License: GPL-3.0](https://img.shields.io/badge/License-GPL--3.0-59BF40?style=for-the-badge)](LICENSE)
[![Latest Release](https://img.shields.io/github/v/release/Yoqaizo/RobinHood?style=for-the-badge&color=1A9FFF)](https://github.com/Yoqaizo/RobinHood/releases/latest)

[⬇️ Download Latest Release](https://github.com/Yoqaizo/RobinHood/releases/latest) · [🐛 Report Issue](https://github.com/Yoqaizo/RobinHood/issues)

</div>

---

## ✨ About

**RobinHood** is a lightweight, standalone Windows desktop app built with **C# (.NET 8 WPF)** for managing and patching games with Goldberg Steam Emulator (`gbe_fork`).  
No hunting for DLLs, no external core downloads, and no manual `.ini` editing. The emulator runtime and Epic EOS fix are packed straight inside the executable.

---

## 🚀 Features

* ⚡ **1-Click Auto-Patcher:** Drop or pick any game folder to auto-detect the Steam AppID, pull cover art & metadata, and patch in one click.
* 📦 **100% Built-In Engine:** The `gbe_fork` runtime and Nemirtingas Epic EOS emulator are embedded inside `RobinHood.exe` and work completely offline.
* 🏹 **Two Engines, Per Game:** Choose **Legacy Stable** (the original Goldberg Emulator) or **Next-Gen** (Detanup01 GBE Fork, with Regular Stable, Experimental Overlay and ColdClientLoader modes) for each game, and switch safely any time.
* 🌐 **LAN & Radmin VPN Hub:** Detects Radmin VPN, ZeroTier, Hamachi, Tailscale, and local LAN adapters with 1-click IP copy, live friend ping (`ms`), custom peer broadcasts, and direct Lobby Connect.
* 🛡️ **Atomic 1-Click Undo:** Every modified file is journaled and backed up (`*.robinhood.backup`) before patching so you can restore any game folder cleanly in one click.
* 🛠️ **Built-In Auto-Fixes & Health Check:** Live diagnostics plus 1-click reversible fixes for Steam Overlay Error 126, Registry Error 2, Epic EOS (`EOS_Connect`), and OnlineFix/Unsteam conflicts.
* 🎯 **DLC Unlocker, Achievements & Overlay HUD:** Unlock DLCs with real Steam titles, generate offline `achievements.json` + icons, and customize Shift+Tab overlay, FPS counter, fonts, and WAV sounds.
* 💾 **Instant Auto-Save & Launch Options:** Every setting saves automatically with zero Apply buttons. Includes per-game Launch Arguments, Run as Administrator, and a collapsible Activity Console.
* 🎨 **Customization & 5 Languages:** 8 Steam-style themes, custom translucent wallpapers (up to 90% opacity), 3 switchable app icons, portable ZIP settings backup, SHA-256 self-updater, and UI support for English, فارسی, Русский, العربية, and Español.

---

## 🏹 Engines: Legacy Stable and Next-Gen

RobinHood can patch a game with either of two emulator engines. You pick one when you add a game on **Home**, and you can change it per game in **Library** at any time.

| | **Legacy Stable** | **Next-Gen** |
| :--- | :--- | :--- |
| Engine | Original Goldberg Emulator by Mr_Goldberg | GBE Fork by Detanup01 |
| Modes | None, it is the classic regular build | Regular Stable, Experimental Overlay, ColdClientLoader |
| How it patches | Replaces `steam_api.dll` / `steam_api64.dll` | Replaces the DLLs, or starts the game through ColdClientLoader without touching them |
| Settings files | Plain text in `steam_settings` (`force_account_name.txt`, `DLC.txt`, `custom_broadcasts.txt`, ...) | `configs.user.ini`, `configs.main.ini`, `configs.app.ini`, `configs.overlay.ini` |
| Shift+Tab overlay | No | Experimental Overlay and ColdClientLoader |
| Architectures | x86 and x64 | x86 and x64 |

**The three Next-Gen modes**

* **Regular Stable:** steady DLL replacement without the overlay.
* **Experimental Overlay:** adds the Shift+Tab overlay, invites and achievement popups.
* **ColdClientLoader:** starts the game through a loader and leaves the game's own DLLs untouched. Needs the game's `.exe`.

**How choosing works**

* On **Home**, pick or drop a game folder and a two-card picker appears. Nothing is pre-selected and nothing is changed until you press **Confirm & Patch**. Cancel or Escape leaves the game and your library exactly as they were.
* In **Library**, the **Engine Backend** and **Next-Gen Mode** selectors only change what you want; press **PATCH** to apply it. The status line shows what is selected, what is actually deployed, the engine version and architecture, and when a PATCH is needed.
* Switching engines first removes the old one through the Undo journal and checks it is gone, so Legacy Stable and Next-Gen files are never mixed. If a patch fails halfway, RobinHood restores the original files.
* Settings Legacy Stable does not support, such as overlay options, are kept for the game and come back when you switch it to Next-Gen.
* Games added before 0.9.2 keep using Next-Gen with the mode they already had.

**Out of the box**

Both engines, for both x86 and x64 games, are inside `RobinHood.exe` (and therefore inside the installer and the portable ZIP). There is nothing to download, install or build as a user.

**Known limitations**

* The Support fixes for the overlay and the Steam registry install Next-Gen files, so they ask you to switch a Legacy Stable game to Next-Gen first.

---

## ⬇️ Download & Install

Get the latest build from the [**Releases**](https://github.com/Yoqaizo/RobinHood/releases/latest) page:

* **`RobinHood-Setup-vX.X.exe`** - Standard Windows installer with Start Menu / Desktop shortcuts.
* **`RobinHood-Portable-vX.X-win-x64.zip`** - Standalone single-file executable, no installation required.
* **`SHA256SUMS.txt`** - Checksums to verify file integrity.

---

## 🛠️ Build from Source

Requires **Windows (x64)** and the **[.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)**:

```bash
# Build
dotnet build src/RobinHood.csproj -c Release

# Run tests
dotnet test tests/RobinHood.Tests/RobinHood.Tests.csproj -c Release

# Publish standalone single-file EXE
dotnet publish src/RobinHood.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

The standalone binary will be created at `publish/win-x64/RobinHood.exe`.

### How the Legacy Stable engine is built (developers only)

The compiled Legacy Stable payload (`src/Assets/LegacyEngine.zip` + its SHA-256 manifest) is part of the repository, just like the Next-Gen one, so the commands above work on any machine with the .NET 8 SDK.

It is produced from the exact original Goldberg source kept in [`third_party/goldberg_emulator`](third_party/goldberg_emulator/PROVENANCE.md) (upstream commit `475342f0`, archive SHA-256 `be045ca5df9e2173b1c3bd6858e0daf565e07f41aa6c0209073a809accb8c3f0`), for x86 and x64, with the upstream build scripts unchanged. To rebuild it from source on a clean development machine:

```bash
# one time: Visual Studio 2022 Build Tools (C++), vcpkg 2023.04.15 and static protobuf 3.21 (x86 + x64)
powershell -ExecutionPolicy Bypass -File tools/setup-dev-toolchain.ps1

# the release build recompiles Legacy Stable automatically when it is missing or out of date
build.bat --rebuild-legacy
```

The build verifies both engine payloads against their manifests and stops if either is missing or does not match.

---

## 🙌 Credits

* **Creator:** [Yoqaizo](https://github.com/Yoqaizo)
* **Designer:** Rexrot
* **Special Thanks:** isadi, soli, iliyas
* **GBE Fork:** [Detanup01](https://github.com/Detanup01/gbe_fork)
* **Original Goldberg Emulator:** [Mr_Goldberg](https://gitlab.com/Mr_Goldberg/goldberg_emulator)

---

## ⚠️ Disclaimer & License

RobinHood is an independent open-source project provided **"as-is"** at your own risk, with no warranty or liability of any kind.  
Licensed under the **[GNU General Public License v3.0 (GPL-3.0)](LICENSE)**.
