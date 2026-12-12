<#
.SYNOPSIS
    One-time DEVELOPER setup: installs everything needed to compile RobinHood's Legacy Stable engine.
    End users never need this; the released RobinHood.exe already contains both engines.

.DESCRIPTION
    Idempotent. Each step is skipped when it is already satisfied.
      1. Visual Studio 2022 Build Tools with the C++ workload (via winget). Build Tools installs under
         "Program Files (x86)", which is where the upstream Goldberg build_env_x86/x64.bat look.
      2. vcpkg at the 2023.04.15 release, the snapshot matching the Goldberg source date, whose protobuf
         port is 3.21.12: the same 21.x line upstream's own Windows CI used.
      3. protobuf:x86-windows-static and protobuf:x64-windows-static.

    Default vcpkg location: <parent of the project>\toolchain\vcpkg (build-legacy-engine.ps1 finds it).

.NOTES
    Needs an elevated shell for step 1. Exit codes: 0 ok, 3 a step failed.
#>
[CmdletBinding()]
param(
    [string]$VcpkgRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
function Step([string]$m) { Write-Host "[setup] $m" }
function Fail([string]$m) { Write-Host "[setup] ERROR: $m" -ForegroundColor Red; exit 3 }

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $VcpkgRoot) { $VcpkgRoot = Join-Path (Split-Path -Parent $repoRoot) 'toolchain\vcpkg' }
. (Join-Path $PSScriptRoot 'legacy-build-inputs.ps1')   # single source of the pins
$vcpkgTag = $script:LegacyPins.VcpkgTag

