<#
.SYNOPSIS
    Builds RobinHood's "Legacy Stable" engine payload from the pinned ORIGINAL Goldberg source.

.DESCRIPTION
    1. Verifies third_party\goldberg_emulator\goldberg_emulator-master.zip against its pinned SHA-256.
    2. Checks the toolchain the upstream build scripts require (Visual Studio C++ in a location the
       upstream build_env_x86/x64.bat recognise, and static protobuf from vcpkg).
    3. Extracts the source into a NEW isolated folder under artifacts\legacy-build\<timestamp>\ and
       runs the upstream build_win_release.bat there, unchanged. The original ZIP is only read.
    4. Packages only the authentic regular-build outputs (x86\steam_api.dll, x64\steam_api64.dll)
       plus the LGPL license into src\Assets\LegacyEngine.zip, and writes its SHA-256 manifest.

    Nothing outside artifacts\legacy-build\ and src\Assets\LegacyEngine.* is written. An existing
    LegacyEngine.zip / manifest is copied to the build folder before being replaced.

.PARAMETER CheckOnly
    Only verify the source archive and the toolchain; build nothing. Useful in CI.

.NOTES
    Exit codes: 0 ok, 2 bad arguments or missing input, 3 toolchain missing,
                4 source archive hash mismatch, 5 upstream build failed, 6 packaging failed.
#>
[CmdletBinding()]
param(
    [string]$SourceArchive,
    [string]$ExpectedSha256,
    [string]$VcpkgRoot,
    [string]$OutputDir,
    [string]$WorkRoot,
    [switch]$CheckOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

function Step([string]$m) { Write-Host "[legacy] $m" }
function Fail([int]$code, [string]$m) { Write-Host "[legacy] ERROR: $m" -ForegroundColor Red; exit $code }

$repoRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'legacy-build-inputs.ps1')   # pins: source hash, vcpkg tag, protobuf version, triplets
if (-not $ExpectedSha256) { $ExpectedSha256 = $script:LegacyPins.SourceSha256 }
if (-not $SourceArchive) { $SourceArchive = Join-Path $repoRoot 'third_party\goldberg_emulator\goldberg_emulator-master.zip' }
if (-not $OutputDir)     { $OutputDir     = Join-Path $repoRoot 'src\Assets' }
if (-not $WorkRoot)      { $WorkRoot      = Join-Path $repoRoot 'artifacts\legacy-build' }
if (-not $VcpkgRoot)     { $VcpkgRoot     = $env:VCPKG_ROOT }
if (-not $VcpkgRoot) {
    # Convention used by tools\setup-dev-toolchain.ps1: <parent of the project>\toolchain\vcpkg
    $sibling = Join-Path (Split-Path -Parent $repoRoot) 'toolchain\vcpkg'
    if (Test-Path -LiteralPath (Join-Path $sibling 'installed')) { $VcpkgRoot = $sibling }
}

