; Inno Setup 6.6.1. Compile (F9) publishes the current desktop sources.
#ifdef ReleaseStage
  #define Stage ReleaseStage
#else
  #define Stage AddBackslash(SourcePath) + "build\" + GetDateTimeString("yyyymmdd-hhnnss", "", "")
#endif
#define PublishScript AddBackslash(SourcePath) + "Publish.ps1"
; ISCC is a 32-bit process. Sysnative bypasses WOW64 filesystem redirection.
#define PublishPowerShell GetEnv("windir") + "\System32\WindowsPowerShell\v1.0\powershell.exe"
#if FileExists(GetEnv("windir") + "\Sysnative\WindowsPowerShell\v1.0\powershell.exe")
  #undef PublishPowerShell
  #define PublishPowerShell GetEnv("windir") + "\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
#endif
#if Exec(PublishPowerShell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File """ + PublishScript + """ -Stage """ + Stage + """", SourcePath, 1, SW_HIDE) != 0
  #error "Publish failed. Run Publish.ps1 -Stage .\build\diagnostic to see the error."
#endif
#define AppDir Stage + "\app"
#define AppExe "ProvodkaNG.Desktop.exe"
#define AppVer GetFileVersion(AppDir + "\" + AppExe)

[Setup]
AppId={{98F417AC-6D67-4D04-B170-0411E68D7ACB}
AppName=ПРОВОДКА NG
AppVersion={#AppVer}
VersionInfoVersion={#AppVer}
VersionInfoTextVersion={#AppVer}
VersionInfoProductVersion={#AppVer}
VersionInfoProductTextVersion={#AppVer}
AppPublisher=Provodka NG
DefaultDirName={localappdata}\Programs\ProvodkaNG
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
DisableProgramGroupPage=yes
WizardStyle=modern
SetupIconFile=..\ProvodkaNG\ProvodkaNG.Desktop\Assets\app-icon.ico
UninstallDisplayIcon={app}\{#AppExe}
OutputDir=Output
OutputBaseFilename=ProvodkaNG-{#AppVer}-win-x64-Setup
Compression=lzma2/fast
SolidCompression=yes
CloseApplications=no
RestartApplications=no

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; Flags: unchecked

[Files]
Source: "{#AppDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\ПРОВОДКА NG"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\ПРОВОДКА NG"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Code]
// Local WMI enumerates by executable name, including the legacy releases that
// did not create an app mutex. No process is closed or terminated by Setup.
function FindRunningApp(var Running: Boolean): Boolean;
var
  Locator, Service, Processes: Variant;
begin
  Result := False;
  Running := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\cimv2');
    Processes := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = ''ProvodkaNG.Desktop.exe''');
    Running := Processes.Count > 0;
    Result := True;
  except
    Log('Unable to verify that PROVODKA NG is closed: ' + GetExceptionMessage);
  end;
end;

function AppInstallBlockReason(): String;
var
  Running: Boolean;
begin
  Result := '';
  if not FindRunningApp(Running) then
    Result := 'Не удалось проверить, что ПРОВОДКА NG закрыта. Установка отменена.'
  else if Running then
    Result := 'ПРОВОДКА NG запущена. Закройте все экземпляры программы и повторите установку.';
end;

function InitializeSetup(): Boolean;
var
  Reason: String;
begin
  Reason := AppInstallBlockReason();
  Result := Reason = '';
  if not Result then
  begin
    Log(Reason);
    SuppressibleMsgBox(Reason, mbError, MB_OK, IDOK);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Recheck after the installer UI, before any application files are replaced.
  // Never force-close the application or make a restart necessary.
  NeedsRestart := False;
  Result := AppInstallBlockReason();
  if Result <> '' then Log(Result);
end;
