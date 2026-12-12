<#
.SYNOPSIS
    Isolated installer test: installs a side-by-side VERIFICATION build of RobinHood into a temporary
    folder, proves the INSTALLED copy contains and can use both engines, then uninstalls it, and checks
    that an existing RobinHood installation and its data were not touched.

.DESCRIPTION
    The installer must be built with a different AppId/AppName (build.bat --verification-installer does
    this), so it gets its own uninstall entry and Start-menu name and can never upgrade, repair or remove
    the real installation. Steps:
      1. Snapshot the existing installation (uninstall entry, install folder hashes, Start-menu shortcut)
         and the RobinHood data folder (%LocalAppData%\RobinHood: names, sizes, timestamps).
      2. Silent install into <WorkDir>\install (current user, no desktop icon, no launch).
      3. Both engine payloads must be present byte-for-byte inside the installed RobinHood.exe.
      4. The installed exe runs headless (--self-test) against test games in <WorkDir>\selftest: it
         extracts both engines into that folder only, deploys Legacy Stable (x86 + x64) and Next-Gen in all
         three modes, and switches engines on one game.
      5. Every patched test game is launched; it must run the deployed engine of its own architecture
         and report the configured persona and SteamID.
      6. Silent uninstall, then the snapshot in step 1 must be unchanged and the verification entry gone.
    Writes <WorkDir>\installer-test-report.json. Exit code 0 = all checks passed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Installer,
    [Parameter(Mandatory)] [string]$WorkDir,
    [Parameter(Mandatory)] [string]$TestGameDir,
    [string]$VerificationAppId = 'B7D3F2A1-5C6E-4F80-9A1B-2C3D4E5F6071',
    [string]$ProductionAppId = 'E4C8A19D-72F3-4B61-9A25-3F8B6D10C472'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$checks = New-Object System.Collections.Generic.List[object]
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    $checks.Add([pscustomobject]@{ check = $name; passed = $ok; detail = $detail })
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Host "[$tag] $name $(if ($detail) { "- $detail" })"
}
function Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant() }

$repo = Split-Path -Parent $PSScriptRoot
if (Test-Path -LiteralPath $WorkDir) { throw "WorkDir already exists: $WorkDir (use a new folder)" }
New-Item -ItemType Directory -Path $WorkDir | Out-Null
$WorkDir = (Resolve-Path -LiteralPath $WorkDir).Path
$installDir = Join-Path $WorkDir 'install'

