<#
.SYNOPSIS
    Compiles the integration-test game (testgame.c) for x86 and x64 into this folder's bin\.
    Needs Visual Studio C++ tools (tools\setup-dev-toolchain.ps1). The resulting exes are test
    fixtures only; they are never part of RobinHood.exe or the installer.
#>
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath | Select-Object -First 1
if (-not $vs) { Write-Host 'Visual Studio C++ tools not found.'; exit 3 }
$bin = Join-Path $here 'bin'
New-Item -ItemType Directory -Force -Path $bin | Out-Null
foreach ($a in @(@{ Arch = 'x86'; Vars = 'vcvars32.bat' }, @{ Arch = 'x64'; Vars = 'vcvars64.bat' })) {
    $vars = Join-Path $vs "VC\Auxiliary\Build\$($a.Vars)"
    $out = Join-Path $bin "testgame_$($a.Arch).exe"
    $obj = Join-Path $env:TEMP "rh_testgame_$($a.Arch).obj"
    & cmd.exe /c "call `"$vars`" >nul && cl /nologo /O2 /MT /W3 /DUNICODE /D_UNICODE `"$here\testgame.c`" /Fo`"$obj`" /Fe`"$out`" /link /SUBSYSTEM:CONSOLE /BREPRO"
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $out)) { Write-Host "Build failed for $($a.Arch)"; exit 5 }
    Write-Host "built $out"
}
exit 0
