; SPDX-License-Identifier: GPL-3.0-only
;
; The setup of MegaGlass (Inno Setup 6): installs dist\win-x64 for this user into
; %LOCALAPPDATA%\Programs\MegaGlass, the folder of the portable exe too, with no administrator
; rights. It adds MegaGlass to the Start menu and to Settings > Apps. The uninstaller also removes
; the link registrations that the app writes at each start, and on request the data of the app.
;
;   .\scripts\build-app.ps1 -Setup                   # dist\MegaGlass-windows-<version>-setup.exe
;   ISCC installer\MegaGlass.iss                     # the same from the dist\win-x64 already built
;   ISCC /DSourceDir=<app folder> /DOutputDir=<folder> installer\MegaGlass.iss

#ifndef SourceDir
  #define SourceDir SourcePath + "..\dist\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir SourcePath + "..\dist"
#endif
#define AppExe SourceDir + "\MegaGlass.exe"
#if !FileExists(AppExe)
  #error dist\win-x64\MegaGlass.exe is missing. Run .\scripts\build-app.ps1 first.
#endif
; The version of the app, without the commit (0.1.0+abc123 > 0.1.0), as build-app.ps1 names it.
#ifndef AppVersion
  #define ProductVersion GetStringFileInfo(AppExe, "ProductVersion")
  #define AppVersion Pos("+", ProductVersion) ? Copy(ProductVersion, 1, Pos("+", ProductVersion) - 1) : ProductVersion
#endif

