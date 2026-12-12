# Goldberg Steam Emulator — source provenance

This folder holds the exact upstream source that RobinHood's **Legacy Stable** backend is built from.
It is kept verbatim so every Legacy binary can be rebuilt and traced back to this one archive.

| Field | Value |
| :--- | :--- |
| Upstream project | Goldberg Steam Emulator by Mr_Goldberg |
| Upstream repository | https://gitlab.com/Mr_Goldberg/goldberg_emulator |
| Archive | `goldberg_emulator-master.zip` |
| Upstream commit | `475342f0d8b2bd7eb0d93bd7cfdd61e3ae7cda24` (recorded in the ZIP comment by the git archive export) |
| Commit date | 2023-05-09 (timestamp of every entry in the archive) |
| Archive SHA-256 | `be045ca5df9e2173b1c3bd6858e0daf565e07f41aa6c0209073a809accb8c3f0` |
| Archive size | 2,828,829 bytes, 548 entries, source only (no prebuilt binaries) |
| License | GNU LGPL-3.0-or-later, see `LICENSE` |

## Files in this folder

- `goldberg_emulator-master.zip` — the supplied archive, byte-identical to the original. Never edit it.
- `LICENSE` — the upstream LGPL-3.0 license text, copied unchanged from the archive.
- `Readme_release.txt` — the upstream user readme, copied unchanged. It documents the `steam_settings`
  text-file configuration that Legacy Stable uses.
- `PROVENANCE.md` — this file.

## How the archive is used

`tools\build-legacy-engine.ps1` verifies the archive's SHA-256 against the value above before doing
anything else, extracts it into an isolated folder under `artifacts\legacy-build\`, runs the upstream
`build_win_release.bat`, and packages only the authentic regular build outputs (x86 `steam_api.dll`,
x64 `steam_api64.dll`) plus `LICENSE` and `Readme_release.txt` into `src\Assets\LegacyEngine.zip`
with a SHA-256 manifest. A different archive is refused unless you pass its expected hash explicitly.

The only change made to the extracted copy (never to the archive) is the line endings of the 10
`.bat` files: the archive stores them LF-only, and `cmd.exe` cannot find `goto` labels in LF batch
files, which breaks upstream's `build_env_x86.bat` / `build_env_x64.bat`. They are rewritten with CRLF,
with no other byte changed. No C/C++ source file is touched.

## Building requirements

What upstream needs, and what `tools\setup-dev-toolchain.ps1` installs:

- Visual Studio C++ x86/x64 tools. Upstream looks for 2017/2019/2022 Community or Build Tools under
  `Program Files (x86)`; any other Visual Studio (e.g. Enterprise on CI) is used through upstream's own
  `sdk_standalone\set_vars32.bat` / `set_vars64.bat` hook, which the build script creates.
- Static protobuf, laid out as `..\vcpkg\installed\x86-windows-static` and `x64-windows-static` (see
  upstream `build_set_protobuf_directories.bat`). Upstream CI used protobuf 3.21, so the vcpkg ports
  tree is pinned to release 2023.04.15 (protobuf 3.21.12, no Abseil). That release's own vcpkg tool is
  too old for MSVC 14.40+, so the vcpkg tool is pinned separately (2024-03-14, SHA-256 checked), and its
  pruned msys2 pkg-config is replaced by the same pkg-config 0.29.2 from the current MSYS2 repository
  (SHA-256 pinned). All pins live in `tools\legacy-build-inputs.ps1`; changing any of them, the source
  archive or the build script marks the embedded payload stale and `build.bat` rebuilds it.

Verified build (2026-12-12): MSVC cl 19.44.35230 (VC tools 14.44.35207), Windows SDK 10.0.26100.0,
x86 `steam_api.dll` (machine 0x14C) and x64 `steam_api64.dll` (machine 0x8664), 1,196 exports each.
The exact toolchain of every build is recorded in `src\Assets\LegacyEngine.manifest.json`.

## License obligations

Goldberg is LGPL-3.0-or-later. RobinHood redistributes the emulator libraries built from this unmodified source, so this
folder keeps the license text and the complete corresponding source next to the build that uses them.
RobinHood itself is GPL-3.0, which is compatible.
