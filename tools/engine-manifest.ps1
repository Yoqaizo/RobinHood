<#
.SYNOPSIS
    Generates or verifies the trusted SHA-256 manifest for an embedded RobinHood engine payload.

.DESCRIPTION
    RobinHood ships each emulator backend as an embedded ZIP payload (src\Assets\BuiltInEngine.zip for
    Next-Gen, src\Assets\LegacyEngine.zip for Legacy Stable). At runtime every extracted binary is
    checked against a manifest of SHA-256 hashes, so a file that was swapped or corrupted on disk is
    detected even when its size is unchanged.

    -Mode Generate  writes the manifest JSON for a payload.
    -Mode Verify    checks an existing manifest against its payload and exits non-zero on any mismatch.

    Output is deterministic (sorted keys, no timestamps), so regenerating an unchanged payload produces
    a byte-identical manifest.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\engine-manifest.ps1 -Mode Generate `
        -Payload src\Assets\BuiltInEngine.zip -Manifest src\Assets\BuiltInEngine.manifest.json `
        -Engine next-gen -DisplayName "Next-Gen" -Upstream "Detanup01/gbe_fork" -UpstreamVersion emu-win-release-vs26

.NOTES
    Exit codes: 0 success, 1 verification mismatch, 2 bad arguments or missing input, 3 unexpected error.
    Never modifies the payload. Writes the manifest via a temporary file and an atomic rename.
