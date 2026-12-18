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
var
  Progress: TOutputMarqueeProgressWizardPage;

procedure InitializeWizard();
begin
  Progress := CreateOutputMarqueeProgressPage('正在部署 CRS Worker', '请等待部署完成。');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '部署失败。安装日志位于 ' + ExpandConstant('{log}');
  Progress.Show();
  try
    Progress.Animate();
    try
      ExtractTemporaryFiles('{tmp}\*');
      if ExecAndLogOutput(ExpandConstant('{tmp}\manager\CRS.Installer.Windows.exe'),
        'deploy ' + AddQuotes(ExpandConstant('{tmp}\worker')) + ' --manifest-sha256 {#WorkerManifestHash} --register-manager true',
        ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code, nil) then
      begin
        Log(Format('CRS Worker deployment exited with code %d.', [Code]));
        if Code = 0 then
          Result := '';
      end
      else
        Log(Format('Unable to start CRS Worker installer manager (error %d).', [Code]));
    except
      Log(GetExceptionMessage);
    end;
  finally
    Progress.Hide();
  end;
end;
