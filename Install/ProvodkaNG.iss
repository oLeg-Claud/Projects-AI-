; Inno Setup 6.6.1. Compile (F9) publishes the current desktop sources.
#define Stage AddBackslash(SourcePath) + "build\" + GetDateTimeString("yyyymmdd-hhnnss", "", "")
#define PublishScript AddBackslash(SourcePath) + "Publish.ps1"
#if Exec("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File """ + PublishScript + """ -Stage """ + Stage + """", SourcePath, 1, SW_HIDE) != 0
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
