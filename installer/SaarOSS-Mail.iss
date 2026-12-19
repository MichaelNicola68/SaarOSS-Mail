; SaarOSS Mail - Copyright (C) 2026 Michael Nicola
; SPDX-License-Identifier: GPL-3.0-only

#define AppName "SaarOSS Mail"
#ifndef AppVersion
  #error AppVersion muss vom Build-Skript aus der Projektdatei übergeben werden.
#endif
#ifndef AppFileVersion
  #error AppFileVersion muss vom Build-Skript aus der Projektdatei übergeben werden.
#endif
#define AppPublisher "SaarOSS"
#define AppExeName "SaarOSS.Mail.exe"
#define PublishDir "..\artifacts\publish\win-x64"

[Setup]
AppId={{39CF5DAD-C889-430B-AF04-785C56DF137D}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={localappdata}\Programs\SaarOSS Mail
UsePreviousAppDir=yes
UsePreviousGroup=yes
DefaultGroupName={#AppName}
PrivilegesRequired=lowest
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
OutputDir=..\artifacts\installer
OutputBaseFilename=SaarOSS-Mail-Setup
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\Assets\saaross-mail.ico
SetupIconFile=..\src\SaarOSS.Mail\Assets\saaross-mail.ico
LicenseFile=..\LICENSE
InfoBeforeFile=Hinweise.txt
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#AppFileVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription=Deutschsprachiger E-Mail-Client unter GNU GPL-3.0-only

[Languages]
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "Desktop-Verknüpfung erstellen"; GroupDescription: "Zusätzliche Verknüpfungen:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\LICENSE"; DestDir: "{app}\Lizenz"; Flags: ignoreversion
Source: "..\AUTHORS.md"; DestDir: "{app}\Lizenz"; DestName: "Urheber.md"; Flags: ignoreversion
Source: "..\THIRD_PARTY_NOTICES.md"; DestDir: "{app}\Lizenz"; Flags: ignoreversion
Source: "Lizenzen\BouncyCastle-2.6.2.md"; DestDir: "{app}\Lizenz"; Flags: ignoreversion
Source: "Lizenzen\SQLite-Hinweise.txt"; DestDir: "{app}\Lizenz"; Flags: ignoreversion
Source: "Lizenzen\Apache-2.0.txt"; DestDir: "{app}\Lizenz"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\Assets\saaross-mail.ico"; IconIndex: 0
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\Assets\saaross-mail.ico"; IconIndex: 0; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "SaarOSS Mail starten"; Flags: postinstall nowait skipifsilent

; Keine UninstallDelete-Regel für Benutzerprofil- oder Kontodaten.

[Code]
var
  BackupRoot: String;
  InstallationSucceeded: Boolean;
  BackupReady: Boolean;

procedure CopyDirectoryTree(SourceDir, DestDir: String);
var
  FindRec: TFindRec;
  SourcePath, DestPath: String;
begin
  if not DirExists(SourceDir) then
    Exit;
  if not ForceDirectories(DestDir) then
    RaiseException('Der Sicherungsordner konnte nicht erstellt werden: ' + DestDir);
  if FindFirst(AddBackslash(SourceDir) + '*', FindRec) then
  try
    repeat
      if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
      begin
        SourcePath := AddBackslash(SourceDir) + FindRec.Name;
        DestPath := AddBackslash(DestDir) + FindRec.Name;
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          CopyDirectoryTree(SourcePath, DestPath)
        else if not CopyFile(SourcePath, DestPath, False) then
          RaiseException('Eine vorhandene Programmdatei konnte nicht gesichert werden: ' + SourcePath);
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

procedure RestoreDirectoryTree(SourceDir, DestDir: String; PreserveProtectedProfile: Boolean);
var
  FindRec: TFindRec;
  SourcePath, DestPath: String;
begin
  if not DirExists(SourceDir) then
    Exit;
  if not ForceDirectories(DestDir) then
    RaiseException('Der Installationsordner konnte bei der Wiederherstellung nicht erstellt werden.');
  if FindFirst(AddBackslash(SourceDir) + '*', FindRec) then
  try
    repeat
      if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
      begin
        SourcePath := AddBackslash(SourceDir) + FindRec.Name;
        DestPath := AddBackslash(DestDir) + FindRec.Name;
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          RestoreDirectoryTree(SourcePath, DestPath, PreserveProtectedProfile)
        else if PreserveProtectedProfile and ((CompareText(FindRec.Name, 'compose.dat') = 0) or (CompareText(FindRec.Name, 'contacts.dat') = 0) or (CompareText(FindRec.Name, 'rules.dat') = 0)) then
        begin
          { Vorhandene geschützte Profildateien können währenddessen geändert worden sein. }
          if not CopyFile(SourcePath, DestPath, True) then
            Log('Aktuelle geschützte Profildatei bleibt erhalten, sofern vorhanden: ' + FindRec.Name);
        end
        else if not CopyFile(SourcePath, DestPath, False) then
          Log('Datei bei Rollback nicht ersetzbar; bestehende Datei bleibt erhalten: ' + DestPath);
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

procedure BackupProfileFile(FileName: String);
var
  SourcePath, DestPath: String;
begin
  SourcePath := GetEnv('SAAROSS_MAIL_DATA_ROOT');
  if SourcePath = '' then
    SourcePath := ExpandConstant('{localappdata}');
  SourcePath := AddBackslash(ExpandFileName(SourcePath)) + 'SaarOSS Mail\' + FileName;
  if FileExists(SourcePath) then
  begin
    DestPath := AddBackslash(BackupRoot) + 'Profil\' + FileName;
    if not ForceDirectories(ExtractFileDir(DestPath)) then
      RaiseException('Der Sicherungsordner für persönliche Einstellungen konnte nicht erstellt werden.');
    if not CopyFile(SourcePath, DestPath, False) then
      RaiseException('Die persönliche Einstellung konnte nicht gesichert werden: ' + FileName);
  end;
end;

procedure CreatePreUpdateBackup;
var
  Stamp, DataRoot: String;
begin
  Stamp := GetDateTimeString('yyyymmdd-hhnnss', '-', ':');
  DataRoot := GetEnv('SAAROSS_MAIL_DATA_ROOT');
  if DataRoot = '' then
    DataRoot := ExpandConstant('{localappdata}');
  BackupRoot := AddBackslash(ExpandFileName(DataRoot)) + 'SaarOSS Mail\installer-backups\{#AppVersion}-' + Stamp;
  if not ForceDirectories(BackupRoot) then
    RaiseException('Die Sicherung vor der Installation konnte nicht angelegt werden.');
  CopyDirectoryTree(ExpandConstant('{app}'), AddBackslash(BackupRoot) + 'Programm');
  BackupProfileFile('accounts.json');
  BackupProfileFile('preferences.json');
  BackupProfileFile('navigation-state.json');
  BackupProfileFile('ui-settings.json');
  BackupProfileFile('compose.dat');
  BackupProfileFile('contacts.dat');
  BackupProfileFile('rules.dat');
  BackupReady := True;
end;

procedure RestorePreUpdateBackup;
var
  AppDir, ProfileDir: String;
begin
  if (BackupRoot = '') or not BackupReady or not DirExists(BackupRoot) then
    Exit;
  AppDir := ExpandConstant('{app}');
  if DirExists(AddBackslash(BackupRoot) + 'Programm') then
  begin
    DelTree(AppDir, True, True, True);
    if not ForceDirectories(AppDir) then
      RaiseException('Der Programmordner konnte für die Wiederherstellung nicht angelegt werden.');
    RestoreDirectoryTree(AddBackslash(BackupRoot) + 'Programm', AppDir, False);
  end;
  if not DirExists(AddBackslash(BackupRoot) + 'Programm') then
    DelTree(AppDir, True, True, True);
  ProfileDir := AddBackslash(BackupRoot) + 'Profil';
  if DirExists(ProfileDir) then
  begin
    AppDir := GetEnv('SAAROSS_MAIL_DATA_ROOT');
    if AppDir = '' then
      AppDir := ExpandConstant('{localappdata}');
    RestoreDirectoryTree(ProfileDir, AddBackslash(ExpandFileName(AppDir)) + 'SaarOSS Mail', True);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    CreatePreUpdateBackup
  else if CurStep = ssDone then
    InstallationSucceeded := True;
end;

procedure DeinitializeSetup;
begin
  if (not InstallationSucceeded) and (BackupRoot <> '') then
  begin
    try
      RestorePreUpdateBackup;
    except
      Log('Wiederherstellung des vorherigen Installationsstands fehlgeschlagen: ' + GetExceptionMessage);
    end;
  end;
end;