try {
    # 1. MSVC
    $bt = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars32.bat'
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $existingVs = $null
    if (Test-Path -LiteralPath $vswhere) {
        $existingVs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
    }
    if (Test-Path -LiteralPath $bt) {
        Step 'Visual Studio 2022 Build Tools already installed.'
    }
    elseif ($existingVs -and (Test-Path -LiteralPath (Join-Path $existingVs 'VC\Auxiliary\Build\vcvars32.bat'))) {
        # e.g. VS Enterprise on CI runners; build-legacy-engine.ps1 uses it through upstream's sdk_standalone hook.
        Step "Using existing Visual Studio C++ tools: $existingVs"
    }
    else {
        Step 'Installing Visual Studio 2022 Build Tools (C++ workload)...'
        $vsArgs = '--quiet --wait --norestart --nocache --add Microsoft.VisualStudio.Workload.VCTools --add Microsoft.VisualStudio.Component.VC.Tools.x86.x64 --add Microsoft.VisualStudio.Component.Windows11SDK.22621 --includeRecommended'
        if (Get-Command winget -ErrorAction SilentlyContinue) {
            & winget install --id Microsoft.VisualStudio.2022.BuildTools -e --source winget --accept-package-agreements --accept-source-agreements --override $vsArgs
        }
        else {
            # No winget (e.g. CI runners): Microsoft's official Build Tools bootstrapper.
            $boot = Join-Path $env:TEMP 'vs_buildtools.exe'
            Invoke-WebRequest -Uri 'https://aka.ms/vs/17/release/vs_buildtools.exe' -OutFile $boot -UseBasicParsing
            $p = Start-Process -FilePath $boot -ArgumentList $vsArgs -Wait -PassThru
            if ($p.ExitCode -notin 0, 3010) { Fail "Build Tools installer exited with $($p.ExitCode)." }
        }
        if (-not (Test-Path -LiteralPath $bt)) { Fail 'Build Tools did not install (vcvars32.bat not found). Run this script elevated.' }
    }

    # 2. vcpkg
    $vcpkgExe = Join-Path $VcpkgRoot 'vcpkg.exe'
    if (-not (Test-Path -LiteralPath (Join-Path $VcpkgRoot '.git'))) {
        Step "Cloning vcpkg $vcpkgTag into $VcpkgRoot..."
        & git clone --depth 1 --branch $vcpkgTag https://github.com/microsoft/vcpkg.git $VcpkgRoot
        if ($LASTEXITCODE -ne 0) { Fail 'git clone of vcpkg failed.' }
    }
    # The vcpkg tool is pinned by version AND SHA-256 (see legacy-build-inputs.ps1); the bootstrap tool of
    # the 2023.04.15 tree is too old for current MSVC. A different existing tool is kept as a copy.
    $toolVer = $script:LegacyPins.VcpkgToolVersion
    $toolSha = $script:LegacyPins.VcpkgToolSha256
    $haveSha = if (Test-Path -LiteralPath $vcpkgExe) { (Get-FileHash -LiteralPath $vcpkgExe -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
    if ($haveSha -ne $toolSha) {
        Step "Installing vcpkg tool $toolVer..."
        $dl = Join-Path $VcpkgRoot "vcpkg-$toolVer.download"
        Invoke-WebRequest -Uri "https://github.com/microsoft/vcpkg-tool/releases/download/$toolVer/vcpkg.exe" -OutFile $dl -UseBasicParsing
        $got = (Get-FileHash -LiteralPath $dl -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($got -ne $toolSha) { Fail "vcpkg tool download hash $got does not match the pinned $toolSha (kept at $dl)." }
        if (Test-Path -LiteralPath $vcpkgExe) {
            $keep = Join-Path $VcpkgRoot ("vcpkg.exe.previous-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
            Move-Item -LiteralPath $vcpkgExe -Destination $keep
            Step "Kept the previous vcpkg tool as $(Split-Path -Leaf $keep)"
        }
        Move-Item -LiteralPath $dl -Destination $vcpkgExe
    }
    else { Step "vcpkg tool $toolVer already installed." }

    # 2b. vcpkg 2023.04.15 pins 7-Zip 21.07 at a www.7-zip.org URL that now returns 404. Seed vcpkg's
    #     downloads cache with the identical file from the official 7-Zip GitHub releases; it is accepted
    #     only if it matches the SHA-512 that vcpkg itself pins in scripts\vcpkgTools.xml.
    [xml]$tools = Get-Content -LiteralPath (Join-Path $VcpkgRoot 'scripts\vcpkgTools.xml') -Raw
    $sz = $tools.tools.tool | Where-Object { $_.name -eq '7zip' -and $_.os -eq 'windows' } | Select-Object -First 1
    if ($sz) {
        $szFile = Join-Path $VcpkgRoot ('downloads\' + $sz.archiveName)
        if (-not (Test-Path -LiteralPath $szFile)) {
            $ver = [string]$sz.version
            Step "Seeding vcpkg download cache with $($sz.archiveName) (official 7-Zip GitHub release $ver)..."
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $szFile) | Out-Null
            $tmp = "$szFile.download"
            Invoke-WebRequest -Uri "https://github.com/ip7z/7zip/releases/download/$ver/$($sz.archiveName)" -OutFile $tmp -UseBasicParsing
            $h = (Get-FileHash -LiteralPath $tmp -Algorithm SHA512).Hash.ToLowerInvariant()
            if ($h -ne ([string]$sz.sha512).ToLowerInvariant()) { Fail "$($sz.archiveName) from GitHub does not match vcpkg's pinned SHA-512 (kept at $tmp)." }
            Move-Item -LiteralPath $tmp -Destination $szFile
        }
    }

    # 2c. pkg-config (see legacy-build-inputs.ps1): downloaded from the official MSYS2 repo, SHA-256 checked,
    #     and handed to vcpkg through PKG_CONFIG (VCPKG_KEEP_ENV_VARS lets it through vcpkg's clean build env).
    $pkgRoot = Join-Path (Split-Path -Parent $VcpkgRoot) 'pkg-config'
    $pkgExe = Join-Path $pkgRoot 'mingw32\bin\pkg-config.exe'
    if (-not (Test-Path -LiteralPath $pkgExe)) {
        New-Item -ItemType Directory -Force -Path (Join-Path $pkgRoot 'pkgs') | Out-Null
        foreach ($pkg in @(@($script:LegacyPins.PkgConfigPackage, $script:LegacyPins.PkgConfigSha256),
                           @($script:LegacyPins.WinpthreadPackage, $script:LegacyPins.WinpthreadSha256))) {
            $file = Join-Path $pkgRoot ('pkgs\' + $pkg[0])
            if (-not (Test-Path -LiteralPath $file)) {
                Step "Downloading $($pkg[0]) (MSYS2)..."
                Invoke-WebRequest -Uri "https://repo.msys2.org/mingw/mingw32/$($pkg[0])" -OutFile $file -UseBasicParsing
            }
            $h = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($h -ne $pkg[1]) { Fail "$($pkg[0]) SHA-256 is $h, expected $($pkg[1])." }
            & "$env:SystemRoot\System32\tar.exe" -xf $file -C $pkgRoot
            if ($LASTEXITCODE -ne 0) { Fail "Could not extract $($pkg[0])." }
        }
    }
    $env:PKG_CONFIG = $pkgExe
    $env:VCPKG_KEEP_ENV_VARS = 'PKG_CONFIG'
    Step "pkg-config: $pkgExe"

    # 3. protobuf (static, both architectures)
    foreach ($t in 'x86-windows-static', 'x64-windows-static') {
        if (Test-Path -LiteralPath (Join-Path $VcpkgRoot "installed\$t\lib\libprotobuf-lite.lib")) {
            Step "protobuf:$t already installed."
            continue
        }
        Step "Building protobuf:$t (this takes a few minutes)..."
        & $vcpkgExe install "protobuf:$t" --vcpkg-root $VcpkgRoot --disable-metrics
        if ($LASTEXITCODE -ne 0) { Fail "vcpkg install protobuf:$t failed." }
    }

    Step "Toolchain ready. vcpkg: $VcpkgRoot"
    exit 0
}
catch {
    Fail $_.Exception.Message
}
