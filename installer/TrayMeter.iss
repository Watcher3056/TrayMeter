; TrayMeter installer made with Inno Setup (https://jrsoftware.org/isinfo.php).
; Per-user install, no admin rights, Windows 10 and 11. build.ps1 runs it when Inno Setup is installed.

#define AppVersion "1.2.1"

[Setup]
AppId={{D912D913-AD88-4CE2-B7A9-49D0708B6339}
AppName=TrayMeter
AppVersion={#AppVersion}
AppVerName=TrayMeter {#AppVersion}
AppPublisher=Watcher3056
AppPublisherURL=https://github.com/Watcher3056/TrayMeter
AppSupportURL=https://github.com/Watcher3056/TrayMeter/issues
AppCopyright=Copyright (c) 2026 Max Toka. MIT License.
VersionInfoVersion={#AppVersion}.0
VersionInfoCompany=Watcher3056
VersionInfoDescription=TrayMeter Setup
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\TrayMeter
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
WizardStyle=modern dynamic
WizardSizePercent=100
SetupIconFile=..\build\TrayMeter.ico
WizardSmallImageFile=wizard-logo-55.bmp,wizard-logo-83.bmp,wizard-logo-110.bmp,wizard-logo-138.bmp
WizardImageAlphaFormat=premultiplied
UninstallDisplayIcon={app}\TrayMeter.exe
UninstallDisplayName=TrayMeter
CloseApplications=no
; no compression: the app is tiny, and packed data looks suspicious to some antivirus engines
Compression=none
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=TrayMeter-Setup

[Messages]
WizardSelectTasks=Install TrayMeter
SelectTasksDesc=CPU, GPU, RAM, disk and network load on your taskbar.
SelectTasksLabel2=TrayMeter installs for your user only, no admin rights needed.%nYou can change this later: right-click TrayMeter for settings.
FinishedHeadingLabel=TrayMeter is installed
FinishedLabelNoIcons=Look at your taskbar: right-click a graph for settings, click it for Task Manager.
FinishedLabel=Look at your taskbar: right-click a graph for settings, click it for Task Manager.

[Tasks]
Name: "autostart"; Description: "Start with Windows"

[Files]
Source: "..\build\TrayMeter.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\TrayMeter"; Filename: "{app}\TrayMeter.exe"; Comment: "CPU, GPU, RAM, disk and network load"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TrayMeter"; ValueData: """{app}\TrayMeter.exe"""; Tasks: autostart; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\TrayMeter"; Flags: uninsdeletekey

[Run]
Filename: "{app}\TrayMeter.exe"; Description: "Launch TrayMeter"; Flags: nowait postinstall skipifsilent

[Code]
// A running TrayMeter closes when asked with --exit.
procedure CloseTrayMeter(const Exe: String);
var
  Code: Integer;
begin
  if FileExists(Exe) then
  begin
    Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Sleep(1500);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Old: String;
begin
  CloseTrayMeter(ExpandConstant('{app}\TrayMeter.exe'));
  // TrayMeter 1.2.0 and older came with their own uninstaller: this setup takes over
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\TrayMeter', 'InstallLocation', Old) then
    DeleteFile(AddBackslash(Old) + 'Uninstall.exe');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\TrayMeter');
  Result := '';
end;

// One options page, then straight to installing: its button says so.
procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectTasks then
    WizardForm.NextButton.Caption := SetupMessage(msgButtonInstall);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    CloseTrayMeter(ExpandConstant('{app}\TrayMeter.exe'));
end;