[Setup]
; The identity of the installed app in Settings > Apps: it never changes, so a new setup updates it.
AppId={{3FE18D05-F2E9-481E-AB97-03667223BCD4}
AppName=MegaGlass
AppVersion={#AppVersion}
AppVerName=MegaGlass {#AppVersion}
AppPublisher=MegaGlass
AppPublisherURL=https://github.com/Turtlecute33/MegaGlass-Windows
AppSupportURL=https://github.com/Turtlecute33/MegaGlass-Windows/issues
AppUpdatesURL=https://github.com/Turtlecute33/MegaGlass-Windows/releases
VersionInfoVersion={#GetVersionNumbersString(AppExe)}
VersionInfoProductName=MegaGlass for Windows
VersionInfoDescription=MegaGlass Setup
; For this user only: no administrator rights, and the same folder as the portable exe.
PrivilegesRequired=lowest
DefaultDirName={autopf}\MegaGlass
DisableDirPage=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 2004, as SupportedOSPlatformVersion in MegaGlass.csproj: the app is not tested on older versions.
MinVersion=10.0.19041
; The app holds this mutex while it runs (Program.ClaimInstance): setup and uninstall wait for it to quit.
AppMutex=app.megaglass.instance
; The uninstaller removes the link registrations: Explorer reads them again.
ChangesAssociations=yes
SetupIconFile={#SourcePath}..\src\MegaGlass\Assets\MegaGlass.ico
UninstallDisplayIcon={app}\MegaGlass.exe
UninstallDisplayName=MegaGlass
OutputDir={#OutputDir}
OutputBaseFilename=MegaGlass-windows-{#AppVersion}-setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Files of older versions that the app no longer has: an update does not remove them by itself.
Type: files; Name: "{app}\Assets\AppIcon-256.png"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\MegaGlass"; Filename: "{app}\MegaGlass.exe"
Name: "{autodesktop}\MegaGlass"; Filename: "{app}\MegaGlass.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MegaGlass.exe"; Description: "{cm:LaunchProgram,MegaGlass}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Uninstall removes only the folders that setup created; this one can be older (the portable exe).
Type: dirifempty; Name: "{app}"

[Code]
const
  BrowserClient = 'Software\Clients\StartMenuInternet\MegaGlass';
  BrowserClass = 'Software\Classes\MegaGlassURL';
  RegisteredApps = 'Software\RegisteredApplications';
  RuntimeApps = 'Software\Microsoft\WindowsAppRuntimeApplications';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  ApprovedKey = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run';

{ A command that starts a MegaGlass from this folder: the installed one or one that the portable exe unpacked. }
function IsOwnCommand(const Command: String): Boolean;
var
  Text: String;
begin
  { The program of the command is in this folder: the command starts with it, in quotes or not.
    A command of another program that only names this folder (in an argument) is not ours. }
  Text := Lowercase(Trim(Command));
  if (Length(Text) > 0) and (Text[1] = '"') then Delete(Text, 1, 1);
  Result := Pos(Lowercase(ExpandConstant('{app}\')), Text) = 1;
end;

{ The app folders that the portable exe unpacked here (app-<version> with its marker), and its unpacking leftovers. }
procedure RemoveUnpackedCopies;
var
  Root: String;
  Found: TFindRec;
  Unpacking: Boolean;
begin
  Root := ExpandConstant('{app}');
  { The portable exe holds this mutex while it unpacks (Launcher\Program.cs): its .unpack folder
    is then work in progress, not a leftover. }
  Unpacking := CheckForMutexes('Local\app.megaglass.launcher');
  if not FindFirst(Root + '\*', Found) then Exit;
  try
    repeat
      if ((Found.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0)
        and (((Pos('app-', Lowercase(Found.Name)) = 1) and FileExists(Root + '\' + Found.Name + '\.megaglass-payload'))
          or ((Pos('.unpack-', Found.Name) = 1) and not Unpacking)) then
        DelTree(Root + '\' + Found.Name, True, True, True);
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

{ MegaGlass as a browser in Default apps (BrowserRouter.Register), while it is the one of this folder. }
procedure RemoveBrowserRegistration;
var
  Command: String;
begin
  if not RegQueryStringValue(HKCU, BrowserClient + '\shell\open\command', '', Command) or not IsOwnCommand(Command) then Exit;
  RegDeleteKeyIncludingSubkeys(HKCU, BrowserClient);
  RegDeleteKeyIncludingSubkeys(HKCU, BrowserClass);
  RegDeleteValue(HKCU, RegisteredApps, 'MegaGlass');
end;

{ mega:// links (App.RegisterLinkSchemes): the Windows App SDK registers each exe path as App.<hash>.
  Software\Classes\mega stays: other MEGA apps use it too. }
procedure RemoveLinkRegistrations;
var
  Apps: TArrayOfString;
  Command: String;
  I: Integer;
begin
  if not RegGetSubkeyNames(HKCU, RuntimeApps, Apps) then Exit;
  for I := 0 to GetArrayLength(Apps) - 1 do
    if RegQueryStringValue(HKCU, 'Software\Classes\' + Apps[I] + '.Protocol\shell\open\command', '', Command) and IsOwnCommand(Command) then
    begin
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\' + Apps[I] + '.Protocol');
      RegDeleteKeyIncludingSubkeys(HKCU, RuntimeApps + '\' + Apps[I]);
      RegDeleteValue(HKCU, RegisteredApps, Apps[I]);
    end;
end;

{ "Start MegaGlass when I sign in" (StartupRegistration), while it starts a MegaGlass of this folder:
  the Run value and the mark that Task Manager adds when it turns the start off. }
procedure RemoveStartAtLogin;
var
  Command: String;
begin
  if not RegQueryStringValue(HKCU, RunKey, 'MegaGlass', Command) or not IsOwnCommand(Command) then Exit;
  RegDeleteValue(HKCU, RunKey, 'MegaGlass');
  RegDeleteValue(HKCU, ApprovedKey, 'MegaGlass');
end;

{ The session token and the Bypass API keys (CredentialStore): generic credentials app.megaglass.<service>/<account>.
  cmdkey lists them as "LegacyGeneric:target=<name>" in every language. }
procedure RemoveCredentials;
var
  Listing, Name: String;
  Lines: TArrayOfString;
  I, At, Code: Integer;
begin
  { The private folder of the uninstaller (a new random name), not a fixed name in %TEMP%. }
  Listing := ExpandConstant('{tmp}\megaglass-credentials.txt');
  if Exec(ExpandConstant('{cmd}'), '/c cmdkey /list > "' + Listing + '"', '', SW_HIDE, ewWaitUntilTerminated, Code)
    and LoadStringsFromFile(Listing, Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do
    begin
      At := Pos('target=app.megaglass.', Lines[I]);
      if At = 0 then Continue;
      Name := Trim(Copy(Lines[I], At + Length('target='), MaxInt));
      Exec(ExpandConstant('{sys}\cmdkey.exe'), '/delete:' + Name, '', SW_HIDE, ewWaitUntilTerminated, Code);
    end;
  DeleteFile(Listing);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  { The installed app takes the place of a copy that the portable exe unpacked; that exe unpacks again if it runs. }
  if CurStep = ssInstall then RemoveUnpackedCopies;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep <> usUninstall then Exit;
  RemoveBrowserRegistration;
  RemoveLinkRegistrations;
  RemoveStartAtLogin;
  RemoveUnpackedCopies;
  if SuppressibleMsgBox('Also delete your MegaGlass data on this PC: the saved login, the settings, the caches, '
      + 'and the state of transfers and syncs?' + #13#10#13#10
      + 'This does not end your session on the MEGA server. To end it, log out in MegaGlass before you '
      + 'uninstall, or close the session in MEGA on the web.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES then
  begin
    DelTree(ExpandConstant('{localappdata}\MegaGlass'), True, True, True);
    RemoveCredentials;
  end;
end;
