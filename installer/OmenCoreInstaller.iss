#define MyAppName "OmenCore"
#ifndef MyAppVersion
  #define MyAppVersion "5.0.6"
#endif
#ifndef MyPublishDir
  #define MyPublishDir "..\\publish\\win-x64"
#endif
#define MyAppPublisher "OmenCore Project"
#define MyAppExeName "OmenCore.exe"

[Setup]
AppId={{6F5B6F3F-8FAF-4FC8-A5E0-4E2C0E8F2E2B}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL="https://github.com/theantipopau/OmenCore"
AppSupportURL="https://github.com/theantipopau/OmenCore/issues"
AppUpdatesURL="https://github.com/theantipopau/OmenCore/releases"
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
SetupIconFile=..\src\OmenCoreApp\Assets\OmenCore.ico
; Branding images
WizardImageFile=wizard-large.bmp
WizardSmallImageFile=wizard-small.bmp
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=..\\artifacts
OutputBaseFilename=OmenCoreSetup-{#MyAppVersion}
PrivilegesRequired=admin
WizardStyle=modern
ArchitecturesInstallIn64BitMode=x64compatible
; Modern look
DisableWelcomePage=no
LicenseFile=
InfoBeforeFile=
InfoAfterFile=

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startmenu"; Description: "Create Start Menu shortcut"; GroupDescription: "{cm:AdditionalIcons}"
Name: "installpawnio"; Description: "Install PawnIO Driver (Recommended - Secure Boot compatible; enables MSR/EC access)"; GroupDescription: "Hardware Drivers:"
Name: "autostart"; Description: "Start OmenCore with Windows"; GroupDescription: "Startup Options:"; Flags: unchecked
Name: "fanwatchdog"; Description: "Hand the fans back to the BIOS if OmenCore is killed or crashes (checks every 5 minutes)"; GroupDescription: "Startup Options:"

[Files]
; Self-contained app with embedded .NET runtime - no separate .NET installation needed
Source: "{#MyPublishDir}\\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; PawnIO installer (optional)
Source: "PawnIO_setup.exe"; DestDir: "{tmp}"; Flags: ignoreversion deleteafterinstall; Tasks: installpawnio
; Default config
Source: "..\\config\\default_config.json"; DestDir: "{app}\\config"; Flags: ignoreversion onlyifdoesntexist

[Icons]
Name: "{autoprograms}\\{#MyAppName}"; Filename: "{app}\\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\\{#MyAppName}"; Filename: "{app}\\{#MyAppExeName}"; Tasks: desktopicon; WorkingDir: "{app}"
; NOTE: Startup is now handled via Task Scheduler in the app itself (Settings > Start with Windows)
; This avoids double-startup issues and ensures elevated privileges for hardware access

[Run]
; Install PawnIO driver if bundled (PawnIO requires an explicit operation verb plus dash-style silent flag)
Filename: "{tmp}\PawnIO_setup.exe"; Parameters: "-install -silent"; StatusMsg: "Installing PawnIO driver (Secure Boot compatible)..."; Flags: waituntilterminated runhidden; Tasks: installpawnio; Check: not IsPawnIOInstalled
; Create scheduled task for autostart if user selected it (runs with elevated privileges)
Filename: "schtasks"; Parameters: "/create /tn ""OmenCore"" /tr ""\""{app}\\{#MyAppExeName}\"" --minimized"" /sc onlogon /rl highest /f"; Flags: runhidden; Tasks: autostart
; Roadmap I.3 watchdog: silent unless the last session died without a clean exit, then hands the fans back once
Filename: "schtasks"; Parameters: "/create /tn ""OmenCore Fan Watchdog"" /tr ""\""{app}\\{#MyAppExeName}\"" --watchdog"" /sc minute /mo 5 /rl highest /f"; Flags: runhidden; Tasks: fanwatchdog
; Launch OmenCore with elevation (shellexec verb=runas)
Filename: "{app}\\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent shellexec runascurrentuser; Verb: runas
; In-app updater runs the installer silently and passes /RELAUNCH=1 so the new version opens again (skipifsilent above would otherwise leave the app closed)
Filename: "{app}\{#MyAppExeName}"; Flags: nowait shellexec runascurrentuser; Verb: runas; Check: ShouldRelaunchAfterUpdate

[UninstallRun]
; Stop OmenCore and HardwareWorker if running
Filename: "taskkill"; Parameters: "/F /IM OmenCore.exe"; Flags: runhidden waituntilterminated; RunOnceId: "StopOmenCore"
Filename: "taskkill"; Parameters: "/F /IM OmenCore.HardwareWorker.exe"; Flags: runhidden waituntilterminated; RunOnceId: "StopHardwareWorker"
; Hand the fans back to the BIOS. The force-kill above skips OmenCore's OnExit, which is where
; FanService.Dispose resets the EC and clears the firmware Max flag. Firmware Max is a register,
; not process state: without this the fans stay pinned after OmenCore is uninstalled. Runs
; headless (no window, exit code only) and before the files are removed below.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--restore-fans"; Flags: runhidden waituntilterminated; RunOnceId: "RestoreFanControl"
; Remove scheduled task for autostart
Filename: "schtasks"; Parameters: "/delete /tn ""OmenCore"" /f"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveOmenCoreTask"
Filename: "schtasks"; Parameters: "/delete /tn ""OmenCore Fan Watchdog"" /f"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveWatchdogTask"

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Code]
function ShouldRelaunchAfterUpdate: Boolean;
begin
  Result := WizardSilent and (ExpandConstant('{param:RELAUNCH|0}') = '1');
end;

function IsPawnIOInstalled: Boolean;
var
  InstallPath: String;
begin
  Result := RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO', 'InstallLocation', InstallPath);
  if not Result then
    Result := DirExists(ExpandConstant('{pf}\\PawnIO'));
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = wpSelectTasks then
  begin
    if IsPawnIOInstalled then
    begin
      // PawnIO already installed, uncheck the task
      WizardForm.TasksList.Checked[2] := False;
    end;
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
end;

// Fan writes are blocked on desktops, but 5.0.0 to 5.0.4 ignored that in --restore-fans and wrote a laptop
// fan level (OMEN 45L, 8A96). An upgrade runs that OLD exe, so the check has to be here as well as in the
// app. Same registry values and rule as DesktopFanWriteGuard.cs.
function IsDesktopPC: Boolean;
var
  Model: String;
  Enclosure: Cardinal;
begin
  Result := False;
  if RegQueryDWordValue(HKLM, 'HARDWARE\DESCRIPTION\System\BIOS', 'EnclosureType', Enclosure) then
  begin
    Enclosure := Enclosure and $7F;
    Result := (Enclosure = 3) or (Enclosure = 6) or (Enclosure = 7) or (Enclosure = 13);
  end;
  if not Result and RegQueryStringValue(HKLM, 'HARDWARE\DESCRIPTION\System\BIOS', 'SystemProductName', Model) then
  begin
    Model := ' ' + Uppercase(Model) + ' ';
    Result := (Pos(' DESKTOP ', Model) > 0) or (Pos(' OBELISK ', Model) > 0) or (Pos(' 25L ', Model) > 0) or
      (Pos(' 30L ', Model) > 0) or (Pos(' 35L ', Model) > 0) or (Pos(' 40L ', Model) > 0) or (Pos(' 45L ', Model) > 0);
  end;
end;

// Hands fan control back to the BIOS without starting the UI. OmenCore.exe --restore-fans logs in,
// clears the firmware Max flag and restores the Default thermal mode, then exits with 0 (restored)
// or 1 (nothing to restore). Used after a force-kill, which is the only way past a running GUI.
//
// Only an exe from 5.0.0 on knows --restore-fans. On an upgrade, {app} still holds the OLD exe: a 4.x
// build ignores the flag and opens its full window, and the wait below never returns, so the upgrade
// hangs with the old version on screen (5.0.0 regression). Hence the version gate.
procedure RestoreFanControl;
var
  ResultCode: Integer;
  ExePath: String;
  VersionMS, VersionLS: Cardinal;
begin
  if IsDesktopPC then
  begin
    Log('Fan hand-back skipped: desktop PC');
    Exit;
  end;

  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  if not FileExists(ExePath) then
  begin
    Log('Fan hand-back skipped: ' + ExePath + ' not found');
    Exit;
  end;

  if not GetVersionNumbers(ExePath, VersionMS, VersionLS) or (VersionMS < $00050000) then
  begin
    Log('Fan hand-back skipped: installed OmenCore.exe predates 5.0.0 and has no --restore-fans');
    Exit;
  end;

  if not Exec(ExePath, '--restore-fans', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Log('Fan hand-back could not start OmenCore.exe')
  else
    Log('Fan hand-back exit code: ' + IntToStr(ResultCode));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  NeedsRestart := False;
  
  // Stop OmenCore if running to prevent file locks
  Exec('taskkill', '/F /IM OmenCore.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill', '/F /IM OmenCore.HardwareWorker.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  
  // Small delay to ensure processes are fully terminated
  Sleep(500);

  // An upgrade kills the same way an uninstall does, so it leaves the same firmware Max flag
  // behind: hand the fans back before the new files land on top of the old ones.
  RestoreFanControl;
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
end;

[Messages]
WelcomeLabel2=This will install [name/ver] on your computer.%n%nOmenCore is a premium control suite for HP OMEN and Victus systems.%n%nKey capabilities:%n- Advanced fan control with custom curve editor%n- Real-time CPU/GPU monitoring with health recovery%n- Performance and power profiles%n- Keyboard/RGB controls%n- Game-aware automation profiles%n%nClick Next to continue.
