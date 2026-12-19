; Copyright (C) 2026 Michael Nicola
; SPDX-License-Identifier: GPL-3.0-only
#ifndef PublishDir
  #define PublishDir "..\artifacts\Avalonia-0.9.0-beta1\win-x64"
#endif
#define Name "SaarOSS Mail Avalonia (Test)"
#ifndef AppVersion
  #define AppVersion "0.9.0-beta1"
#endif
#ifndef AppFileVersion
  #define AppFileVersion "0.9.0.1"
#endif
#ifndef InstallId
  #define InstallId "{D761F284-CCDB-49DC-BB01-B4C851B2982A}"
#endif
#ifndef InstallName
  #define InstallName Name
#endif
#define AppExe "SaarOSS.Mail.Desktop.Avalonia.exe"

[Setup]
AppId={{#InstallId}
AppName={#InstallName}
AppVersion={#AppVersion}
AppPublisher=Michael Nicola
AppPublisherURL=https://saaross.de
DefaultDirName={localappdata}\Programs\{#InstallName}
DefaultGroupName={#InstallName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\artifacts\Avalonia-{#AppVersion}
OutputBaseFilename=SaarOSS-Mail-{#AppVersion}-Avalonia-Setup
SetupIconFile=..\src\SaarOSS.Mail.Desktop.Avalonia\Assets\saaross-mail-windows.ico
UninstallDisplayIcon={app}\saaross-mail-brief-v2.ico
LicenseFile=..\LICENSE
VersionInfoVersion={#AppFileVersion}
VersionInfoProductTextVersion={#AppVersion}
CloseApplications=no
RestartApplications=no
WizardStyle=modern
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\src\SaarOSS.Mail.Desktop.Avalonia\Assets\saaross-mail-windows.ico"; DestDir: "{app}"; DestName: "saaross-mail-brief-v2.ico"; Flags: ignoreversion

[Tasks]
Name: "desktopicon"; Description: "Eigene Avalonia-Desktop-Verknüpfung erstellen"; Flags: unchecked

[Icons]
Name: "{group}\{#InstallName}"; Filename: "{app}\{#AppExe}"; IconFilename: "{app}\saaross-mail-brief-v2.ico"
Name: "{autodesktop}\{#InstallName}"; Filename: "{app}\{#AppExe}"; IconFilename: "{app}\saaross-mail-brief-v2.ico"; Tasks: desktopicon

[Code]
const
  ReparsePoint = $400;
  MissingAttributes = $FFFFFFFF;
  OldRuntimeFile = 'mscordaccore_amd64_amd64_10.0.1526.53008.dll';
  OldRuntimeHash = '3EB536B8BD054C0B4A19332D25FFC90787F307B0367BAE4DC222417D8107D247';
var
  ProgramBackup: String;
  ProgramBackupReady: Boolean;
  SetupCommitted: Boolean;

function GetPathAttributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

procedure RefuseReparsePoint(Path: String);
var
  Attributes: Cardinal;
begin
  Attributes := GetPathAttributes(Path);
  if (Attributes <> MissingAttributes) and ((Attributes and ReparsePoint) <> 0) then
    RaiseException('Eine Umleitung im Installations- oder Sicherungspfad wurde abgewiesen: ' + Path);
end;

procedure RefuseReparseAncestors(Path: String);
var
  ParentPath: String;
begin
  Path := ExpandFileName(Path);
  repeat
    RefuseReparsePoint(Path);
    ParentPath := ExtractFileDir(Path);
    if ParentPath = Path then Exit;
    Path := ParentPath;
  until Path = '';
end;

procedure CopyProgramFiles(SourceDir, DestinationDir: String; Restoring: Boolean);
var
  Entry: TFindRec;
  SourcePath, DestinationPath: String;
  Unchanged: Boolean;
begin
  RefuseReparsePoint(SourceDir);
  RefuseReparsePoint(DestinationDir);
  if not ForceDirectories(DestinationDir) then
    RaiseException('Das Ziel der Programmsicherung konnte nicht angelegt werden.');
  if FindFirst(AddBackslash(SourceDir) + '*', Entry) then
  try
    repeat
      if (Entry.Name <> '.') and (Entry.Name <> '..') then
      begin
        SourcePath := AddBackslash(SourceDir) + Entry.Name;
        DestinationPath := AddBackslash(DestinationDir) + Entry.Name;
        RefuseReparsePoint(SourcePath);
        RefuseReparsePoint(DestinationPath);
        if (Entry.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          CopyProgramFiles(SourcePath, DestinationPath, Restoring)
        else begin
          Unchanged := False;
          if Restoring and FileExists(DestinationPath) then
          try
            Unchanged := GetSHA256OfFile(SourcePath) = GetSHA256OfFile(DestinationPath);
          except
            Log('Prüfsummenvergleich bei der Wiederherstellung nicht möglich: ' + Entry.Name);
          end;
          if not Unchanged then
          begin
            if not CopyFile(SourcePath, DestinationPath, False) then
              RaiseException('Eine Programmdatei konnte nicht kopiert werden: ' + Entry.Name);
            if Restoring then
              Log('Vorherige Programmdatei wiederhergestellt: ' + Entry.Name);
          end;
        end;
      end;
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
end;

procedure RemoveOldRuntimeFile(AppDir: String);
var
  Path: String;
begin
  Path := AddBackslash(AppDir) + OldRuntimeFile;
  RefuseReparsePoint(Path);
  if not FileExists(Path) then Exit;
  if CompareText(GetSHA256OfFile(Path), OldRuntimeHash) <> 0 then
    RaiseException('Die alte Laufzeitdatei hat eine unerwartete Prüfsumme. Die Datei wurde erhalten: ' + OldRuntimeFile);
  if not DeleteFile(Path) then
    RaiseException('Die alte Laufzeitdatei ist noch in Benutzung oder kann nicht entfernt werden: ' + OldRuntimeFile);
  Log('Veraltete .NET-Laufzeitdatei nach Sicherung entfernt: ' + OldRuntimeFile);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppDir, BackupBase: String;
  Suffix: Integer;
begin
  Result := '';
  try
    AppDir := ExpandConstant('{app}');
    RefuseReparseAncestors(AppDir);
    if ProgramBackupReady then
    begin
      RemoveOldRuntimeFile(AppDir);
      Exit;
    end;
    if not FileExists(AddBackslash(AppDir) + '{#AppExe}') then Exit;
    BackupBase := AppDir + '.saaross-sicherung-' + GetDateTimeString('yyyymmdd-hhnnss', '-', ':');
    ProgramBackup := BackupBase;
    Suffix := 0;
    while DirExists(ProgramBackup) or FileExists(ProgramBackup) do
    begin
      Suffix := Suffix + 1;
      ProgramBackup := BackupBase + '-' + IntToStr(Suffix);
    end;
    RefuseReparseAncestors(ProgramBackup);
    CopyProgramFiles(AppDir, ProgramBackup, False);
    ProgramBackupReady := True;
    Log('Avalonia-Programmsicherung abgeschlossen: ' + ProgramBackup);
    RemoveOldRuntimeFile(AppDir);
  except
    Result := 'Die bestehende Avalonia-Installation konnte vor der Aktualisierung nicht gesichert werden. ' + GetExceptionMessage;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssDone then SetupCommitted := True;
end;

procedure DeinitializeSetup;
begin
  if ProgramBackupReady and not SetupCommitted then
  try
    RefuseReparseAncestors(ExpandConstant('{app}'));
    RefuseReparseAncestors(ProgramBackup);
    CopyProgramFiles(ProgramBackup, ExpandConstant('{app}'), True);
    Log('Vorheriger Avalonia-Programmstand wiederhergestellt.');
  except
    Log('Wiederherstellung fehlgeschlagen: ' + GetExceptionMessage);
    SuppressibleMsgBox('Die vorherigen Programmdateien konnten nicht vollständig wiederhergestellt werden. Die Sicherung liegt unter: ' + ProgramBackup,
      mbError, MB_OK, IDOK);
  end;
end;
