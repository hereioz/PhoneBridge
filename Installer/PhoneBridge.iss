; PhoneBridge installer (Inno Setup 6). Build it with Installer\build.ps1, which publishes the app first.
;
; Installs everything PhoneBridge uses, with one admin prompt:
;   - PhoneBridge itself (self-contained, so no .NET install is needed)
;   - PhoneBridge Camera, the virtual webcam (Windows 11 only)
;   - uxplay-windows for screen mirroring. It isn't bundled (it has no license that allows that):
;     setup downloads it from its official GitHub release and checks the file's SHA-256 first.
;   - a firewall rule so the iPhone can reach PhoneBridge on private (home) networks

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppName "PhoneBridge"
#define AppExe "PhoneBridge.exe"
#define CamDir "{commonpf64}\PhoneBridge Camera"
#define UxplayVersion "2.0.0.1736"
#define UxplayUrl "https://github.com/leapbtw/uxplay-windows/releases/download/2.0.0.1736/uxplaywindows-installer.msi"
#define UxplaySha256 "d499873a18403e7594ca5e780cc0833cfa58d6e3a794fa1d360f41be3eb78077"

[Setup]
AppId={{8F3D2A61-5C47-4B9E-A1D2-3E4F5A6B7C8D}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=hereioz
AppPublisherURL=https://github.com/hereioz/PhoneBridge
AppSupportURL=https://github.com/hereioz/PhoneBridge/issues
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
SetupIconFile=..\Assets\PhoneBridge.ico
UninstallDisplayIcon={app}\{#AppExe}
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=out
OutputBaseFilename=PhoneBridge-Setup-{#AppVersion}
; PhoneBridge is asked to quit in PrepareToInstall instead (it hides in the tray, so Restart Manager can't close it nicely).
CloseApplications=no
RestartIfNeededByRun=no

[Types]
Name: "full"; Description: "Everything (recommended)"
Name: "custom"; Description: "Choose what to install"; Flags: iscustom

[Components]
Name: "app"; Description: "PhoneBridge (files, text and clipboard, Shortcuts)"; Types: full custom; Flags: fixed
Name: "webcam"; Description: "iPhone webcam (PhoneBridge Camera)"; Types: full; Check: IsWindows11
Name: "mirror"; Description: "Screen mirroring (uxplay-windows {#UxplayVersion}, about 92 MB download)"; Types: full; Check: not UxplayInstalled

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked
Name: "startup"; Description: "Start PhoneBridge in the tray when Windows starts"

[Files]
Source: "out\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; The same DLL is also kept next to PhoneBridge.exe: the app compares the two to offer webcam updates.
Source: "out\app\PhoneBridgeCam.dll"; DestDir: "{#CamDir}"; Components: webcam; Flags: ignoreversion regserver restartreplace uninsrestartdelete

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon
Name: "{autostartup}\{#AppName}"; Filename: "{app}\{#AppExe}"; Parameters: "--background"; Tasks: startup

[Run]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#AppName}"""; Flags: runhidden; StatusMsg: "Allowing the iPhone to connect..."
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""{#AppName}"" dir=in action=allow program=""{app}\{#AppExe}"" profile=private,domain enable=yes"; Flags: runhidden
Filename: "{app}\{#AppExe}"; Description: "Open PhoneBridge"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -Command ""{code:QuitCommand}"""; Flags: runhidden; RunOnceId: "QuitApp"
Filename: "{sys}\net.exe"; Parameters: "stop FrameServer /y"; Flags: runhidden; RunOnceId: "StopFrameServer"
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""{#AppName}"""; Flags: runhidden; RunOnceId: "Firewall"

[UninstallDelete]
Type: files; Name: "{#CamDir}\PhoneBridgeCam.old-*.dll"
Type: dirifempty; Name: "{#CamDir}"

[Messages]
FinishedLabel=PhoneBridge is installed. Open it and scan the QR code with your iPhone camera to connect.

[Code]
var
  DownloadPage: TDownloadWizardPage;

function IsWindows11: Boolean;
var
  V: TWindowsVersion;
begin
  GetWindowsVersionEx(V);
  Result := V.Build >= 22000;
end;

function UxplayInstalled: Boolean;
begin
  Result := FileExists(ExpandConstant('{commonpf64}\uxplay-windows\uxplay-windows.exe'));
end;

{ Sets PhoneBridge's "quit" signal, the same one "PhoneBridge.exe --quit" uses, and waits for it to close.
  Works for any running copy, wherever it was installed. Force-closes it only if it doesn't respond. }
function QuitCommand(Param: String): String;
begin
  Result := '$e = $null; if ([Threading.EventWaitHandle]::TryOpenExisting(''PhoneBridge.Quit'', [ref]$e)) { $e.Set() | Out-Null }; ' +
    'Wait-Process PhoneBridge -Timeout 10 -ErrorAction SilentlyContinue; Stop-Process -Name PhoneBridge -Force -ErrorAction SilentlyContinue';
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 'Downloading uxplay-windows for screen mirroring...', nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = wpReady) and WizardIsComponentSelected('mirror') then
  begin
    DownloadPage.Clear;
    DownloadPage.Add('{#UxplayUrl}', 'uxplay-windows.msi', '{#UxplaySha256}');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
      except
        if DownloadPage.AbortedByUser then
          Result := False
        else
          Result := SuppressibleMsgBox('Couldn''t download uxplay-windows (needed for screen mirroring):' + #13#10 + GetExceptionMessage + #13#10#13#10 +
            'Continue without screen mirroring? You can install uxplay-windows yourself later.', mbError, MB_YESNO, IDYES) = IDYES;
        if Result then
          WizardSelectComponents('!mirror');
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

{ Before copying files: close PhoneBridge, and free the webcam DLL so it can be replaced.
  Windows' camera service (Frame Server) may still have it loaded; a loaded DLL can't be overwritten
  but can be renamed, so the old copy is moved aside (and deleted on the next update or uninstall). }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Dll, Old: String;
begin
  Result := '';
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), '-NoProfile -ExecutionPolicy Bypass -Command "' + QuitCommand('') + '"',
    '', SW_HIDE, ewWaitUntilTerminated, Code);
  if WizardIsComponentSelected('webcam') then
  begin
    Exec(ExpandConstant('{sys}\net.exe'), 'stop FrameServer /y', '', SW_HIDE, ewWaitUntilTerminated, Code);
    DelTree(ExpandConstant('{#CamDir}\PhoneBridgeCam.old-*.dll'), False, True, False);
    Dll := ExpandConstant('{#CamDir}\PhoneBridgeCam.dll');
    if FileExists(Dll) and not DeleteFile(Dll) then
    begin
      Old := ExpandConstant('{#CamDir}\PhoneBridgeCam.old-') + GetDateTimeString('yyyymmddhhnnsszzz', #0, #0) + '.dll';
      if not RenameFile(Dll, Old) then
        Result := 'The PhoneBridge Camera webcam is in use. Close apps using the camera (Zoom, Teams, Camera...) and try again.';
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if (CurStep = ssPostInstall) and WizardIsComponentSelected('mirror') then
  begin
    WizardForm.StatusLabel.Caption := 'Installing uxplay-windows for screen mirroring...';
    if not Exec(ExpandConstant('{sys}\msiexec.exe'), '/i "' + ExpandConstant('{tmp}\uxplay-windows.msi') + '" /qn /norestart',
      '', SW_HIDE, ewWaitUntilTerminated, Code) or ((Code <> 0) and (Code <> 3010)) then
      SuppressibleMsgBox('uxplay-windows (screen mirroring) didn''t install (code ' + IntToStr(Code) + '). Everything else is installed; ' +
        'you can install uxplay-windows yourself from github.com/leapbtw/uxplay-windows.', mbError, MB_OK, IDOK);
  end;
end;
