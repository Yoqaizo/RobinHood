<#
.SYNOPSIS
    Isolated end-to-end test of RobinHood's in-app updater with the real packaged application.

.DESCRIPTION
    Uses a separate verification AppId/name and temporary folders only; never touches a real RobinHood
    installation. A local mock of the GitHub release API (tools\mock_update_feed.py) serves the new
    installer; ROBINHOOD_UPDATE_FEED / ROBINHOOD_UPDATE_DIR point the app at it.

    Scenario "success":  install OLD, start it, click the title-bar Update button and Download & Install
                         (the feed drops the connection once mid-download, so the resume path is used),
                         the app closes, the installer updates the same folder and relaunches the app,
                         which must report the update as completed. Checks: installed exe == release exe,
                         same install folder, DisplayVersion, staging cleaned, user data unchanged.
    Scenario "failure":  same, but the installed exe is made undeletable (deny ACE) so the installer fails:
                         the previous version must stay intact and report the update as not completed.

    Writes <WorkDir>\update-e2e-report.json; exit 0 when every check passed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$OldPublishDir,     # contains RobinHood.exe built with the OLD version
    [Parameter(Mandatory)] [string]$NewPublishDir,     # contains the release RobinHood.exe (new version)
    [Parameter(Mandatory)] [string]$OldVersion,
    [Parameter(Mandatory)] [string]$NewVersion,
    [Parameter(Mandatory)] [string]$WorkDir,
    [ValidateSet('success', 'failure')] [string]$Scenario = 'success',
    [int]$Port = 8765
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$repo = Split-Path -Parent $PSScriptRoot
$verGuid = 'B7D3F2A1-5C6E-4F80-9A1B-2C3D4E5F6071'
$verKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{$verGuid}_is1"
$checks = New-Object System.Collections.Generic.List[object]
function Check([string]$name, [bool]$ok, [string]$detail = '') {
    $checks.Add([pscustomobject]@{ check = $name; passed = $ok; detail = $detail })
    Write-Host ("[{0}] {1} {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $(if ($detail) { "- $detail" }))
}
function Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant() }
function Wait-Until([scriptblock]$cond, [int]$seconds, [string]$what) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $seconds) { $r = & $cond; if ($r) { return $r }; Start-Sleep -Milliseconds 250 }
    throw "Timed out after $seconds s waiting for: $what"
}
function Find-ById($root, [string]$id) {
    $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
}
function Get-MainWindowElement([int]$processId) {
    $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $processId)
    return [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children, $c)
}
function Invoke-Element($el) { ($el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)).Invoke() }
function Close-RobinHoodDialog([int]$processId) {
    # MessageBox of the given process: read its text and press OK.
    $wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $processId)))
    foreach ($w in $wins) {
        $dlg = $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ClassNameProperty, '#32770')))
        if ($w.Current.ClassName -eq '#32770') { $dlg = $w }
        if ($dlg) {
            $texts = $dlg.FindAll([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)))
            $msg = ($texts | ForEach-Object { $_.Current.Name }) -join ' '
            $ok = $dlg.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)))
            if ($ok) { Invoke-Element $ok }
            return $msg
        }
    }
    return $null
}

if (Test-Path $verKey) { throw 'A verification installation is already registered; uninstall it first.' }
if (Test-Path $WorkDir) { throw "WorkDir exists: $WorkDir" }
New-Item -ItemType Directory -Path $WorkDir | Out-Null
$WorkDir = (Resolve-Path $WorkDir).Path
$installDir = Join-Path $WorkDir 'install dir'
$feedDir = Join-Path $WorkDir 'feed'
$updatesDir = Join-Path $WorkDir 'updates'
$feedLog = Join-Path $WorkDir 'feed-requests.log'
New-Item -ItemType Directory -Path $feedDir, $updatesDir | Out-Null

# ---- user data snapshot (the GUI reads %LocalAppData%\RobinHood like any normal start) --------------------
$data = Join-Path $env:LOCALAPPDATA 'RobinHood'
$dataFiles = @('library.json', 'preferences.json') | Where-Object { Test-Path (Join-Path $data $_) }
$dataBefore = @{}; foreach ($f in $dataFiles) { $dataBefore[$f] = Sha (Join-Path $data $f) }
$realInstallBefore = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{E4C8A19D-72F3-4B61-9A25-3F8B6D10C472}_is1' -ErrorAction SilentlyContinue | Out-String)

# ---- build OLD and NEW verification installers -------------------------------------------------------------
$iscc = "$env:ProgramFiles\Inno Setup 7\ISCC.exe"
$common = @("/DMyAppIdGuid=$verGuid", '/DMyAppName=Robin Hood Verification', '/DMyOutputSuffix=-VERIFICATION')
Push-Location $repo
& $iscc /Q "/DPublishDir=$OldPublishDir" "/DDistDir=$WorkDir\old-dist" "/DMyAppVersion=$OldVersion" @common installer.iss | Out-Null
& $iscc /Q "/DPublishDir=$NewPublishDir" "/DDistDir=$WorkDir\new-dist" "/DMyAppVersion=$NewVersion" @common installer.iss | Out-Null
Pop-Location
$newInstaller = Join-Path $feedDir "RobinHood-Setup-v$NewVersion.exe"     # exact release asset name
Copy-Item "$WorkDir\new-dist\RobinHood-Setup-v$NewVersion-VERIFICATION.exe" $newInstaller
[IO.File]::WriteAllText((Join-Path $feedDir 'SHA256SUMS.txt'), "$(Sha $newInstaller)  RobinHood-Setup-v$NewVersion.exe`n", [Text.Encoding]::ASCII)

