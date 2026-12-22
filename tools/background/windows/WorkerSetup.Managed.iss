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
SolidCompression=yes
OutputDir={#SetupOutput}
OutputBaseFilename=CRS-Worker-Setup-x64

[Files]
Source: "{#ManagerPayload}\*"; DestDir: "{tmp}\manager"; Flags: dontcopy recursesubdirs
Source: "{#WorkerPayload}\*"; DestDir: "{tmp}\worker"; Flags: dontcopy recursesubdirs

[Messages]
WelcomeLabel1=CRS Worker 安装向导
WelcomeLabel2=安装向导会启动 CRS 安装管理器。
FinishedHeadingLabel=CRS Worker 部署完成
FinishedLabel=Windows 服务已运行，Worker 健康检查已通过。

[Code]
#include "..\..\installer\InstallationProgress.iss"

var
  RepairModePage: TInputOptionWizardPage;
  RepairVersionPage: TInputQueryWizardPage;

function NeedsOriginalVersion(): Boolean;
begin
  Result := (not DirExists(ExpandConstant('{autopf}\CRS\Background'))) and
    FileExists(ExpandConstant('{commonappdata}\CRS\Background\scheduler-config.db')) and
    (not FileExists(ExpandConstant('{commonappdata}\CRS\Background\maintenance\installation.json'))) and
    (not FileExists(ExpandConstant('{commonappdata}\CRS\Background\maintenance\upgrade.json')));
end;

function ValidOriginalVersion(const Value: String): Boolean;
var
  I, Dots, Digits: Integer;
begin
  Result := False;
  Dots := 0;
  Digits := 0;
  for I := 1 to Length(Value) do
    if Value[I] = '.' then
    begin
      if Digits = 0 then Exit;
      Dots := Dots + 1;
      Digits := 0;
    end
    else if (Value[I] >= '0') and (Value[I] <= '9') then
      Digits := Digits + 1
    else Exit;
  Result := (Dots = 2) and (Digits > 0) and (Length(Value) <= 32);
end;

procedure InitializeWizard();
begin
  InitializeDeploymentProgress('CRS Worker', '{#WorkerVersion}');
  RepairModePage := CreateInputOptionPage(wpWelcome, '恢复 Worker 安装',
    '检测到原有数据仍在，但程序和安装记录缺失',
    '请选择恢复方式。两种方式都会保留原有数据。', True, False);
  RepairModePage.Add('原版本发行包仍可使用：先恢复原版本，再升级');
  RepairModePage.Add('原版本发行包已删除：使用新版安装包备份并验证数据后恢复');
  RepairModePage.SelectedValueIndex := 0;
  if ExpandConstant('{param:RepairFromVersion|}') = 'recover' then RepairModePage.SelectedValueIndex := 1;
  RepairVersionPage := CreateInputQueryPage(RepairModePage.ID, '确认原 Worker 版本',
    '请输入删除程序目录前的版本号', '安装器将下载并验证对应的原版本发行包。');
  RepairVersionPage.Add('原版本号（例如 2.0.9）：', False);
  RepairVersionPage.Values[0] := ExpandConstant('{param:RepairFromVersion|}');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // Unattended setup uses only explicit command-line recovery parameters.
  Result := ((PageID = RepairModePage.ID) and (WizardSilent() or not NeedsOriginalVersion())) or
    ((PageID = RepairVersionPage.ID) and (WizardSilent() or not NeedsOriginalVersion() or (RepairModePage.SelectedValueIndex = 1)));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if WizardSilent() then Exit;
  if (CurPageID = RepairModePage.ID) and (RepairModePage.SelectedValueIndex = 1) then
  begin
    Result := MsgBox('确认原发行包不可用？将备份数据并验证新版程序能否打开数据副本，验证成功才恢复运行。', mbConfirmation, MB_YESNO) = IDYES;
  end
  else if (CurPageID = RepairVersionPage.ID) and not ValidOriginalVersion(Trim(RepairVersionPage.Values[0])) then
  begin
    MsgBox('请输入准确的原 Worker 版本，例如 2.0.9。', mbError, MB_OK);
    Result := False;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  RepairOption, OriginalVersion: String;
begin
  RepairOption := '';
  if NeedsOriginalVersion() then
  begin
    OriginalVersion := Trim(RepairVersionPage.Values[0]);
    if RepairModePage.SelectedValueIndex = 1 then
      RepairOption := ' --recover-retained-data true'
    else if not ValidOriginalVersion(OriginalVersion) then
    begin
      Result := '缺少原 Worker 版本，原有数据未被修改。请确认删除程序目录前的版本后重新安装。';
      Log('Worker recovery refused: explicit original version or recovery consent is required.');
      Exit;
    end
    else
      RepairOption := ' --repair-from-version ' + AddQuotes(OriginalVersion);
  end;
  BeginDeploymentProgress();
  try
    try
      ShowDeploymentPreparation('正在提取安装管理器（1/2）…');
      ExtractTemporaryFiles('{tmp}\manager\*');
      ShowDeploymentPreparation('正在提取 Worker 发行文件（2/2）…');
      ExtractTemporaryFiles('{tmp}\worker\*');
      ShowDeploymentPreparation('正在启动安装管理器…');
      if ExecAndLogOutput(ExpandConstant('{tmp}\manager\CRS.Installer.Windows.exe'),
        'deploy ' + AddQuotes(ExpandConstant('{tmp}\worker')) + ' --manifest-sha256 {#WorkerManifestHash} --register-manager true' + RepairOption + ' --progress-v1',
        ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code, @ReceiveDeploymentProgress) then
      begin
        Log(Format('CRS Worker deployment exited with code %d.', [Code]));
        if Code = 0 then Result := '' else Result := DeploymentFailure('CRS Worker') + #13#10 + '退出代码：' + IntToStr(Code);
      end
      else
      begin
        Log(Format('Unable to start CRS Worker installer manager (error %d).', [Code]));
        Result := DeploymentFailure('CRS Worker');
      end;
    except
      Log(GetExceptionMessage);
      Result := DeploymentFailure('CRS Worker');
    end;
  finally
    DeploymentPage.Hide();
  end;
end;