#>
[CmdletBinding()]
param(
    [ValidateSet('Generate', 'Verify')]
    [string]$Mode = 'Verify',

    [Parameter(Mandatory = $true)]
    [string]$Payload,

    [Parameter(Mandatory = $true)]
    [string]$Manifest,

    [ValidateSet('next-gen', 'legacy-stable')]
    [string]$Engine,

    [string]$DisplayName,
    [string]$Upstream,
    [string]$UpstreamVersion,
    [string]$SourceArchive,
    [string]$Notes,
    # Legacy only: fingerprint of every build input (tools\legacy-build-inputs.ps1) and the toolchain used.
    [string]$BuildInputsSha256,
    [string]$Toolchain,
    # Verify only: the build-inputs fingerprint the payload must have been built from.
    [string]$ExpectedBuildInputsSha256
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

function Write-Step([string]$Message) { Write-Host "[engine-manifest] $Message" }
function Fail([int]$Code, [string]$Message) { Write-Host "[engine-manifest] ERROR: $Message" -ForegroundColor Red; exit $Code }

function Get-Sha256Hex([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return (($sha.ComputeHash($Bytes) | ForEach-Object { $_.ToString('x2') }) -join '') }
    finally { $sha.Dispose() }
}

function Get-FileSha256Hex([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-PeArchitecture([byte[]]$Bytes) {
    if ($Bytes.Length -lt 0x40 -or $Bytes[0] -ne 0x4D -or $Bytes[1] -ne 0x5A) { return 'data' }
    $peOffset = [BitConverter]::ToInt32($Bytes, 0x3C)
    if ($peOffset -lt 0 -or ($peOffset + 6) -gt $Bytes.Length) { return 'data' }
    if ($Bytes[$peOffset] -ne 0x50 -or $Bytes[$peOffset + 1] -ne 0x45) { return 'data' }
    $machine = [BitConverter]::ToUInt16($Bytes, $peOffset + 4)
    switch ($machine) {
        0x014c { return 'x86' }
        0x8664 { return 'x64' }
        0xAA64 { return 'arm64' }
        default { return ('pe-0x{0:x4}' -f $machine) }
    }
}

function ConvertTo-JsonString([string]$Value) {
    # Unbound [string] parameters arrive as '' in PowerShell; emit JSON null for "not provided".
    if ([string]::IsNullOrEmpty($Value)) { return 'null' }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    foreach ($ch in $Value.ToCharArray()) {
        switch ($ch) {
            '"'  { [void]$sb.Append('\"') }
            '\'  { [void]$sb.Append('\\') }
            "`n" { [void]$sb.Append('\n') }
            "`r" { [void]$sb.Append('\r') }
            "`t" { [void]$sb.Append('\t') }
            default {
                if ([int]$ch -lt 0x20) { [void]$sb.AppendFormat('\u{0:x4}', [int]$ch) }
                else { [void]$sb.Append($ch) }
            }
        }
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function Read-PayloadEntries([string]$ZipPath) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $entries = New-Object System.Collections.Generic.List[object]
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $zip.Entries) {
            if ([string]::IsNullOrEmpty($entry.Name)) { continue }
            $name = $entry.FullName.Replace('\', '/')
            if ($name.StartsWith('/') -or $name.Contains('../') -or $name -match '^[A-Za-z]:') {
                throw "Unsafe entry path in payload: $name"
            }
            $stream = $entry.Open()
            $buffer = New-Object System.IO.MemoryStream
            try { $stream.CopyTo($buffer) } finally { $stream.Dispose() }
            $bytes = $buffer.ToArray()
            $entries.Add([pscustomobject]@{
                Path   = $name
                Size   = [long]$bytes.LongLength
                Sha256 = Get-Sha256Hex $bytes
                Arch   = Get-PeArchitecture $bytes
            })
        }
    }
    finally { $zip.Dispose() }
    return @($entries | Sort-Object -Property Path -CaseSensitive)
}

try {
    if (-not (Test-Path -LiteralPath $Payload -PathType Leaf)) { Fail 2 "Payload not found: $Payload" }
    $payloadFull = (Resolve-Path -LiteralPath $Payload).Path
    $payloadSha = Get-FileSha256Hex $payloadFull
    $entries = Read-PayloadEntries $payloadFull
    if ($entries.Count -eq 0) { Fail 2 "Payload contains no files: $payloadFull" }

    if ($Mode -eq 'Generate') {
        if (-not $Engine) { Fail 2 '-Engine is required with -Mode Generate.' }
        if (-not $DisplayName) { $DisplayName = if ($Engine -eq 'legacy-stable') { 'Legacy Stable' } else { 'Next-Gen' } }

        $sourceName = $null; $sourceSha = $null
        if ($SourceArchive) {
            if (-not (Test-Path -LiteralPath $SourceArchive -PathType Leaf)) { Fail 2 "Source archive not found: $SourceArchive" }
            $sourceName = [System.IO.Path]::GetFileName($SourceArchive)
            $sourceSha = Get-FileSha256Hex (Resolve-Path -LiteralPath $SourceArchive).Path
        }

        $lines = New-Object System.Collections.Generic.List[string]
        $lines.Add('{')
        $lines.Add('  "schemaVersion": 1,')
        $lines.Add('  "engine": ' + (ConvertTo-JsonString $Engine) + ',')
        $lines.Add('  "displayName": ' + (ConvertTo-JsonString $DisplayName) + ',')
        $lines.Add('  "upstream": ' + (ConvertTo-JsonString $Upstream) + ',')
        $lines.Add('  "upstreamVersion": ' + (ConvertTo-JsonString $UpstreamVersion) + ',')
        $lines.Add('  "sourceArchive": ' + (ConvertTo-JsonString $sourceName) + ',')
        $lines.Add('  "sourceArchiveSha256": ' + (ConvertTo-JsonString $sourceSha) + ',')
        $lines.Add('  "notes": ' + (ConvertTo-JsonString $Notes) + ',')
        if ($BuildInputsSha256) { $lines.Add('  "buildInputsSha256": ' + (ConvertTo-JsonString $BuildInputsSha256) + ',') }
        if ($Toolchain) { $lines.Add('  "toolchain": ' + (ConvertTo-JsonString $Toolchain) + ',') }
        $lines.Add('  "payloadSha256": ' + (ConvertTo-JsonString $payloadSha) + ',')
        $lines.Add('  "files": [')
        for ($i = 0; $i -lt $entries.Count; $i++) {
            $e = $entries[$i]
            $comma = if ($i -lt $entries.Count - 1) { ',' } else { '' }
            $lines.Add(('    {{ "path": {0}, "size": {1}, "sha256": {2}, "arch": {3} }}{4}' -f `
                (ConvertTo-JsonString $e.Path), $e.Size, (ConvertTo-JsonString $e.Sha256), (ConvertTo-JsonString $e.Arch), $comma))
        }
        $lines.Add('  ]')
        $lines.Add('}')

        $manifestFull = [System.IO.Path]::GetFullPath($Manifest)
        $dir = [System.IO.Path]::GetDirectoryName($manifestFull)
        if (-not (Test-Path -LiteralPath $dir -PathType Container)) { Fail 2 "Manifest directory does not exist: $dir" }
        $tmp = $manifestFull + '.tmp'
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($tmp, (($lines -join "`r`n") + "`r`n"), $utf8NoBom)
        Move-Item -LiteralPath $tmp -Destination $manifestFull -Force
        Write-Step ("Wrote {0} ({1} files, payload sha256 {2})" -f $manifestFull, $entries.Count, $payloadSha)
        exit 0
    }

    # ---- Verify ----
    if (-not (Test-Path -LiteralPath $Manifest -PathType Leaf)) { Fail 2 "Manifest not found: $Manifest" }
    $json = Get-Content -LiteralPath $Manifest -Raw -Encoding UTF8 | ConvertFrom-Json
    $problems = New-Object System.Collections.Generic.List[string]

    if ($json.schemaVersion -ne 1) { $problems.Add("Unsupported schemaVersion '$($json.schemaVersion)'.") }
    if ($Engine -and $json.engine -ne $Engine) { $problems.Add("Manifest engine '$($json.engine)' does not match expected '$Engine'.") }
    if ($json.payloadSha256 -ne $payloadSha) { $problems.Add("payloadSha256 mismatch: manifest $($json.payloadSha256), payload $payloadSha.") }

    $expected = @{}
    foreach ($f in $json.files) { $expected[[string]$f.path] = $f }
    $seen = @{}
    foreach ($e in $entries) {
        $seen[$e.Path] = $true
        if (-not $expected.ContainsKey($e.Path)) { $problems.Add("Payload file missing from manifest: $($e.Path)"); continue }
        $m = $expected[$e.Path]
        if ([long]$m.size -ne $e.Size) { $problems.Add("Size mismatch for $($e.Path): manifest $($m.size), payload $($e.Size).") }
        if ([string]$m.sha256 -ne $e.Sha256) { $problems.Add("SHA-256 mismatch for $($e.Path).") }
        if ([string]$m.arch -ne $e.Arch) { $problems.Add("Architecture mismatch for $($e.Path): manifest $($m.arch), payload $($e.Arch).") }
    }
    foreach ($k in $expected.Keys) { if (-not $seen.ContainsKey($k)) { $problems.Add("Manifest lists a file absent from the payload: $k") } }

    if ($SourceArchive -and $json.sourceArchiveSha256) {
        $srcSha = Get-FileSha256Hex (Resolve-Path -LiteralPath $SourceArchive).Path
        if ($srcSha -ne $json.sourceArchiveSha256) { $problems.Add("Source archive SHA-256 mismatch: manifest $($json.sourceArchiveSha256), actual $srcSha.") }
    }

    if ($ExpectedBuildInputsSha256) {
        $recorded = if ($json.PSObject.Properties['buildInputsSha256']) { [string]$json.buildInputsSha256 } else { '' }
        if ($recorded -ne $ExpectedBuildInputsSha256) {
            $problems.Add("Payload is STALE: built from inputs '$recorded' but the current build inputs are '$ExpectedBuildInputsSha256' (source, build script, dependency pins or architectures changed).")
        }
    }

    if ($problems.Count -gt 0) {
        foreach ($p in $problems) { Write-Host "  MISMATCH: $p" -ForegroundColor Red }
        Fail 1 ("{0} problem(s) verifying {1}" -f $problems.Count, $Manifest)
    }
    Write-Step ("OK  {0}: {1} files verified, payload sha256 {2}" -f $json.displayName, $entries.Count, $payloadSha)
    exit 0
}
catch {
    Fail 3 $_.Exception.Message
}
