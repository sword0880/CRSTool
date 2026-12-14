#if Ver < EncodeVer(6,7,0)
  #error Inno Setup 6.7 or later is required.
#endif

[Setup]
AppId=CRS.Worker.Windows
AppName=CRS Worker
AppVersion={#WorkerVersion}
AppPublisher=CRSTool
DefaultDirName={autopf}\CRS\Background
CreateAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=no
Uninstallable=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
CloseApplications=no
RestartApplications=no
SetupLogging=yes
RedirectionGuard=yes
WizardStyle=modern
Compression=lzma2
SolidCompression=no
OutputDir={#SetupOutput}
OutputBaseFilename=CRS-Worker-Setup-x64

[Files]
Source: "{#WorkerPayload}\*"; Flags: dontcopy nocompression

[Messages]
WelcomeLabel1=CRS Worker 安装向导
WelcomeLabel2=向导会检查系统依赖，并根据当前服务状态执行首次安装或升级。
FinishedHeadingLabel=CRS Worker 部署完成
FinishedLabel=Windows 服务已运行，Worker 健康检查已通过。

[Code]
var
  Progress: TOutputMarqueeProgressWizardPage;

function GetDriveType(const RootPath: String): Cardinal;
  external 'GetDriveTypeW@kernel32.dll stdcall';

procedure InitializeWizard();
begin
  Progress := CreateOutputMarqueeProgressPage('正在部署 CRS Worker', '请等待部署完成。');
end;

function RuntimeAvailable(const DotnetPath: String): Boolean;
var
  Code, I: Integer;
  Output: TExecOutput;
begin
  Result := False;
  if not FileExists(DotnetPath) then
    Exit;
  if not ExecAndCaptureOutput(DotnetPath, '--list-runtimes', ExpandConstant('{sys}'),
    SW_HIDE, ewWaitUntilTerminated, Code, Output) then
    Exit;
  if (Code <> 0) or Output.Error then
    Exit;
  for I := 0 to GetArrayLength(Output.StdOut) - 1 do
    if Pos('Microsoft.NETCore.App 10.', Output.StdOut[I]) = 1 then
    begin
      Result := True;
      Exit;
    end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  PowerShellPath, Stage, Arguments: String;
  PowerShellVersion: Int64;
  Code: Integer;
begin
  PowerShellPath := ExpandConstant('{autopf}\PowerShell\7\pwsh.exe');
  if not GetPackedVersion(PowerShellPath, PowerShellVersion) then
  begin
    Result := '请先安装系统级 PowerShell 7.4 或更新的 Windows x64 版本，然后重试。';
    Exit;
  end;
  if ComparePackedVersion(PowerShellVersion, PackVersionComponents(7, 4, 0, 0)) < 0 then
  begin
    Result := '请先将系统级 PowerShell 更新到 7.4 或更高版本，然后重试。';
    Exit;
  end;
  if not RuntimeAvailable(ExpandConstant('{autopf}\dotnet\dotnet.exe')) then
  begin
    Result := '请先安装系统级 .NET 10 x64 运行时，然后重试。';
    Exit;
  end;

  Stage := ExpandConstant('{tmp}');
  if GetDriveType(AddBackslash(ExtractFileDrive(Stage))) <> 3 then
  begin
    Result := '安装需要位于本机磁盘的 Windows 临时目录。';
    Exit;
  end;

  Result := '部署失败。请将以下安装日志交给管理员。' + #13#10 + ExpandConstant('{log}');
  Progress.SetText('正在校验部署包、安装或升级服务。', '升级时可能需要等待数据快照和服务健康检查。');
  Progress.Show();
  try
    Progress.Animate();
    try
      ExtractTemporaryFiles('*');
      Arguments := '-NoLogo -NoProfile -NonInteractive -File ' +
        AddQuotes(Stage + '\Deploy-WorkerWindows.ps1') + ' -Version {#WorkerVersion}' +
        ' -ArchivePath ' + AddQuotes(Stage + '\Worker.zip') + ' -ArchiveSha256 {#WorkerArchiveHash}';
      if ExecAndLogOutput(PowerShellPath, Arguments, ExpandConstant('{sys}'),
        SW_HIDE, ewWaitUntilTerminated, Code, nil) then
      begin
        if Code = 0 then
          Result := ''
        else
          Log(Format('CRS Worker deployment exited with code %d.', [Code]));
      end
      else
        Log(Format('Unable to start CRS Worker deployment (error %d).', [Code]));
    except
      Log(GetExceptionMessage);
    end;
  finally
    Progress.Hide();
  end;
end;
