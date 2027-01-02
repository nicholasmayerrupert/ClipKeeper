; Makes ClipKeeper-Setup.exe with Inno Setup 7: put ClipKeeper.exe, ffmpeg.exe and ffmpeg-license.txt next
; to this file and run: ISCC setup.iss
#ifndef Name
  #define Name "ClipKeeper"
  #define Id "6E0B7C52-3B1F-4F0E-9C55-5A3D0C1E8B47"
  #define Dir "{localappdata}\ClipKeeper"
  #define Pack "lzma2/max"
#endif
#define Version GetVersionNumbersString("ClipKeeper.exe")
#define Version Copy(Version, 1, RPos(".", Version) - 1)

[Setup]
AppId={{{#Id}}
AppName={#Name}
AppVersion={#Version}
AppVerName={#Name}
AppPublisherURL=https://github.com/nicholasmayerrupert/ClipKeeper
DefaultDirName={#Dir}
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
CloseApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
Compression={#Pack}
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\ClipKeeper.exe
OutputBaseFilename={#Name}-Setup
OutputDir=.

[Messages]
ReadyLabel1=ClipKeeper always remembers the last few minutes of your screen, so you can save a clip after something happens.
ReadyLabel2b=Click Install to start. Windows will ask for permission once: choose Yes.
FinishedHeadingLabel=ClipKeeper is ready
FinishedLabel=It runs in the background and starts with your PC.%n%nAlt + F10   saves the last 20 minutes as a clip%nAlt + Z   opens the menu%n%nYour clips go to the ClipKeeper folder in Videos. You can change the length, the folder and more in the menu.
ClickFinish=
ConfirmUninstall=Remove %1? Your saved clips will be kept.

[Files]
Source: "ClipKeeper.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "ffmpeg.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "ffmpeg-license.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#Name}"; Filename: "{app}\ClipKeeper.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\ClipKeeper.exe"; Parameters: "--setup {code:Direct}"; StatusMsg: "Starting ClipKeeper..."; Flags: waituntilterminated

[UninstallDelete]
Type: files; Name: "{app}\settings.txt"
Type: files; Name: "{app}\session.txt"
Type: files; Name: "{app}\clipkeeper.log*"
Type: files; Name: "{app}\ClipKeeper.*.exe"
Type: files; Name: "{app}\update.*"
Type: files; Name: "{app}\*.now"
Type: files; Name: "{app}\*.old"
Type: dirifempty; Name: "{app}"

[Code]
// /DIRECT installs without asking for administrator rights, and so without starting at sign-in.
function Direct(Param: String): String;
begin
  Result := '';
  if Pos('/DIRECT', Uppercase(GetCmdTail)) > 0 then Result := '--direct';
end;

// A program that is running can't be replaced, but it can be renamed.
procedure Free(Name: String);
var I: Integer; F: String;
begin
  F := ExpandConstant('{app}\') + Name;
  if not FileExists(F) or DeleteFile(F) then exit;
  for I := 1 to 9 do begin
    DeleteFile(F + IntToStr(I) + '.old');
    if RenameFile(F, F + IntToStr(I) + '.old') then exit;
  end;
end;

// Ask a running ClipKeeper to finish what it is writing and leave, then make room for the new files.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var I: Integer; Quit: String;
begin
  Result := '';
  if not FileExists(ExpandConstant('{app}\ClipKeeper.exe')) then exit;
  Quit := ExpandConstant('{app}\quit.now');
  SaveStringToFile(Quit, '', False);
  for I := 1 to 40 do begin
    if DeleteFile(ExpandConstant('{app}\ClipKeeper.exe')) then break;
    Sleep(200);
  end;
  DeleteFile(Quit);
  Free('ClipKeeper.exe'); Free('ffmpeg.exe');
end;

function InitializeUninstall: Boolean;
var Code: Integer; Exe: String;
begin
  Exe := ExpandConstant('{app}\ClipKeeper.exe'); Result := True;
  if not FileExists(Exe) then exit;
  Result := Exec(Exe, '--remove ' + Direct(''), '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
  if not Result then SuppressibleMsgBox('ClipKeeper could not be stopped, so nothing was removed. Try again, and choose Yes when Windows asks for permission.', mbError, MB_OK, IDOK);
end;
