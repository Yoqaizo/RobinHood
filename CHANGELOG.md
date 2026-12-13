# Changelog

All notable changes to **RobinHood** are documented here.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [1.0.1] - 2026-12-13

* New RobinHood v1.0.1 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [1.0.0] - 2026-12-13

### Added
* ⬆️ **Update Button & Reliable Self-Update:** RobinHood checks for a newer stable release in the background on every start (one request, one retry, then quiet until the next start: it never blocks the window and never repeats error messages). When a verified newer release exists, a small **Update** button appears in the top-left corner. The update page shows the current and new version, real download progress with sizes, verification, installation and the result, with Cancel and Retry.
* 🛟 **Updates That Cannot Break Your Install:** The installer is downloaded to a separate staging folder, resumes interrupted downloads when the server allows it (checked with ETag / Last-Modified), retries a limited number of times, and is installed only after its SHA-256 (from the release's checksum file), size and installer version all match. RobinHood then closes, the installer replaces the files in the same folder (restoring the previous files by itself if anything fails) and restarts RobinHood, which confirms the new version. Your library, game settings, engines, saves and preferences live outside the program folder and are never touched.

### Fixed
* 📜 **Installer License Page:** "I accept the agreement" can be selected right away; you no longer have to scroll to the very bottom first. It is still never pre-selected, Next stays disabled until you accept, and the complete text can still be scrolled and read.
* 🔢 **Correct Version Comparison:** Pre-releases (for example 1.1.0-beta) are never offered as updates and are ordered before their release; a failed update check is no longer treated as "up to date".
* 🔁 **Restart After Updating:** After an in-app update the installer starts RobinHood again, and the new version waits for the previous one to finish closing instead of quitting.

### Security
* 🔏 **Honest Update Verification:** An update runs only if its size, SHA-256 (from the release's checksum file) and installer version all match, and the file is checked again, locked, right before it starts. This protects against corrupted or swapped downloads; it is not a publisher signature (releases are not code-signed).

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [1.0.1] - 2026-12-13

* New RobinHood v1.0.1 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [0.9.2] - 2026-12-12

### Added
* 🏹 **Two Engines, Your Choice:** Every game can now use **Legacy Stable** (the original Goldberg Emulator) or **Next-Gen** (Detanup01 GBE Fork). Next-Gen keeps its three modes: Regular Stable, Experimental Overlay and ColdClientLoader.
* 🃏 **Engine Picker on Home:** Picking or dropping a game folder opens a two-card picker. Nothing is chosen for you and nothing is patched until you confirm; Cancel and Escape leave the game and your library exactly as they were.
* 📚 **Per-Game Engine in Library:** New Engine Backend selector next to the Next-Gen Mode selector, plus a status line showing what you picked, what is actually deployed, its version and architecture, and when a PATCH is needed to switch. Changing the selector never patches on its own.
* 🧬 **Legacy Stable Backend, Built In:** The original Goldberg Emulator, compiled for x86 and x64 and embedded in `RobinHood.exe` next to Next-Gen. Separate engine service, payload, SHA-256 manifest, cache folder and version tag, with its own config writer that only uses the plain-text `steam_settings` files the original Goldberg reads (`force_*.txt`, `DLC.txt`, `custom_broadcasts.txt`, `offline.txt` and friends). Built from the exact source pinned in `third_party/goldberg_emulator` (commit `475342f0`, SHA-256 `be045ca5…`).
* 🧪 **26 New Tests:** Library migration, engine picker rules, path validation, payload integrity, Legacy config and deployment, backend switching, rollback safety, INI merging and update verification.

### Changed
* 🔄 **Safe Engine Switching:** Switching a game between Legacy Stable and Next-Gen first undoes the old engine through the journal and verifies it is gone, so the two are never mixed. If anything fails, the game folder is restored instead of being left half-patched.
* 🎯 **Every Patch Path Uses the Chosen Engine:** Home, Library PATCH, Update All, background settings sync and Launch all follow the per-game selection. Update All refreshes the engine already deployed and never switches a game behind your back.
* 🗂️ **Drop Several Games at Once:** Every dropped folder or `.exe` is handled in turn; nothing is silently ignored, and system folders or drive roots are refused.
* 🧩 **Settings Merge Instead of Overwrite:** `configs.*.ini` updates now change only RobinHood's own keys and keep any extra keys, sections and comments you or newer gbe_fork versions added.

### Fixed
* 🎯 **Update All Keeps the Deployed Mode:** Update All re-deploys exactly the engine and mode that are on disk. It used to take the Next-Gen mode from the selector, so a game switched to ColdClientLoader but not yet patched got the loader while Regular was recorded, and PLAY then started the game without the emulator.
* 🔒 **No Overlapping Disk Work:** Undo All, the Support fixes and achievement generation now share the patch lock, so they can never run at the same time as a patch or a background settings sync on the same game. A settings sync queued behind an engine switch now writes the new engine's format, never the previous one.
* 🧭 **Correct Engine for Added Folders:** A folder that is already patched is recorded with the engine really on disk (Legacy Stable or Next-Gen) as soon as it is added, so Launch and Update All follow it immediately; re-adding a Legacy game no longer replaces its saved settings with defaults.
* 💾 **Legacy Saves Found:** Open/Backup Saves, playtime and achievements look in original Goldberg's own save folder for Legacy Stable games.
* 🧷 **Safer Quick Patch Cancel:** Cancelling the AppID prompt during a Home quick patch now undoes the new library entry or the engine choice it had staged.
* ⌨️ **Enter on Cancel:** Pressing Enter while the Cancel button has focus in the engine window cancels instead of patching.
* 🧩 **Metadata Lands on the Right Game:** Steam lookups and achievement downloads that finish after you selected another game no longer write onto that game; pending AppID and launch-option edits are saved to their own game before switching.
* 🗂️ **Unreadable Settings Kept:** An unreadable `preferences.json` is copied aside before defaults replace it, and both it and an unreadable library are now reported when the app starts.
* 🔗 **Junctions and Symlinks:** Game scans, fixes and journal checks never follow junctions or symbolic links out of a game folder (or around in a loop).
* 🧹 **Smaller Fixes:** A corrupt rollback journal is kept once instead of on every refresh; a failed DLL ↔ ColdClient switch stops instead of deploying over a half-restored folder; the Steam shim is refreshed when its content (not only its size) changes; the update banner only offers Install when the update can be verified; scan errors are reported instead of the generic crash dialog.
* 🪟 **No Hidden Second Window:** Starting RobinHood while it is already running no longer builds a hidden second main window that could load and save the library underneath the running instance.
* 🛡️ **Undo All Kept Your Settings:** Undo All no longer resets a game's saved configuration (DLC list, profile, LAN and advanced settings) to defaults.
* 💾 **Library Could Be Lost:** An unreadable `library.json` is now backed up instead of being silently replaced by an empty library on exit.
* 🎛️ **Overlay Toggle:** Changing the Next-Gen mode now updates the overlay checkbox too, so the next PATCH no longer undoes it.
* 🪪 **SteamID Churn:** An invalid SteamID is now fixed once on the game itself instead of getting a new random value on every auto-save.
* 🔁 **No More Double Quick Patch:** A drop on Home while a quick patch is running no longer starts a second one.
* 📄 **App Manifest:** Restored the `assemblyIdentity` element that the release script had corrupted in 0.9.1.

### Security
* 🔐 **Updates Fail Closed:** An update is only downloaded and run when the release publishes a valid SHA-256 for it, and the download matches it, its expected size and a Windows executable header. The Settings page no longer promises verification when none is possible.
* 🧱 **Rollback Stays Inside the Game Folder:** Undo All ignores journal entries that point outside the game folder or through junctions, restores each backup only onto its own file, and moves aside files you changed after patching instead of overwriting them.
* ✅ **Real Integrity Checks:** Both engines and the Epic EOS emulator are verified with SHA-256 against trusted values, not just by file size; a corrupted or swapped file is detected and replaced.
* 🗝️ **Honest Registry Fix:** The RegQueryValueExW fix now uses your real Steam install when there is one, otherwise a stable RobinHood folder, and never registers a `steam.exe` that does not exist or a game folder as Steam.

### Performance
* ⚡ **Hash Once, Not Every Click:** Engine files are hashed while they are unpacked and then only re-checked once per run, so verification adds no repeated disk work.
* 💤 **Lazy Legacy:** Legacy Stable is only unpacked the first time a game uses it; startup does no extra work.
* 🚀 **Faster Start:** The engine fingerprints (SHA-256 of about 50 MB of payloads) are computed in the background after the window appears instead of before it: window shown in 597 ms instead of 636 ms (median of 7, same machine).
* 📦 **Smaller Download, Same Files:** The Next-Gen payload is re-encoded with a stronger standard Deflate encoder (identical files, names and dates; 49.4 → 47.5 MB) and the installer uses LZMA2 ultra64 with 273 fast bytes: installer 106.6 → 102.8 MB, exe 220.2 → 218.3 MB, same install time, installed files byte-identical.
* 🔎 **Less Network on Library Scans:** Covers and Steam metadata are fetched only for games a scan actually adds.

### Build / Developer Tools
* 🧰 **`build.bat`:** Reads the version from the project again, verifies the engine payloads, and adds `--test`, `--output`, `--dist` and `--skip-installer`. The defaults are unchanged.
* 🏗️ **Legacy build script:** `tools/build-legacy-engine.ps1` checks the pinned source hash and the toolchain, runs the upstream build in an isolated folder (only the line endings of the extracted `.bat` files are normalized so `cmd.exe` can run them) and packages the result with its manifest. `tools/engine-manifest.ps1` generates and verifies manifests.
* 🔁 **Legacy Stable in Every Build:** `build.bat` compiles Legacy Stable (x86 and x64) from the pinned original source whenever its payload is missing or out of date, verifies both engines against their SHA-256 manifests, and fails instead of shipping without one. `tools/setup-dev-toolchain.ps1` prepares a clean development machine in one step (VS 2022 Build Tools, vcpkg ports 2023.04.15 with the pinned vcpkg tool 2024-03-14, protobuf 3.21.12 static, pinned pkg-config). Staleness covers the source archive, the build script and every dependency pin. CI sets up the toolchain, compiles Legacy, verifies both payloads, builds, tests and publishes, in that order.
* 🧪 **Real Patch-and-Launch Tests:** Integration tests deploy the real embedded engines into test games (x86 and x64) and launch them through the same launch logic as PLAY; the game must run the deployed engine of its own architecture with the configured name and SteamID.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [1.0.1] - 2026-12-13

* New RobinHood v1.0.1 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [0.9.0] - 2026-12-04

* New RobinHood v0.9.0 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [1.0.1] - 2026-12-13

* New RobinHood v1.0.1 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [0.9.1] - 2026-12-03

* 📦 **Built-In Unified Engine:** Embedded the `gbe_fork` Windows runtime directly inside `RobinHood.exe` alongside the built-in Epic EOS fix for completely offline patching.
* ✨ **Cleaner Interface:** Removed the external Downloads / Core Manager page, footer core badge, and `.7z` import prompts.
* 🛡️ **Installer Upgrade:** Added a custom Inno Setup 7 welcome banner and full Privacy Policy, Disclaimer & GPL-3.0 scroll-to-accept agreement.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [1.0.1] - 2026-12-13

* New RobinHood v1.0.1 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [0.9.0] - 2026-12-04

* New RobinHood v0.9.0 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [1.0.1] - 2026-12-13

* New RobinHood v1.0.1 release.

## [1.0.2] - 2026-12-13

* New RobinHood v1.0.2 release.

## [0.9] - 2026-12-03

* ⚡ **1-Click Home Auto-Patch:** Drop or pick any Steam game folder to auto-detect AppID, fetch cover art & metadata, apply `Experimental + Overlay`, and open in Library.
* 🌐 **LAN & Radmin VPN Hub:** Detects Radmin VPN, ZeroTier, Hamachi, Tailscale & local adapters with 1-click IP copy, live friend ping (`ms`), peer broadcasts, and Lobby Connect.
* 🛠️ **Support Auto-Fixes & Live Health Check:** 5 reversible 1-click fixes with live per-game diagnostics and atomic `*.robinhood.backup` rollback.
* 🎨 **Customization & Auto-Save:** 8 themes, wallpapers up to 90% opacity, 3 switchable app icons, animated Activity Console toggle, Launch Arguments + Run as Admin, interactive `?` Guide, SHA-256 updater, backup ZIP, and 5 languages.
