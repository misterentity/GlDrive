#define MyAppName "GlDrive"
#ifndef MyAppVersion
  #define MyAppVersion "0.0.0"
#endif
#define MyAppPublisher "GlDrive"
#define MyAppExeName "GlDrive.exe"
#define MyAppDescription "Mount a glftpd FTPS server as a Windows drive letter"

[Setup]
AppId={{B8F3A1D2-7C4E-4F5A-9B6D-1E2F3A4B5C6D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=output
OutputBaseFilename=GlDriveSetup-v{#MyAppVersion}
SetupIconFile=..\src\GlDrive\Assets\gldrive.ico
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=admin
WizardStyle=modern
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "Start GlDrive automatically when Windows starts"; GroupDescription: "Startup:"

[Dirs]
; The SYSTEM update task cannot resolve the interactive user's %AppData%, so the hand-off
; record lives in handoff\. users-modify lets the non-elevated app write it. This is untrusted
; input to an elevated process by design: it carries no install destination and no code, and the
; package it names is re-verified against the RSA key compiled into GlDrive.exe.
; ONLY handoff\ is user-writable, and the updater never writes there. Its logs and completion
; signals live under {app}\.update-recovery: an elevated write into a user-writable folder can be
; redirected anywhere with a junction. Inno only ADDS permissions, so the modify grant that
; earlier installers placed on the parent is reset by register-update-task.ps1 below.
Name: "{commonappdata}\GlDrive"
Name: "{commonappdata}\GlDrive\handoff"; Permissions: users-modify

[Files]
; Published app files (self-contained)
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

; WinFsp installer (bundled for silent install if needed)
Source: "deps\winfsp.msi"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: not IsWinFspInstalled

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Auto-start entry (only if user selected the task)
Root: HKCU; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
; Install WinFsp silently if not already installed
Filename: "msiexec.exe"; Parameters: "/i ""{tmp}\winfsp.msi"" /qn /norestart"; StatusMsg: "Installing WinFsp driver..."; Flags: runhidden waituntilterminated; Check: not IsWinFspInstalled

; Register the SYSTEM task that applies updates without an interactive UAC prompt.
; Done in PowerShell, not schtasks: schtasks /create REQUIRES a schedule and its /sd date format
; is locale-dependent (01/01/2099 is rejected where yyyy/mm/dd is expected). Register-ScheduledTask
; needs no trigger at all, which is exactly right - the task is on-demand only.
; Failure is non-fatal; the app falls back to the elevation prompt.
Filename: "powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\register-update-task.ps1"" -InstallDir ""{app}"""; StatusMsg: "Registering unattended update task..."; Flags: runhidden

; Launch after install
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Kill GlDrive before uninstall
Filename: "taskkill.exe"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "KillGlDrive"
; Leaving a SYSTEM task pointed at a deleted executable behind would be both broken and untidy.
Filename: "schtasks.exe"; Parameters: "/delete /f /tn ""GlDrive Update Installer"""; Flags: runhidden; RunOnceId: "DelUpdateTask"
Filename: "schtasks.exe"; Parameters: "/delete /f /tn ""GlDrive Update Cleanup"""; Flags: runhidden; RunOnceId: "DelCleanupTask"

[UninstallDelete]
; Clean up app directory (but NOT %AppData%\GlDrive — keep user config)
Type: filesandordirs; Name: "{app}"

[Code]
function IsWinFspInstalled: Boolean;
var
  DllPath: String;
begin
  // Check for WinFsp DLL in System32
  DllPath := ExpandConstant('{sys}\winfsp-x64.dll');
  Result := FileExists(DllPath);

  // Also check registry as fallback
  if not Result then
    Result := RegKeyExists(HKEY_LOCAL_MACHINE, 'SOFTWARE\WinFsp');
end;

function InitializeSetup(): Boolean;
var
  WinFspMsi: String;
begin
  Result := True;

  // If WinFsp is not installed, check that we have the MSI bundled
  if not IsWinFspInstalled then
  begin
    WinFspMsi := ExpandConstant('{src}\deps\winfsp.msi');
    // The MSI will be extracted to {tmp} during install, so just warn if check fails at runtime
    Log('WinFsp not detected — will install from bundled MSI.');
  end
  else
    Log('WinFsp already installed — skipping driver install.');
end;
