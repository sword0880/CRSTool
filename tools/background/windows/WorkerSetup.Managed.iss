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

procedure InitializeWizard();
begin
  InitializeDeploymentProgress('CRS Worker', '{#WorkerVersion}');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  BeginDeploymentProgress();
  try
    try
      ShowDeploymentPreparation('正在提取安装管理器（1/2）…');
      ExtractTemporaryFiles('{tmp}\manager\*');
      ShowDeploymentPreparation('正在提取 Worker 发行文件（2/2）…');
      ExtractTemporaryFiles('{tmp}\worker\*');
      ShowDeploymentPreparation('正在启动安装管理器…');
      if ExecAndLogOutput(ExpandConstant('{tmp}\manager\CRS.Installer.Windows.exe'),
        'deploy ' + AddQuotes(ExpandConstant('{tmp}\worker')) + ' --manifest-sha256 {#WorkerManifestHash} --register-manager true --progress-v1',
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