# ---- 1. Snapshot of the user's existing installation and data ---------------------------------------
function Get-Snapshot {
    $snap = [ordered]@{}
    foreach ($hive in 'HKCU', 'HKLM') {
        $k = "${hive}:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$ProductionAppId}_is1"
        if (Test-Path $k) {
            $p = Get-ItemProperty $k
            $snap["$hive uninstall"] = (($p.PSObject.Properties | Where-Object { $_.Name -notlike 'PS*' } | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join '; ')
            $loc = [string]$p.InstallLocation
            if ($loc -and (Test-Path -LiteralPath $loc)) {
                $snap["$hive files"] = ((Get-ChildItem -LiteralPath $loc -Recurse -File | Sort-Object FullName | ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)|$(Sha $_.FullName)" }) -join "`n")
            }
        }
    }
    $lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'Robin Hood.lnk'
    $snap['start menu'] = if (Test-Path -LiteralPath $lnk) { "$((Get-Item -LiteralPath $lnk).LastWriteTimeUtc.Ticks)|$(Sha $lnk)" } else { 'absent' }
    $data = Join-Path $env:LOCALAPPDATA 'RobinHood'
    $snap['data'] = if (Test-Path -LiteralPath $data) {
        ((Get-ChildItem -LiteralPath $data -Recurse -Force | Sort-Object FullName | ForEach-Object {
            if ($_.PSIsContainer) { "$($_.FullName)|dir" } else { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" } }) -join "`n")
    } else { 'absent' }
    return $snap
}
$userAppRunning = @(Get-Process -Name RobinHood -ErrorAction SilentlyContinue).Count -gt 0
$before = Get-Snapshot
Write-Host "Existing installation snapshot taken (RobinHood running: $userAppRunning)."

$verKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$VerificationAppId}_is1"
if (Test-Path $verKey) { throw "A verification installation is already registered ($verKey). Uninstall it first." }

try {
    # ---- 2. Install ----------------------------------------------------------------------------------
    $p = Start-Process -FilePath $Installer -Wait -PassThru -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER', '/NOICONS', '/TASKS=""',
        "/DIR=`"$installDir`"", "/LOG=`"$(Join-Path $WorkDir 'install.log')`"")
    $exe = Join-Path $installDir 'RobinHood.exe'
    Check 'installer exit code 0' ($p.ExitCode -eq 0) "exit $($p.ExitCode)"
    Check 'installed into the temporary folder' (Test-Path -LiteralPath $exe) $exe
    Check 'verification uninstall entry created (separate from production)' (Test-Path $verKey)

    # ---- 3. Both payloads inside the installed exe -----------------------------------------------------
    Add-Type -TypeDefinition @'
public static class RhBytes {
    public static long IndexOf(byte[] hay, byte[] needle) {
        if (needle.Length == 0 || hay.Length < needle.Length) return -1;
        byte first = needle[0];
        int last = hay.Length - needle.Length;
        for (int i = 0; i <= last; i++) {
            if (hay[i] != first) continue;
            int j = 1;
            while (j < needle.Length && hay[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }
}
'@
    $exeBytes = [IO.File]::ReadAllBytes($exe)
    foreach ($pair in @(@('Next-Gen', 'BuiltInEngine'), @('Legacy Stable', 'LegacyEngine'))) {
        $zip = [IO.File]::ReadAllBytes((Join-Path $repo "src\Assets\$($pair[1]).zip"))
        $man = [IO.File]::ReadAllBytes((Join-Path $repo "src\Assets\$($pair[1]).manifest.json"))
        Check "$($pair[0]) payload embedded byte-for-byte in installed exe" ([RhBytes]::IndexOf($exeBytes, $zip) -ge 0) "$($zip.Length) bytes"
        Check "$($pair[0]) manifest embedded in installed exe" ([RhBytes]::IndexOf($exeBytes, $man) -ge 0)
    }
    $exeBytes = $null; [GC]::Collect()

    # ---- 4. Installed copy deploys both engines (headless self-test) ----------------------------------
    $st = Join-Path $WorkDir 'selftest'
    New-Item -ItemType Directory -Path $st | Out-Null
    $persona = 'RHInstalled'; $sid = '76561198000004321'
    function New-TestGame([string]$name, [bool]$x64) {
        $d = Join-Path $st $name
        New-Item -ItemType Directory -Path $d | Out-Null
        Copy-Item -LiteralPath (Join-Path $TestGameDir $(if ($x64) { 'testgame_x64.exe' } else { 'testgame_x86.exe' })) -Destination (Join-Path $d 'Game.exe')
        $b = New-Object byte[] 8192
        $b[0] = 0x4D; $b[1] = 0x5A; [BitConverter]::GetBytes([int]0x80).CopyTo($b, 0x3C); $b[0x80] = 0x50; $b[0x81] = 0x45
        [BitConverter]::GetBytes([uint16]$(if ($x64) { 0x8664 } else { 0x014c })).CopyTo($b, 0x84)
        [Text.Encoding]::ASCII.GetBytes('GENUINE SteamUser021 SteamFriends017').CopyTo($b, 0x400)
        [IO.File]::WriteAllBytes((Join-Path $d $(if ($x64) { 'steam_api64.dll' } else { 'steam_api.dll' })), $b)
    }
    $plan = @(
        @{ folder = 'legacy-x64';      x64 = $true;  backend = 'LegacyStable'; mode = 'RegularStable' },
        @{ folder = 'legacy-x86';      x64 = $false; backend = 'LegacyStable'; mode = 'RegularStable' },
        @{ folder = 'nextgen-reg-x64'; x64 = $true;  backend = 'NextGen';      mode = 'RegularStable' },
        @{ folder = 'nextgen-reg-x86'; x64 = $false; backend = 'NextGen';      mode = 'RegularStable' },
        @{ folder = 'nextgen-exp-x64'; x64 = $true;  backend = 'NextGen';      mode = 'ExperimentalOverlay' },
        @{ folder = 'nextgen-exp-x86'; x64 = $false; backend = 'NextGen';      mode = 'ExperimentalOverlay' },
        @{ folder = 'nextgen-cold';    x64 = $true;  backend = 'NextGen';      mode = 'ColdClientLoader' },
        @{ folder = 'switch';          x64 = $true;  backend = 'NextGen';      mode = 'RegularStable' },
        @{ folder = 'switch';          x64 = $true;  backend = 'LegacyStable'; mode = 'RegularStable' }
    )
    foreach ($g in ($plan | ForEach-Object { $_.folder } | Select-Object -Unique)) {
        New-TestGame $g (($plan | Where-Object { $_.folder -eq $g } | Select-Object -First 1).x64)
    }
    $spec = @{ games = @($plan | ForEach-Object { @{ folder = $_.folder; exe = 'Game.exe'; backend = $_.backend; mode = $_.mode; accountName = $persona; steamId = $sid } }) }
    [IO.File]::WriteAllText((Join-Path $st 'selftest.json'), ($spec | ConvertTo-Json -Depth 5))

    $p = Start-Process -FilePath $exe -ArgumentList @('--self-test', "`"$st`"") -Wait -PassThru
    Check 'installed RobinHood.exe --self-test exit code 0' ($p.ExitCode -eq 0) "exit $($p.ExitCode)"
    $res = Get-Content -LiteralPath (Join-Path $st 'selftest-result.json') -Raw | ConvertFrom-Json
    foreach ($e in $res.engines) {
        Check "installed copy extracted $($e.engine) (x86 + x64, 0 invalid files)" ($e.dll32 -and $e.dll64 -and $e.invalidFiles -eq 0 -and ([string]$e.installDirectory).StartsWith($st)) "$($e.installDirectory)"
    }
    $i = 0
    foreach ($r in $res.games) {
        Check "installed copy deployed $($r.folder) with $($r.backend)/$($r.mode)" ([bool]$r.ok -and $r.appliedBackend -eq $plan[$i].backend) "$($r.appliedBackend) $($r.appliedMode) $($r.appliedArchitecture) $(if ($r.PSObject.Properties['error']) { $r.error })"
        $i++
    }

    # ---- 5. Launch every DLL-mode game exactly as PLAY would ------------------------------------------
    $legacyRoot = ($res.engines | Where-Object { $_.engine -eq 'legacy-stable' }).installDirectory
    $nextRoot = ($res.engines | Where-Object { $_.engine -eq 'next-gen' }).installDirectory
    $lastByFolder = @{}; for ($k = 0; $k -lt $plan.Count; $k++) { $lastByFolder[$plan[$k].folder] = @{ plan = $plan[$k]; run = $res.games[$k] } }
    foreach ($entry in $lastByFolder.GetEnumerator() | Sort-Object Name) {
        $pl = $entry.Value.plan; $run = $entry.Value.run
        $dir = Join-Path $st $pl.folder
        if ($pl.mode -eq 'ColdClientLoader' -and $pl.backend -eq 'NextGen') {
            Check "cold client launch target is the loader ($($pl.folder))" ((Split-Path -Leaf $run.launchTarget) -like 'steamclient_loader*') $run.launchTarget
            continue
        }
        Check "launch target is the game exe ($($pl.folder))" ($run.launchTarget -eq (Join-Path $dir 'Game.exe')) $run.launchTarget
        $resultFile = Join-Path $dir 'rh_launch_result.txt'
        $gp = Start-Process -FilePath $run.launchTarget -WorkingDirectory $dir -Wait -PassThru -WindowStyle Hidden
        $line = if (Test-Path -LiteralPath $resultFile) { (Get-Content -LiteralPath $resultFile -Raw).Trim() } else { '' }
        $kv = @{}; foreach ($part in ($line -split '\|' | Select-Object -Skip 1)) { $kv[($part -split '=', 2)[0]] = ($part -split '=', 2)[1] }
        $dllName = if ($pl.x64) { 'steam_api64.dll' } else { 'steam_api.dll' }
        $arch = if ($pl.x64) { 'x64' } else { 'x86' }
        $engineSub = if ($pl.backend -eq 'LegacyStable') { Join-Path $legacyRoot "$arch\$dllName" }
                     elseif ($pl.mode -eq 'ExperimentalOverlay') { Join-Path $nextRoot "experimental\$arch\$dllName" }
                     else { Join-Path $nextRoot "regular\$arch\$dllName" }
        $loadedOk = $kv.ContainsKey('dll') -and ($kv['dll'] -ieq (Join-Path $dir $dllName))
        $hashOk = $engineSub -and (Test-Path -LiteralPath $engineSub) -and ((Sha (Join-Path $dir $dllName)) -eq (Sha $engineSub))
        $ok = $gp.ExitCode -eq 0 -and $kv['init'] -eq '1' -and $kv['bits'] -eq $(if ($pl.x64) { '64' } else { '32' }) -and $kv['name'] -eq $persona -and $kv['steamid'] -eq $sid -and $loadedOk -and $hashOk
        Check "game launched with deployed $($pl.backend)/$($pl.mode) engine ($($pl.folder), $(if ($pl.x64) { 'x64' } else { 'x86' }))" $ok $line
    }
}
finally {
    # ---- 6. Uninstall and compare ---------------------------------------------------------------------
    $unins = Join-Path $installDir 'unins000.exe'
    if (Test-Path -LiteralPath $unins) {
        $u = Start-Process -FilePath $unins -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
        for ($t = 0; $t -lt 120 -and ((Test-Path -LiteralPath $unins) -or (Test-Path $verKey)); $t++) { Start-Sleep -Milliseconds 500 }
        Check 'verification copy uninstalled' (-not (Test-Path $verKey) -and -not (Test-Path -LiteralPath (Join-Path $installDir 'RobinHood.exe'))) "uninstaller exit $($u.ExitCode)"
    }
    $after = Get-Snapshot
    foreach ($k in $before.Keys) {
        $same = $before[$k] -eq $after[$k]
        $note = if (-not $same -and $k -eq 'data' -and $userAppRunning) { 'changed while the user''s RobinHood was running' } else { '' }
        Check "existing installation/data unchanged: $k" $same $note
    }
    foreach ($k in $after.Keys) { if (-not $before.Contains($k)) { Check "no new production entry: $k" $false } }

    $report = [ordered]@{ installer = $Installer; installerSha256 = (Sha $Installer); workDir = $WorkDir; userAppRunning = $userAppRunning; checks = $checks }
    [IO.File]::WriteAllText((Join-Path $WorkDir 'installer-test-report.json'), ($report | ConvertTo-Json -Depth 5))
    $failed = @($checks | Where-Object { -not $_.passed }).Count
    Write-Host ''
    Write-Host "Installer test: $($checks.Count - $failed)/$($checks.Count) checks passed. Report: $(Join-Path $WorkDir 'installer-test-report.json')"
}
if (@($checks | Where-Object { -not $_.passed }).Count -gt 0) { exit 1 }
exit 0
