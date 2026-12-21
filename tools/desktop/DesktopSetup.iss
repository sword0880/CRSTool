#if Ver < EncodeVer(6,7,0)
  #error Inno Setup 6.7 or later is required.
#endif
#define DesktopInstallRoot "{autopf}\CRS\Desktop"

[Setup]
AppId=CRS.Desktop.Windows
AppName=小财牛
AppVersion={#DesktopVersion}
AppPublisher=CRSTool
DefaultDirName={#DesktopInstallRoot}
UsePreviousAppDir=no
CreateAppDir=no
DisableDirPage=yes
Uninstallable=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
CloseApplications=no
WizardStyle=modern
SetupLogging=yes
RedirectionGuard=yes
OutputDir={#SetupOutput}
OutputBaseFilename=CRS-Desktop-Setup-x64

[Files]
Source: "{#DesktopArchive}"; DestName: "Desktop.zip"; Flags: dontcopy nocompression
Source: "{#DesktopInstallerExecutable}"; DestName: "CRS.Desktop.Installer.exe"; Flags: dontcopy nocompression

[Run]
Filename: "{#DesktopInstallRoot}\{#DesktopVersion}\CRS.Desktop.Wpf.exe"; WorkingDir: "{#DesktopInstallRoot}\{#DesktopVersion}"; Description: "启动小财牛"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Messages]
FinishedHeadingLabel=小财牛安装完成
FinishedLabel=勾选下方选项即可启动小财牛。也可以从 Windows 开始菜单打开「小财牛 (CRSTool)」。

[Code]
#include "..\installer\InstallationProgress.iss"

procedure InitializeWizard();
begin
  InitializeDeploymentProgress('小财牛 Desktop', '{#DesktopVersion}');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Args, InstallRoot: String;
  ExitCode: Integer;
begin
  BeginDeploymentProgress();
  try
    try
      InstallRoot := ExpandConstant('{#DesktopInstallRoot}');
      ShowDeploymentPreparation('正在提取桌面发行包（1/2）…');
      ExtractTemporaryFile('Desktop.zip');
      ShowDeploymentPreparation('正在提取安装管理器（2/2）…');
      ExtractTemporaryFile('CRS.Desktop.Installer.exe');
      ShowDeploymentPreparation('正在启动安装管理器…');
      Args := 'desktop-install "' + ExpandConstant('{tmp}\Desktop.zip') +
        '" --archive-sha256 {#DesktopArchiveHash} --version {#DesktopVersion} --progress-v1';
      if not ExecAndLogOutput(ExpandConstant('{tmp}\CRS.Desktop.Installer.exe'),
          Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, ExitCode, @ReceiveDeploymentProgress) then
        Result := DeploymentFailure('小财牛')
      else if ExitCode <> 0 then
      begin
        Log(Format('CRS Desktop deployment exited with code %d.', [ExitCode]));
        Result := DeploymentFailure('小财牛') + #13#10 + '退出代码：' + IntToStr(ExitCode);
      end
      else if not FileExists(InstallRoot + '\{#DesktopVersion}\CRS.Desktop.Wpf.exe') then
        Result := '未在目标目录发现已安装的桌面程序。日志：' + ExpandConstant('{log}')
      else
      begin
        Result := '';
        Log('Desktop installed in ' + InstallRoot + '\{#DesktopVersion}');
      end;
    except
      Log(GetExceptionMessage);
      Result := DeploymentFailure('小财牛');
    end;
  finally
    DeploymentPage.Hide();
  end;
end;
