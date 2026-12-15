#if Ver < EncodeVer(6,7,0)
  #error Inno Setup 6.7 or later is required.
#endif

[Setup]
AppId=CRS.Desktop.Windows
AppName=小财牛
AppVersion={#DesktopVersion}
AppPublisher=CRSTool
DefaultDirName={localappdata}\CRSTool\DesktopVersions
CreateAppDir=no
DisableDirPage=yes
Uninstallable=no
PrivilegesRequired=lowest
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
Source: "Install-DesktopPackage.ps1"; Flags: dontcopy
Source: "Verify-DownloadedDesktopUpdate.ps1"; Flags: dontcopy

[Messages]
FinishedHeadingLabel=小财牛安装完成
FinishedLabel=请从 Windows 开始菜单打开「小财牛 (CRSTool)」。

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Args: String;
  ExitCode, I: Integer;
  Output: TExecOutput;
begin
  ExtractTemporaryFile('Desktop.zip');
  ExtractTemporaryFile('Install-DesktopPackage.ps1');
  ExtractTemporaryFile('Verify-DownloadedDesktopUpdate.ps1');
  Args := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ExpandConstant('{tmp}\Install-DesktopPackage.ps1') + '" -Archive "' +
    ExpandConstant('{tmp}\Desktop.zip') + '" -Sha256 {#DesktopArchiveHash} -Version {#DesktopVersion}';
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
      Args, ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, ExitCode, Output) then
    Result := '无法启动安装程序。'
  else if (ExitCode <> 0) or Output.Error then
  begin
    Result := '小财牛安装失败。请检查 .NET 10 Desktop Runtime（x64）和当前账户的目录权限。';
    for I := 0 to GetArrayLength(Output.StdErr) - 1 do
      Log(Output.StdErr[I]);
  end;
end;
