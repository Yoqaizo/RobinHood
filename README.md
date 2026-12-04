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
* 🌐 **LAN & Radmin VPN Hub:** Detects Radmin VPN, ZeroTier, Hamachi, Tailscale, and local LAN adapters with 1-click IP copy, live friend ping (`ms`), custom peer broadcasts, and direct Lobby Connect.
* 🛡️ **Atomic 1-Click Undo:** Every modified file is journaled and backed up (`*.robinhood.backup`) before patching so you can restore any game folder cleanly in one click.
* 🛠️ **Built-In Auto-Fixes & Health Check:** Live diagnostics plus 1-click reversible fixes for Steam Overlay Error 126, Registry Error 2, Epic EOS (`EOS_Connect`), and OnlineFix/Unsteam conflicts.
* 🎯 **DLC Unlocker, Achievements & Overlay HUD:** Unlock DLCs with real Steam titles, generate offline `achievements.json` + icons, and customize Shift+Tab overlay, FPS counter, fonts, and WAV sounds.
* 💾 **Instant Auto-Save & Launch Options:** Every setting saves automatically with zero Apply buttons. Includes per-game Launch Arguments, Run as Administrator, and a collapsible Activity Console.
* 🎨 **Customization & 5 Languages:** 8 Steam-style themes, custom translucent wallpapers (up to 90% opacity), 3 switchable app icons, portable ZIP settings backup, SHA-256 self-updater, and UI support for English, فارسی, Русский, العربية, and Español.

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