try {
    # ---- 1. Source provenance -------------------------------------------------------------
    if (-not (Test-Path -LiteralPath $SourceArchive -PathType Leaf)) { Fail 2 "Source archive not found: $SourceArchive" }
    $actualSha = (Get-FileHash -LiteralPath $SourceArchive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualSha -ne $ExpectedSha256.ToLowerInvariant()) {
        Fail 4 "Source archive SHA-256 is $actualSha but $ExpectedSha256 is pinned. Refusing to build from an unverified source. Pass -ExpectedSha256 only if you deliberately changed the source."
    }
    Step "Source verified: $(Split-Path -Leaf $SourceArchive) sha256 $actualSha"

    # ---- 2. Toolchain ---------------------------------------------------------------------
    # The upstream build_env_x86.bat / build_env_x64.bat only look in these places.
    $x86Base = ${env:ProgramFiles(x86)}
    $vcvarsCandidates = @(
        "$x86Base\Microsoft Visual Studio\2019\Community\VC\Auxiliary\Build\vcvars32.bat",
        "$x86Base\Microsoft Visual Studio\2017\Community\VC\Auxiliary\Build\vcvars32.bat",
        "$x86Base\Microsoft Visual Studio\2019\BuildTools\VC\Auxiliary\Build\vcvars32.bat",
        "$x86Base\Microsoft Visual Studio\2017\BuildTools\VC\Auxiliary\Build\vcvars32.bat",
        "$x86Base\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvars32.bat",
        "$x86Base\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars32.bat"
    )
    $vcvars = $vcvarsCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    $vcvars64 = $null
    $useStandaloneShim = $false
    if (-not $vcvars) {
        # Any other Visual Studio 2017+ with the C++ x86/x64 tools (e.g. Enterprise on CI runners, or
        # Community under Program Files). Upstream supports this through its own documented hook,
        # sdk_standalone\set_vars32.bat / set_vars64.bat, which is consulted when the default paths are absent.
        $vswhere = Join-Path $x86Base 'Microsoft Visual Studio\Installer\vswhere.exe'
        if (Test-Path -LiteralPath $vswhere) {
            $vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
            if ($vsPath) {
                $c32 = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars32.bat'
                $c64 = Join-Path $vsPath 'VC\Auxiliary\Build\vcvars64.bat'
                if ((Test-Path -LiteralPath $c32) -and (Test-Path -LiteralPath $c64)) { $vcvars = $c32; $vcvars64 = $c64; $useStandaloneShim = $true }
            }
        }
    }
    $problems = New-Object System.Collections.Generic.List[string]
    if (-not $vcvars) {
        $problems.Add('No Visual Studio C++ x86/x64 toolchain found. Run tools\setup-dev-toolchain.ps1 once (installs Visual Studio 2022 Build Tools).')
    }
    else { Step ("MSVC: $vcvars" + $(if ($useStandaloneShim) { ' (via upstream sdk_standalone hook)' } else { '' })) }

    $triplets = @('x86-windows-static', 'x64-windows-static')
    if (-not $VcpkgRoot) {
        $problems.Add('vcpkg not found. Run tools\setup-dev-toolchain.ps1 once, or pass -VcpkgRoot <folder> / set VCPKG_ROOT.')
    }
    else {
        foreach ($t in $triplets) {
            $inst = Join-Path $VcpkgRoot "installed\$t"
            $lib = @('lib\libprotobuf-lite.lib', 'lib\libprotobuf.lib') | ForEach-Object { Join-Path $inst $_ } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
            $protoc = Join-Path $inst 'tools\protobuf\protoc.exe'
            if (-not $lib) { $problems.Add("protobuf library missing for $t under $inst (vcpkg install protobuf:$t).") }
            if (-not (Test-Path -LiteralPath $protoc)) { $problems.Add("protoc.exe missing for $t at $protoc.") }
        }
        # The dependency must be exactly the pinned version: a different protobuf is a different build.
        $status = Join-Path $VcpkgRoot 'installed\vcpkg\status'
        $pb = $script:LegacyPins.ProtobufVersion
        if (Test-Path -LiteralPath $status) {
            # vcpkg keeps a compacted 'status' file plus an ordered journal in 'updates\'; the last record wins.
            $sources = @($status) + @(Get-ChildItem -LiteralPath (Join-Path (Split-Path -Parent $status) 'updates') -File -ErrorAction SilentlyContinue | Sort-Object Name | ForEach-Object { $_.FullName })
            $blocks = foreach ($src in $sources) { ((Get-Content -LiteralPath $src -Raw) -replace "`r", '') -split "`n`n" }
            foreach ($t in $triplets) {
                $last = $blocks | Where-Object { $_ -match '(?m)^Package: protobuf$' -and $_ -match "(?m)^Architecture: $t$" -and $_ -notmatch '(?m)^Feature:' } | Select-Object -Last 1
                $hit = if ($last -and $last -match '(?m)^Status: install ok installed$') { $last } else { $null }
                if (-not $hit) { $problems.Add("protobuf:$t is not installed in $VcpkgRoot.") }
                elseif ($hit -notmatch "(?m)^Version: $([regex]::Escape($pb))$") {
                    $problems.Add("protobuf:$t is $(([regex]::Match($hit, '(?m)^Version: (.+)$')).Groups[1].Value) but $pb is pinned (vcpkg $($script:LegacyPins.VcpkgTag)).")
                }
            }
        }
        else { $problems.Add("vcpkg status database not found at $status.") }
    }

    if ($problems.Count -gt 0) {
        foreach ($p in $problems) { Write-Host "  MISSING: $p" -ForegroundColor Yellow }
        Fail 3 "Toolchain incomplete; nothing was built."
    }
    Step 'Toolchain OK.'
    if ($CheckOnly) { Step 'CheckOnly: done.'; exit 0 }

    # ---- 3. Isolated upstream build ---------------------------------------------------------
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $work = Join-Path $WorkRoot $stamp
    if (Test-Path -LiteralPath $work) { Fail 2 "Work folder already exists: $work" }
    New-Item -ItemType Directory -Path $work | Out-Null
    Step "Extracting source into $work"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($SourceArchive, $work)
    $src = Join-Path $work 'goldberg_emulator-master'
    if (-not (Test-Path -LiteralPath (Join-Path $src 'build_win_release.bat'))) { Fail 5 'Extracted source has no build_win_release.bat.' }

    # The archive's .bat files have LF-only line endings (git archive export). cmd.exe cannot reliably find
    # 'goto' labels in LF files, which breaks upstream's build_env_x86/x64.bat. Normalise the EXTRACTED copy
    # to CRLF: line endings only, no other byte changes. The pinned source archive itself is never modified.
    $crlfFixed = 0
    foreach ($bat in Get-ChildItem -LiteralPath $src -Recurse -File -Filter '*.bat') {
        $bytes = [System.IO.File]::ReadAllBytes($bat.FullName)
        $text = [System.Text.Encoding]::GetEncoding(28591).GetString($bytes)   # byte-preserving
        if ($text.Contains("`n") -and -not $text.Contains("`r`n")) {
            [System.IO.File]::WriteAllBytes($bat.FullName, [System.Text.Encoding]::GetEncoding(28591).GetBytes($text.Replace("`n", "`r`n")))
            $crlfFixed++
        }
    }
    Step "Normalised line endings of $crlfFixed upstream .bat files to CRLF (content unchanged)."

    if ($useStandaloneShim) {
        # Upstream's own hook for toolchains outside its default paths (added files only; no upstream file changes).
        $shimDir = Join-Path $src 'sdk_standalone'
        New-Item -ItemType Directory -Path $shimDir | Out-Null
        Set-Content -LiteralPath (Join-Path $shimDir 'set_vars32.bat') -Value "@call `"$vcvars`"" -Encoding ASCII
        Set-Content -LiteralPath (Join-Path $shimDir 'set_vars64.bat') -Value "@call `"$vcvars64`"" -Encoding ASCII
        Step "Using sdk_standalone hook -> $(Split-Path -Parent $vcvars)"
    }

    # Upstream expects ..\vcpkg next to the source folder; link it (a junction creates no copy).
    $vcpkgLink = Join-Path $work 'vcpkg'
    & cmd.exe /c "mklink /J `"$vcpkgLink`" `"$VcpkgRoot`"" | Out-Null
    if (-not (Test-Path -LiteralPath $vcpkgLink)) { Fail 5 "Could not link vcpkg at $vcpkgLink" }

    Step 'Running upstream build_win_release.bat...'
    $logFile = Join-Path $work 'build.log'
    # Upstream calls its helper scripts by bare name ("call build_env_x86.bat"); make sure cmd resolves them
    # from the current folder even where NoDefaultCurrentDirectoryInExePath is set.
    & cmd.exe /c "set NoDefaultCurrentDirectoryInExePath=&& cd /d `"$src`" && call .\build_win_release.bat > `"$logFile`" 2>&1"
    $x86 = Join-Path $src 'release\steam_api.dll'
    $x64 = Join-Path $src 'release\steam_api64.dll'
    foreach ($f in @($x86, $x64)) {
        if (-not (Test-Path -LiteralPath $f)) { Fail 5 "Upstream build did not produce $f. See $logFile" }
    }

    function Get-Machine([string]$p) {
        $b = [System.IO.File]::ReadAllBytes($p)
        $o = [BitConverter]::ToInt32($b, 0x3C)
        return [BitConverter]::ToUInt16($b, $o + 4)
    }
    if ((Get-Machine $x86) -ne 0x014c) { Fail 5 'steam_api.dll is not an x86 binary.' }
    if ((Get-Machine $x64) -ne 0x8664) { Fail 5 'steam_api64.dll is not an x64 binary.' }
    Step 'Built and verified x86\steam_api.dll and x64\steam_api64.dll.'

    # ---- 4. Package -----------------------------------------------------------------------
    $zipOut = Join-Path $OutputDir 'LegacyEngine.zip'
    $manifestOut = Join-Path $OutputDir 'LegacyEngine.manifest.json'
    foreach ($existing in @($zipOut, $manifestOut)) {
        if (Test-Path -LiteralPath $existing) {
            Copy-Item -LiteralPath $existing -Destination (Join-Path $work ('previous-' + (Split-Path -Leaf $existing)))
            Step "Kept a copy of the previous $(Split-Path -Leaf $existing) in $work"
        }
    }

    $tmpZip = Join-Path $work 'LegacyEngine.zip'
    $za = [System.IO.Compression.ZipFile]::Open($tmpZip, 'Create')
    try {
        $entries = [ordered]@{
            'x86/steam_api.dll'    = $x86
            'x64/steam_api64.dll'  = $x64
            'LICENSE.txt'          = (Join-Path $src 'LICENSE')
            'Readme_release.txt'   = (Join-Path $src 'Readme_release.txt')
        }
        foreach ($k in $entries.Keys) {
            $e = $za.CreateEntry($k, [System.IO.Compression.CompressionLevel]::Optimal)
            $e.LastWriteTime = [DateTimeOffset]::new(2023, 5, 9, 0, 0, 0, [TimeSpan]::Zero)
            $es = $e.Open(); $fs = [System.IO.File]::OpenRead($entries[$k])
            try { $fs.CopyTo($es) } finally { $fs.Dispose(); $es.Dispose() }
        }
    }
    finally { $za.Dispose() }

    # Provenance: the exact compiler and Windows SDK the upstream scripts actually used.
    $probeCmd = "call `"$vcvars`" >nul 2>&1 && cl 2>&1 | findstr /C:`"Version`" && echo SDK=!WindowsSDKVersion! && echo VCTOOLS=!VCToolsVersion!"
    $tc = (& cmd.exe /v:on /c $probeCmd) -join ' '
    $clVer = ([regex]::Match($tc, 'Version ([0-9.]+)')).Groups[1].Value
    $sdkVer = ([regex]::Match($tc, 'SDK=([0-9.]+)')).Groups[1].Value
    $vcTools = ([regex]::Match($tc, 'VCTOOLS=([0-9.]+)')).Groups[1].Value
    $toolchain = "MSVC cl $clVer (VC tools $vcTools); Windows SDK $sdkVer; vcpkg ports $($script:LegacyPins.VcpkgTag) + tool $($script:LegacyPins.VcpkgToolVersion); protobuf $($script:LegacyPins.ProtobufVersion) static ($($script:LegacyPins.Triplets))"
    Step "Toolchain: $toolchain"

    # Generate the manifest for the new zip while both are still in the work folder, and replace the
    # pair in src\Assets only after that succeeded, so a failure never leaves a mismatched zip/manifest.
    $tmpManifest = Join-Path $work 'LegacyEngine.manifest.json'
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'engine-manifest.ps1') -Mode Generate `
        -Payload $tmpZip -Manifest $tmpManifest -Engine legacy-stable -DisplayName 'Legacy Stable' `
        -Upstream 'Mr_Goldberg/goldberg_emulator' -UpstreamVersion 'master 475342f0 (2023-05-09)' `
        -SourceArchive $SourceArchive -Notes 'Authentic regular build (x86 + x64) from the pinned upstream source with upstream build_win_release.bat; only the line endings of the extracted .bat files were normalised to CRLF so cmd.exe can run them.' `
        -BuildInputsSha256 (Get-LegacyBuildInputsHash) -Toolchain $toolchain
    if ($LASTEXITCODE -ne 0) { Fail 6 'Manifest generation failed; src\Assets was not changed.' }

    Copy-Item -LiteralPath $tmpZip -Destination ($zipOut + '.tmp') -Force
    Copy-Item -LiteralPath $tmpManifest -Destination ($manifestOut + '.tmp') -Force
    Move-Item -LiteralPath ($zipOut + '.tmp') -Destination $zipOut -Force
    Move-Item -LiteralPath ($manifestOut + '.tmp') -Destination $manifestOut -Force

    Step "Done. Rebuild RobinHood to embed Legacy Stable: build.bat"
    exit 0
}
catch {
    Fail 6 $_.Exception.Message
}
