<#
.SYNOPSIS
    The single definition of everything that determines the Legacy Stable payload.

.DESCRIPTION
    A change to any of these inputs makes an existing LegacyEngine.zip stale, so build.bat rebuilds it:
      - the pinned upstream source archive (SHA-256)
      - tools\build-legacy-engine.ps1 itself (compiler invocation, packaging, payload layout)
      - the vcpkg ports release, the vcpkg tool binary and the protobuf version they must provide
      - the vcpkg triplets and the architectures that are built
    The compiler version is recorded in the manifest as provenance but is not an input: a different
    MSVC patch level on another machine must not force a rebuild of verified binaries.

    -Hash prints only the SHA-256 of the canonical input text (used by build.bat and CI).
    Without -Hash the canonical text is printed.
#>
[CmdletBinding()]
param([switch]$Hash)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

# ---- Pinned values (change these deliberately; the payload is then rebuilt) ----
$script:LegacyPins = [ordered]@{
    SourceArchive    = 'third_party/goldberg_emulator/goldberg_emulator-master.zip'
    SourceSha256     = 'be045ca5df9e2173b1c3bd6858e0daf565e07f41aa6c0209073a809accb8c3f0'
    VcpkgTag         = '2023.04.15'
    # vcpkg TOOL (the executable) is pinned separately from the ports tree: the 2023-04-07 tool that
    # 2023.04.15 bootstraps cannot detect MSVC 14.40+. The ports (protobuf 3.21.12) stay at 2023.04.15.
    VcpkgToolVersion = '2024-03-14'
    VcpkgToolSha256  = 'b840c4114a3bf0f7ba51fde8107161f937704c5e79f66e4e6a147e65f33e9777'
    ProtobufVersion  = '3.21.12'
    # pkg-config for vcpkg's .pc validation: the msys2 packages the 2023.04.15 tree pins were pruned upstream,
    # so the same pkg-config 0.29.2 is taken from the current official MSYS2 mingw32 repo, pinned by SHA-256.
    PkgConfigPackage = 'mingw-w64-i686-pkg-config-0.29.2-6-any.pkg.tar.zst'
    PkgConfigSha256  = 'c424c8c0e05de614190f2c1447d25083769c9b20abed996a8e134bf91f45d134'
    WinpthreadPackage = 'mingw-w64-i686-libwinpthread-git-12.0.0.r747.g1a99f8514-1-any.pkg.tar.zst'
    WinpthreadSha256  = '98c3deccf54869f4b0c98fdb22fb73e88cabb7fba0fdba85bbb1b2437d788171'
    Triplets         = 'x86-windows-static,x64-windows-static'
    Architectures    = 'x86,x64'
    PayloadLayout    = '2'
}

function Get-LegacyBuildInputsText {
    $buildScript = Join-Path $PSScriptRoot 'build-legacy-engine.ps1'
    # Hash the script's text with normalised line endings: a checkout with different git autocrlf
    # settings must not make a correct payload look stale (and force a C++ rebuild).
    $scriptText = [System.IO.File]::ReadAllText($buildScript).Replace("`r`n", "`n")
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $scriptSha = (($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($scriptText)) | ForEach-Object { $_.ToString('x2') }) -join '') }
    finally { $sha.Dispose() }
    $lines = foreach ($k in $script:LegacyPins.Keys) { '{0}={1}' -f $k, $script:LegacyPins[$k] }
    $lines += "BuildScriptSha256=$scriptSha"
    return ($lines -join "`n")
}

function Get-LegacyBuildInputsHash {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes((Get-LegacyBuildInputsText))
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return (($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) -join '') }
    finally { $sha.Dispose() }
}

if ($MyInvocation.InvocationName -ne '.') {
    if ($Hash) { Write-Output (Get-LegacyBuildInputsHash) } else { Write-Output (Get-LegacyBuildInputsText) }
}
