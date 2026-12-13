; Inno Setup 6 script for Write Watch
#define MyAppName "Write Watch"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Umbra"
#define MyAppExeName "WriteWatch.exe"
; The task that runs the sensor as SYSTEM from startup. The guide and setup guide name it.
#define SensorTask MyAppName + " Sensor"

[Setup]
; Keep this AppId fixed: upgrades find and replace the installed copy by it.
AppId={{4F7C2A61-3B9E-4D58-9E2A-6C1B8D7F0A35}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
; Always install to Program Files: only administrators can change files there, which matters because the sensor
; runs this exe with administrator rights.
UsePreviousAppDir=no
DisableDirPage=yes
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
; The running app holds this lock (Program.MutexBaseName); setup asks to close it first.
AppMutex=Local\WriteWatchSingleInstanceMutex
OutputDir=..\..\dist
OutputBaseFilename=WriteWatchSetup
SetupIconFile=..\WriteWatch\Assets\writewatch.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
AppCopyright=Copyright (c) 2026 Umbra (Umbra13-ai)
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dynamic

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "sensor"; Description: "Measure exact disk writes (adds a task that runs the Write Watch sensor as SYSTEM from startup; see Setup.md)"; GroupDescription: "Measuring:"
Name: "autostart"; Description: "Start {#MyAppName} in the tray when I sign in to Windows"; GroupDescription: "Startup:"
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "..\..\dist\publish\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\dist\publish\amd64\KernelTraceControl.dll"; DestDir: "{app}\amd64"; Flags: ignoreversion
Source: "..\..\dist\publish\amd64\msdia140.dll"; DestDir: "{app}\amd64"; Flags: ignoreversion
Source: "..\..\dist\publish\LICENSE.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\dist\publish\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\..\docs\GUIDE.md"; DestDir: "{app}"; DestName: "Guide.md"; Flags: ignoreversion
Source: "..\..\docs\SETUP.md"; DestDir: "{app}"; DestName: "Setup.md"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Same value name as SettingsPage.RunValue, so the app's "Start in the tray when I sign in" switch finds it.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Open {#MyAppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/End /TN ""{#SensorTask}"""; Flags: runhidden; RunOnceId: "EndSensor"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""{#SensorTask}"" /F"; Flags: runhidden; RunOnceId: "DeleteSensor"

[Code]
function Schtasks(const Params: String): Integer;
var
  Code: Integer;
begin
  if not Exec(ExpandConstant('{sys}\schtasks.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Code := -1;
  Result := Code;
end;

function SensorTaskExists(): Boolean;
begin
  Result := Schtasks('/Query /TN "{#SensorTask}"') = 0;
end;

function XmlEscape(const S: String): String;
begin
  Result := S;
  StringChangeEx(Result, '&', '&amp;', True);
  StringChangeEx(Result, '<', '&lt;', True);
  StringChangeEx(Result, '>', '&gt;', True);
  StringChangeEx(Result, '"', '&quot;', True);
end;

{ The task: from startup, run "WriteWatch.exe --sensor" as SYSTEM (so no signed-in user's environment reaches it),
  with no time limit, restarting it up to 3 times if it stops with an error. }
function SensorTaskXml(): String;
begin
  { No <?xml ... encoding="UTF-8"?> line: Task Scheduler reads the file into UTF-16 text first, and a UTF-8
    declaration then fails with "unable to switch the encoding". The file's UTF-8 byte order mark is enough. }
  Result :=
    '<Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">' + #13#10 +
    '  <RegistrationInfo><Author>Write Watch</Author><Description>Write Watch sensor: measures how much each program writes to the disks (kernel disk events). Writes no files; answers only signed-in users on this PC, read-only.</Description></RegistrationInfo>' + #13#10 +
    '  <Triggers><BootTrigger><Enabled>true</Enabled></BootTrigger></Triggers>' + #13#10 +
    '  <Principals><Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>' + #13#10 +
    '  <Settings>' + #13#10 +
    '    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>' + #13#10 +
    '    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>' + #13#10 +
    '    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>' + #13#10 +
    '    <AllowHardTerminate>true</AllowHardTerminate>' + #13#10 +
    '    <StartWhenAvailable>false</StartWhenAvailable>' + #13#10 +
    '    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>' + #13#10 +
    '    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>' + #13#10 +
    '    <AllowStartOnDemand>true</AllowStartOnDemand>' + #13#10 +
    '    <Enabled>true</Enabled>' + #13#10 +
    '    <Hidden>false</Hidden>' + #13#10 +
    '    <RunOnlyIfIdle>false</RunOnlyIfIdle>' + #13#10 +
    '    <WakeToRun>false</WakeToRun>' + #13#10 +
    '    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>' + #13#10 +
    '    <Priority>7</Priority>' + #13#10 +
    '    <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>' + #13#10 +
    '  </Settings>' + #13#10 +
    '  <Actions Context="Author"><Exec><Command>"' + XmlEscape(ExpandConstant('{app}\{#MyAppExeName}')) + '"</Command><Arguments>--sensor</Arguments></Exec></Actions>' + #13#10 +
    '</Task>' + #13#10;
end;

{ Registers the sensor task through the Task Scheduler interface, which takes the XML as text. (schtasks /XML
  reads a file and is fussy about its encoding; an earlier build failed that way on a real install.)
  6 = TASK_CREATE_OR_UPDATE, 5 = TASK_LOGON_SERVICE_ACCOUNT. User and password are '': the task XML already names
  SYSTEM (S-1-5-18). From Pascal Script, passing 'SYSTEM' or a Null password fails with an empty error message
  (checked on a real elevated setup). On failure, Error holds Windows' message. }
function RegisterSensorTask(var Error: String): Boolean;
var
  Service, Folder: Variant;
begin
  Result := False;
  Error := '';
  try
    Service := CreateOleObject('Schedule.Service');
    Service.Connect();
    Folder := Service.GetFolder('\');
    Folder.RegisterTask('{#SensorTask}', SensorTaskXml(), 6, '', '', 5);
    Result := True;
  except
    Error := GetExceptionMessage();
  end;
end;

{ The sensor runs the installed exe, so stop it before files are replaced. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if CompareText(ExpandConstant('{app}'), ExpandConstant('{autopf}\{#MyAppName}')) <> 0 then
  begin
    Result := 'Install {#MyAppName} in its default Program Files folder.';
    Exit;
  end;
  if SensorTaskExists() then
    Schtasks('/End /TN "{#SensorTask}"');
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Error: String;
begin
  if CurStep <> ssPostInstall then
    Exit;
  if WizardIsTaskSelected('sensor') then
  begin
    if RegisterSensorTask(Error) then
      { Start it now too, so exact measuring begins without signing out. }
      Schtasks('/Run /TN "{#SensorTask}"')
    else
      MsgBox('Setup could not create the "{#SensorTask}" task, so Write Watch will use the approximate measurement. ' +
             'Run setup again to retry; Setup.md explains the task.' + #13#10#13#10 + 'Windows said: ' + Error, mbError, MB_OK);
  end
  else if SensorTaskExists() then
  begin
    { Installed again without the sensor: remove the task left from before. }
    Schtasks('/End /TN "{#SensorTask}"');
    Schtasks('/Delete /TN "{#SensorTask}" /F');
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  { The app's own "Start in the tray" switch writes the same Run value; remove it either way. }
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#MyAppName}');
end;
