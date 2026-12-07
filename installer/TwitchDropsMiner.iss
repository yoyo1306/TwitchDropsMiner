#define AppName "Twitch Drops Miner"
#define AppDataName "TwitchDropsMiner"
#ifndef AppVersion
  #define AppVersion "2.0.3"
#endif
#define AppPublisher "TwitchDropsMiner"
#define AppExeName "TwitchDropsMiner.exe"
#define PublishDir "..\publish"

[Setup]
AppId={{6D4B8C2F-9A1E-4C7D-8F25-3B9A6E1C4D82}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=TwitchDropsMiner-Setup-{#AppVersion}
SetupIconFile=..\assets\icons\pickaxe.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern dynamic
ChangesEnvironment=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "french"; MessagesFile: "compiler:Languages\French.isl"

[Tasks]
Name: "desktopicon"; Description: "Créer un raccourci sur le Bureau"; GroupDescription: "Raccourcis supplémentaires :"; Flags: unchecked
Name: "addtopath"; Description: "Ajouter Twitch Drops Miner au PATH système (accès ligne de commande)"; GroupDescription: "Options avancées :"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "settings.json,session.json,cookies.jar,log.txt,dump.dat,lock.file,cache\*,webview2\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; Directement à la racine du Menu Démarrer, sans sous-dossier et sans raccourci Désinstaller
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Lancer {#AppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  EnvRegKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';
  RunRegKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

procedure StopRunningMinerInstances;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM TwitchDropsMiner.exe /T', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function NormalizePathSegment(const Value: String): String;
begin
  Result := Trim(Value);
  while (Length(Result) > 1) and (Result[Length(Result)] = '\') do
    Delete(Result, Length(Result), 1);
end;

procedure UpdateSystemPath(const TargetDir: String; const AddEntry: Boolean);
var
  CurrentPath, Entry, NormalizedTarget, NewPath: String;
  PosSemi: Integer;
  Found: Boolean;
begin
  if not RegQueryStringValue(HKEY_LOCAL_MACHINE, EnvRegKey, 'Path', CurrentPath) then
    CurrentPath := '';

  NormalizedTarget := Lowercase(NormalizePathSegment(TargetDir));
  NewPath := '';
  Found := False;

  while CurrentPath <> '' do
  begin
    PosSemi := Pos(';', CurrentPath);
    if PosSemi > 0 then
    begin
      Entry := Copy(CurrentPath, 1, PosSemi - 1);
      Delete(CurrentPath, 1, PosSemi);
    end
    else
    begin
      Entry := CurrentPath;
      CurrentPath := '';
    end;

    if Trim(Entry) = '' then
      Continue;

    if Lowercase(NormalizePathSegment(Entry)) = NormalizedTarget then
    begin
      Found := True;
      if not AddEntry then
        Continue;
    end;

    if NewPath <> '' then
      NewPath := NewPath + ';';
    NewPath := NewPath + Entry;
  end;

  if AddEntry and (not Found) then
  begin
    if NewPath <> '' then
      NewPath := NewPath + ';';
    NewPath := NewPath + NormalizePathSegment(TargetDir);
  end;

  RegWriteExpandStringValue(HKEY_LOCAL_MACHINE, EnvRegKey, 'Path', NewPath);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningMinerInstances;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    UpdateSystemPath(ExpandConstant('{app}'), WizardIsTaskSelected('addtopath'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopRunningMinerInstances;
    UpdateSystemPath(ExpandConstant('{app}'), False);
    RegDeleteValue(HKEY_CURRENT_USER, RunRegKey, 'TwitchDropsMiner');
  end;
end;
