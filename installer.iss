; Robin Hood v0.9.2 - Professional Inno Setup 7 Installer Script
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
  #define MyAppVersion "0.9.2"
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
LicenseLabel3=You must scroll all the way to the bottom and read the entire document before you can accept and install.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
const
  SB_VERT = 1;
  SIF_ALL = $0017;

type
  TScrollInfo = record
    cbSize: Cardinal;
    fMask: Cardinal;
    nMin: Integer;
    nMax: Integer;
    nPage: Cardinal;
    nPos: Integer;
    nTrackPos: Integer;
  end;

function GetScrollInfo(hwnd: HWND; nBar: Integer; var lpsi: TScrollInfo): BOOL;
  external 'GetScrollInfo@user32.dll stdcall';

var
  HasReadFullAgreement: Boolean;
  AgreementStatusLabel: TNewStaticText;

function IsLicenseScrolledToBottom(): Boolean;
var
  SI: TScrollInfo;
  PageInt: Integer;
begin
  Result := False;
  SI.cbSize := SizeOf(SI);
  SI.fMask := SIF_ALL;
  SI.nMin := 0;
  SI.nMax := 0;
  SI.nPage := 0;
  SI.nPos := 0;
  SI.nTrackPos := 0;

  if not GetScrollInfo(WizardForm.LicenseMemo.Handle, SB_VERT, SI) then
  begin
    Result := True;
    Exit;
  end;

  PageInt := Integer(SI.nPage);
  if (SI.nMax <= 0) or (SI.nMax <= PageInt) then
  begin
    Result := True;
    Exit;
  end;

  if ((SI.nPos + PageInt) >= (SI.nMax - 20)) or ((SI.nTrackPos + PageInt) >= (SI.nMax - 20)) then
    Result := True;
end;

procedure UpdateAgreementStatusVisual(WarningMode: Boolean);
begin
  if AgreementStatusLabel = nil then
    Exit;

  if HasReadFullAgreement then
  begin
    AgreementStatusLabel.Caption := 'Agreement read completely. You may now accept and click Next.';
    AgreementStatusLabel.Font.Color := $002E8B2E;
    AgreementStatusLabel.Font.Style := [fsBold];
  end
  else if WarningMode then
  begin
    AgreementStatusLabel.Caption := 'Please scroll all the way to the bottom to read the full Privacy Policy & GPL-3.0 License first.';
    AgreementStatusLabel.Font.Color := $002828D0;
    AgreementStatusLabel.Font.Style := [fsBold];
  end
  else
  begin
    AgreementStatusLabel.Caption := 'Scroll to the bottom of the Privacy Policy, Disclaimer & GPL-3.0 License to enable acceptance.';
    AgreementStatusLabel.Font.Color := clWindowText;
    AgreementStatusLabel.Font.Style := [];
  end;
end;

procedure CheckScrollLive();
begin
  if not HasReadFullAgreement then
  begin
    if IsLicenseScrolledToBottom() then
    begin
      HasReadFullAgreement := True;
      UpdateAgreementStatusVisual(False);
    end;
  end;
end;

procedure LicenseMemoKeyUp(Sender: TObject; var Key: Word; Shift: TShiftState);
begin
  CheckScrollLive();
end;

procedure LicenseMemoClick(Sender: TObject);
begin
  CheckScrollLive();
end;

procedure LicenseAcceptedClick(Sender: TObject);
begin
  if not HasReadFullAgreement then
    HasReadFullAgreement := IsLicenseScrolledToBottom();

  if HasReadFullAgreement then
  begin
    UpdateAgreementStatusVisual(False);
    WizardForm.NextButton.Enabled := True;
  end
  else
  begin
    WizardForm.LicenseNotAcceptedRadio.Checked := True;
    WizardForm.NextButton.Enabled := False;
    UpdateAgreementStatusVisual(True);
    MsgBox(
      'Please scroll down to the very bottom and read the entire Privacy Policy, Disclaimer of Liability, and GNU GPL-3.0 License before accepting.',
      mbInformation, MB_OK);
  end;
end;

procedure LicenseNotAcceptedClick(Sender: TObject);
begin
  WizardForm.NextButton.Enabled := False;
end;

procedure InitializeWizard();
begin
  HasReadFullAgreement := False;

  { Make clean room directly beneath the license viewer for the scroll-to-bottom status indicator }
  WizardForm.LicenseMemo.Height := WizardForm.LicenseMemo.Height - ScaleY(20);

  AgreementStatusLabel := TNewStaticText.Create(WizardForm.LicensePage);
  AgreementStatusLabel.Parent := WizardForm.LicensePage;
  AgreementStatusLabel.Left := WizardForm.LicenseMemo.Left;
  AgreementStatusLabel.Top := WizardForm.LicenseMemo.Top + WizardForm.LicenseMemo.Height + ScaleY(4);
  AgreementStatusLabel.Width := WizardForm.LicenseMemo.Width;
  AgreementStatusLabel.Height := ScaleY(16);
  AgreementStatusLabel.AutoSize := False;

  WizardForm.LicenseMemo.OnKeyUp := @LicenseMemoKeyUp;
  WizardForm.LicenseMemo.OnClick := @LicenseMemoClick;
  WizardForm.LicenseAcceptedRadio.OnClick := @LicenseAcceptedClick;
  WizardForm.LicenseNotAcceptedRadio.OnClick := @LicenseNotAcceptedClick;

  UpdateAgreementStatusVisual(False);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpLicense then
  begin
    if not HasReadFullAgreement then
    begin
      WizardForm.LicenseNotAcceptedRadio.Checked := True;
      WizardForm.NextButton.Enabled := False;
      UpdateAgreementStatusVisual(False);
    end
    else
    begin
      UpdateAgreementStatusVisual(False);
      WizardForm.NextButton.Enabled := WizardForm.LicenseAcceptedRadio.Checked;
    end;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpLicense then
  begin
    if not HasReadFullAgreement then
      HasReadFullAgreement := IsLicenseScrolledToBottom();

    if (not HasReadFullAgreement) or (not WizardForm.LicenseAcceptedRadio.Checked) then
    begin
      UpdateAgreementStatusVisual(True);
      MsgBox(
        'You must scroll to the bottom of the Privacy Policy, Disclaimer, and GNU GPL-3.0 License and select "I accept the agreement" to install Robin Hood.',
        mbInformation, MB_OK);
      Result := False;
    end;
  end;
end;