$server = $null; $app = $null
try {
    # ---- install OLD ----------------------------------------------------------------------------------------
    $p = Start-Process "$WorkDir\old-dist\RobinHood-Setup-v$OldVersion-VERIFICATION.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOICONS', "/DIR=`"$installDir`"" -Wait -PassThru
    Check "old version $OldVersion installed" ($p.ExitCode -eq 0 -and (Get-ItemProperty $verKey).DisplayVersion -eq $OldVersion)
    $oldExeHash = Sha "$installDir\RobinHood.exe"

    if ($Scenario -eq 'failure') {
        # The installer must not be able to replace the exe. Deleting a file is allowed either by Delete on
        # the file or by Delete-child on its folder, so deny both (temporary test folder only).
        & icacls "$installDir\RobinHood.exe" /deny "${env:USERNAME}:(DE)" | Out-Null
        & icacls "$installDir" /deny "${env:USERNAME}:(DC)" | Out-Null
    }

    # ---- mock feed (drops the connection once mid-download to exercise resume) ------------------------------
    $cut = [int]((Get-Item $newInstaller).Length / 3)
    $server = Start-Process py -ArgumentList '-I', "`"$repo\tools\mock_update_feed.py`"", '--dir', "`"$feedDir`"", '--port', $Port, '--tag', "v$NewVersion", '--interrupt-once', $cut, '--log', "`"$feedLog`"" -PassThru -WindowStyle Hidden
    Wait-Until { try { (Invoke-WebRequest "http://127.0.0.1:$Port/repos/Yoqaizo/RobinHood/releases/latest" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200 } catch { $false } } 20 'mock feed' | Out-Null

    # ---- start OLD app pointed at the feed --------------------------------------------------------------------
    $env:ROBINHOOD_UPDATE_FEED = "http://127.0.0.1:$Port"
    $env:ROBINHOOD_UPDATE_DIR = $updatesDir
    $app = Start-Process "$installDir\RobinHood.exe" -PassThru
    Remove-Item Env:ROBINHOOD_UPDATE_FEED, Env:ROBINHOOD_UPDATE_DIR
    $win = Wait-Until { $app.Refresh(); if ($app.MainWindowHandle -ne 0) { Get-MainWindowElement $app.Id } } 60 'old app window'
    $btn = Wait-Until { $b = Find-ById $win 'TopUpdateBtn'; if ($b -and -not $b.Current.IsOffscreen) { $b } } 60 'title-bar Update button'
    Check 'Update button appears for the newer release' $true $btn.Current.Name
    Invoke-Element $btn
    $install = Wait-Until { $i = Find-ById $win 'InstallAppUpdateBtn'; if ($i -and -not $i.Current.IsOffscreen) { $i } } 20 'Download & Install button'
    $versions = Find-ById $win 'AppUpdateVersionsText'
    Check 'update page shows current and new version' ($versions.Current.Name -match [regex]::Escape($OldVersion) -and $versions.Current.Name -match [regex]::Escape($NewVersion)) $versions.Current.Name
    Invoke-Element $install

    # UI stays responsive while downloading; then the app closes for the installer.
    $responsive = $true; $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not $app.HasExited -and $sw.Elapsed.TotalSeconds -lt 180) { $app.Refresh(); if (-not $app.Responding) { $responsive = $false }; Start-Sleep -Milliseconds 200 }
    Check 'old app stayed responsive during download, then closed for the installer' ($responsive -and $app.HasExited) "after $([int]$sw.Elapsed.TotalSeconds) s"

    $reqs = Get-Content $feedLog | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.path -like '/dl/*.exe' }
    $dropped = @($reqs | Where-Object { $_.PSObject.Properties['dropped'] }).Count
    $resumed = @($reqs | Where-Object { $_.status -eq 206 -and $_.range -eq "bytes=$cut-" -and $_.ifRange }).Count
    Check 'interrupted download was resumed with Range + If-Range' ($dropped -eq 1 -and $resumed -eq 1) "requests: $(($reqs | ForEach-Object { "$($_.status)/$($_.range)" }) -join ', ')"

    # ---- installer runs; on success it relaunches the app ------------------------------------------------------
    Wait-Until { -not (Get-Process -Name 'RobinHood-Setup*' -ErrorAction SilentlyContinue) -and (Get-ChildItem $updatesDir -Recurse -Filter install.log -ErrorAction SilentlyContinue) } 120 'installer to finish' | Out-Null
    Start-Sleep -Seconds 3
    $installLog = Get-ChildItem $updatesDir -Recurse -Filter install.log | Select-Object -First 1
    $relaunched = Get-Process -Name RobinHood -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -like "$installDir*" } | Select-Object -First 1

    if ($Scenario -eq 'success') {
        Check 'installer relaunched the updated app' ($null -ne $relaunched)
        Check 'installed exe is exactly the release exe' ((Sha "$installDir\RobinHood.exe") -eq (Sha "$NewPublishDir\RobinHood.exe"))
        $reg = Get-ItemProperty $verKey
        Check 'uninstall entry shows the new version, same folder' ($reg.DisplayVersion -eq $NewVersion -and $reg.InstallLocation.TrimEnd('\') -eq $installDir) "$($reg.DisplayVersion) $($reg.InstallLocation)"
        $msg = Wait-Until { Close-RobinHoodDialog $relaunched.Id } 30 'completion notice'
        Check 'updated app confirmed the update' ($msg -match "updated to v$([regex]::Escape($NewVersion))") $msg
        Check 'staging and pending record cleaned' (-not (Test-Path "$updatesDir\pending-update.json") -and -not (Test-Path "$updatesDir\$NewVersion"))
        $relaunched.Refresh(); [void]$relaunched.CloseMainWindow(); [void]$relaunched.WaitForExit(20000)
    }
    else {
        Check 'no relaunch after a failed install' ($null -eq $relaunched)
        $rc = if ($installLog) { Select-String -Path $installLog.FullName -Pattern 'Defaulting to Abort|rolling back|Rolling back' -Quiet } else { $false }
        Check 'installer aborted and rolled back' $rc
        & icacls "$installDir\RobinHood.exe" /remove:d "${env:USERNAME}" | Out-Null
        & icacls "$installDir" /remove:d "${env:USERNAME}" | Out-Null
        Check 'previous version intact' ((Sha "$installDir\RobinHood.exe") -eq $oldExeHash -and (Get-ItemProperty $verKey).DisplayVersion -eq $OldVersion)
        Check 'verified installer kept for Retry' (Test-Path "$updatesDir\$NewVersion\RobinHood-Setup-v$NewVersion.exe")
        # The user starts Robin Hood again: it must report the failed update and keep working.
        $env:ROBINHOOD_UPDATE_FEED = "http://127.0.0.1:$Port"; $env:ROBINHOOD_UPDATE_DIR = $updatesDir
        $again = Start-Process "$installDir\RobinHood.exe" -PassThru
        Remove-Item Env:ROBINHOOD_UPDATE_FEED, Env:ROBINHOOD_UPDATE_DIR
        $msg = Wait-Until { Close-RobinHoodDialog $again.Id } 60 'not-completed notice'
        Check 'previous version reports the update as not completed' ($msg -match 'not completed') $msg
        $win2 = Wait-Until { $again.Refresh(); if ($again.MainWindowHandle -ne 0) { Get-MainWindowElement $again.Id } } 30 'window'
        Check 'previous version still runs normally' ($again.Responding)
        [void]$again.CloseMainWindow(); [void]$again.WaitForExit(20000)
    }
}
finally {
    if ($app -and -not $app.HasExited) { try { $app.Kill() } catch {} }
    Get-Process -Name RobinHood -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path -like "$installDir*" } | ForEach-Object { try { $_.CloseMainWindow() | Out-Null; $_.WaitForExit(10000) | Out-Null; if (-not $_.HasExited) { $_.Kill() } } catch {} }
    if ($server) { try { Stop-Process -Id $server.Id -Force } catch {} }
    if (Test-Path "$installDir\RobinHood.exe") { & icacls "$installDir\RobinHood.exe" /remove:d "${env:USERNAME}" 2>$null | Out-Null; & icacls "$installDir" /remove:d "${env:USERNAME}" 2>$null | Out-Null }
    if (Test-Path "$installDir\unins000.exe") {
        Start-Process "$installDir\unins000.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait | Out-Null
        for ($t = 0; $t -lt 80 -and (Test-Path $verKey); $t++) { Start-Sleep -Milliseconds 250 }
    }
    Check 'verification install removed' (-not (Test-Path $verKey))
    foreach ($f in $dataFiles) { Check "user data unchanged: $f" ($dataBefore[$f] -eq (Sha (Join-Path $data $f))) }
    $realInstallAfter = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{E4C8A19D-72F3-4B61-9A25-3F8B6D10C472}_is1' -ErrorAction SilentlyContinue | Out-String)
    Check 'real RobinHood installation entry unchanged' ($realInstallBefore -eq $realInstallAfter)
    [IO.File]::WriteAllText((Join-Path $WorkDir 'update-e2e-report.json'), (@{ scenario = $Scenario; checks = $checks } | ConvertTo-Json -Depth 4))
    $failed = @($checks | Where-Object { -not $_.passed }).Count
    Write-Host "Update E2E ($Scenario): $($checks.Count - $failed)/$($checks.Count) checks passed."
}
if (@($checks | Where-Object { -not $_.passed }).Count -gt 0) { exit 1 }
exit 0
