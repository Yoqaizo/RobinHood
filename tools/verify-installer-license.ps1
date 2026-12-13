<#
.SYNOPSIS
    Checks the license page of a GENERATED RobinHood installer, then cancels Setup. Nothing is installed.
    Use a verification installer (build.bat --verification-installer --dist <folder>).

    Inno Setup's wizard controls are plain Win32 windows (TNewButton, TNewRadioButton, TRichEditViewer)
    without UI Automation patterns, so they are driven with standard window messages.

    Expected: on opening the license page "I accept the agreement" is enabled and NOT checked, "I do not
    accept" is checked, Next is disabled; accepting WITHOUT scrolling enables Next immediately and shows no
    message box; switching back to "I do not accept" disables Next; the license text is complete and the
    viewer has a vertical scroll bar.
#>
[CmdletBinding()]
param([Parameter(Mandatory)] [string]$Installer, [string]$ReportPath)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Text;
public static class W32 {
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")] public static extern IntPtr SendMessageText(IntPtr h, int msg, IntPtr w, StringBuilder l);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
    public static string Cls(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
    public static string Txt(IntPtr h) { var s = new StringBuilder(512); GetWindowText(h, s, 512); return s.ToString(); }
    public static string LongText(IntPtr h) { int n = (int)SendMessage(h, 0x000E, IntPtr.Zero, IntPtr.Zero); var s = new StringBuilder(n + 1); SendMessageText(h, 0x000D, (IntPtr)(n + 1), s); return s.ToString(); }
    public static List<IntPtr> TopWindows(int pid) { var r = new List<IntPtr>(); EnumWindows((h, l) => { int p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) r.Add(h); return true; }, IntPtr.Zero); return r; }
    public static List<IntPtr> Children(IntPtr parent) { var r = new List<IntPtr>(); EnumChildWindows(parent, (h, l) => { r.Add(h); return true; }, IntPtr.Zero); return r; }
}
'@
$BM_GETCHECK = 0x00F0; $BM_CLICK = 0x00F5; $WS_VSCROLL = 0x00200000
$checks = New-Object System.Collections.Generic.List[object]
function Check([string]$n, [bool]$ok, [string]$d = '') { $checks.Add([pscustomobject]@{ check = $n; passed = $ok; detail = $d }); Write-Host ("[{0}] {1} {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $n, $(if ($d) { "- $d" })) }
function Wait-Until([scriptblock]$c, [int]$s, [string]$what) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $s) { $r = & $c; if ($r) { return $r }; Start-Sleep -Milliseconds 200 }; throw "Timed out: $what" }
function Setup-Pids { @(Get-Process | Where-Object { $_.ProcessName -like 'RobinHood-Setup*' } | ForEach-Object { $_.Id }) }
function Find-Wizard { foreach ($p in Setup-Pids) { foreach ($h in [W32]::TopWindows($p)) { if ([W32]::Cls($h) -eq 'TWizardForm') { return $h } } }; $null }
function Find-Child($wiz, [string]$cls, [string]$text) {
    foreach ($h in [W32]::Children($wiz)) { if ([W32]::Cls($h) -eq $cls -and [W32]::IsWindowVisible($h) -and (-not $text -or ([W32]::Txt($h) -replace '&', '') -eq $text)) { return $h } }; $null
}
function Is-Checked($h) { [int][W32]::SendMessage($h, $BM_GETCHECK, [IntPtr]::Zero, [IntPtr]::Zero) -eq 1 }
function Click($h) { [void][W32]::SendMessage($h, $BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero); Start-Sleep -Milliseconds 300 }
function MessageBox-Open { foreach ($p in Setup-Pids) { foreach ($h in [W32]::TopWindows($p)) { if ([W32]::Cls($h) -eq '#32770') { return $h } } }; $null }

$setup = Start-Process -FilePath $Installer -PassThru
$wiz = $null
try {
    $wiz = Wait-Until { Find-Wizard } 60 'Setup wizard'
    $next = Wait-Until { Find-Child $wiz 'TNewButton' 'Next' } 20 'Next button'
    Click $next                                                   # Welcome -> License
    $accept = Wait-Until { Find-Child $wiz 'TNewRadioButton' 'I accept the agreement' } 20 'license page'
    $decline = Find-Child $wiz 'TNewRadioButton' 'I do not accept the agreement'
    $next = Find-Child $wiz 'TNewButton' 'Next'
    $memo = Find-Child $wiz 'TRichEditViewer' $null

    Check 'accept option is available immediately' ([W32]::IsWindowEnabled($accept))
    Check 'accept option is NOT pre-checked' (-not (Is-Checked $accept))
    Check '"I do not accept" is checked on opening' (Is-Checked $decline)
    Check 'Next is disabled before accepting' (-not [W32]::IsWindowEnabled($next))
    $text = [W32]::LongText($memo)
    Check 'complete license text is shown' ($text -match 'PRIVACY POLICY' -and $text -match 'GNU GENERAL PUBLIC LICENSE' -and $text -match 'END OF TERMS AND CONDITIONS') "$($text.Length) characters"
    Check 'license text has a vertical scroll bar' (([W32]::GetWindowLong($memo, -16) -band $WS_VSCROLL) -ne 0)

    Click $accept                                                 # without scrolling to the bottom
    Check 'accepting without scrolling shows no blocking message' ($null -eq (MessageBox-Open))
    Check 'accept is checked after the user chooses it' (Is-Checked $accept)
    Check 'Next is enabled after explicit acceptance' ([W32]::IsWindowEnabled($next))

    Click $decline
    Check 'Next is disabled again after choosing "I do not accept"' (-not [W32]::IsWindowEnabled($next))
}
finally {
    # Cancel Setup (Cancel -> "Exit Setup?" -> Yes). Nothing was installed.
    try {
        if ($wiz) {
            $cancel = Find-Child $wiz 'TNewButton' 'Cancel'
            # Posted, not sent: the click opens a modal "Exit Setup?" box inside the handler.
            if ($cancel) { [void][W32]::PostMessage($cancel, $BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero) }
            $box = Wait-Until { MessageBox-Open } 10 'exit confirmation'
            $yes = [W32]::Children($box) | Where-Object { [W32]::Cls($_) -eq 'Button' -and (([W32]::Txt($_) -replace '&', '') -eq 'Yes') } | Select-Object -First 1
            if ($yes) { [void][W32]::PostMessage($yes, $BM_CLICK, [IntPtr]::Zero, [IntPtr]::Zero) }
        }
    } catch { Write-Host "cancel: $($_.Exception.Message)" }
    try { Wait-Until { (Setup-Pids).Count -eq 0 } 15 'Setup to exit' | Out-Null; Check 'Setup exited after Cancel (nothing installed)' $true } catch { Get-Process | Where-Object { $_.ProcessName -like 'RobinHood-Setup*' } | ForEach-Object { try { $_.Kill() } catch {} }; Check 'Setup exited after Cancel (nothing installed)' $false 'had to be terminated' }
}
if ($ReportPath) { [IO.File]::WriteAllText($ReportPath, ($checks | ConvertTo-Json)) }
$failed = @($checks | Where-Object { -not $_.passed }).Count
Write-Host "License page: $($checks.Count - $failed)/$($checks.Count) checks passed."
if ($failed) { exit 1 } else { exit 0 }
