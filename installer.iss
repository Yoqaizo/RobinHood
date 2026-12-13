; Robin Hood v1.0.1 - Professional Inno Setup 7 Installer Script
; GUI Version Of GoldBerg and Steam Simulator

#ifndef MyAppName
  #define MyAppName "Robin Hood"
#endif
; AppId can be overridden (/DMyAppIdGuid=...) only to build a side-by-side verification installer
; that never touches a real installation. Releases always use the default below.
; Compression (measured 2026-12-12 on the 0.9.2 build, see docs/DEV_NOTES.md): lzma2/ultra64 with 273 fast
; bytes is 1.7% smaller than lzma2/max at the same install time; peak setup memory 93 MB. A 256 MB
; dictionary saves only 0.1% more but needs 237 MB while installing, so the default dictionary is kept.
; All values can be overridden with /D for benchmarking.
#ifndef MyCompression
  #define MyCompression "lzma2/ultra64"
#endif
#ifndef MyLzmaDictionaryKB
  #define MyLzmaDictionaryKB ""
#endif
#ifndef MyLzmaFastBytes
  #define MyLzmaFastBytes "273"
#endif
; Verification installers get a distinct file name so they can never replace a release installer.
#ifndef MyOutputSuffix
  #define MyOutputSuffix ""
#endif
#ifndef MyAppIdGuid
  #define MyAppIdGuid "E4C8A19D-72F3-4B61-9A25-3F8B6D10C472"
#endif
#ifndef MyAppVersion
  #define MyAppVersion "1.0.1"
#endif
#define MyAppPublisher "Yoqaizo"
#define MyAppURL "https://github.com/Yoqaizo/RobinHood"
#define MyAppExeName "RobinHood.exe"
; Input and output folders. The defaults are the long-standing publish\win-x64 and dist folders;
; build.bat can pass /DPublishDir=... and /DDistDir=... for an isolated build that leaves them alone.
#ifndef PublishDir
  #define PublishDir "publish\win-x64"
#endif
#ifndef DistDir
  #define DistDir "dist"
#endif

[Setup]
AppId={{{#MyAppIdGuid}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://github.com/Yoqaizo
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
AppComments=GUI Version Of GoldBerg and Steam Simulator
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableWelcomePage=no
DisableProgramGroupPage=yes
LicenseFile=docs\INSTALLER_AGREEMENT.txt
SetupIconFile=src\Assets\RobinHood.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
WizardImageFile=src\Assets\WizardBanner.bmp
WizardSmallImageFile=src\Assets\WizardSmall.bmp
WizardImageStretch=yes
WizardStyle=modern
WizardSizePercent=115,115
OutputDir={#DistDir}
OutputBaseFilename=RobinHood-Setup-v{#MyAppVersion}{#MyOutputSuffix}
Compression={#MyCompression}
SolidCompression=yes
#if MyLzmaDictionaryKB != ""
LZMADictionarySize={#MyLzmaDictionaryKB}
#endif
#if MyLzmaFastBytes != ""
LZMANumFastBytes={#MyLzmaFastBytes}
#endif
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes
VersionInfoTextVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoDescription=Robin Hood Setup - GUI Version Of GoldBerg and Steam Simulator
VersionInfoCopyright=Copyright (C) 2026 Yoqaizo - Licensed under GNU GPL-3.0

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
WelcomeLabel1=Welcome to Robin Hood Setup
WelcomeLabel2=This will install Robin Hood v{#MyAppVersion} (GUI Version Of GoldBerg and Steam Simulator) on your computer.%n%nBefore installing, you must read and accept the Privacy Policy, Disclaimer of Liability, and GNU GPL-3.0 License.
WizardLicense=Privacy Policy, Disclaimer & GPL-3.0 License
LicenseLabel=Please read the entire Privacy Policy, Disclaimer of Liability, and GNU GPL-3.0 License below.
LicenseLabel3=Please read the agreement (you can scroll through the complete text), then select "I accept the agreement" to continue.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
; Relaunch after a successful in-app update (silent install started by Robin Hood itself).
Filename: "{app}\{#MyAppExeName}"; Parameters: "--after-update"; Flags: nowait runasoriginaluser; Check: IsRobinHoodUpdate

[Code]
{ Robin Hood's in-app updater verifies this installer (SHA-256 from the release's SHA256SUMS.txt) and then
  runs it with /SILENT /RHUPDATE=1. Only for such updates is Robin Hood relaunched, and [Run] entries are
  processed only after a successful installation; a failed or cancelled update leaves (and restores) the
  previous files and does not relaunch anything.
  The license page uses Inno Setup's standard behaviour: "I do not accept" is selected when the page
  opens, Next stays disabled until the user explicitly selects "I accept the agreement", and the whole
  text can be scrolled and read at any time. }
function IsRobinHoodUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:RHUPDATE|0}') = '1';
end;
