{ Shared CRS installer progress wizard; include only in [Code]. }
{ Inno Setup 6 uses a 32-bit setup process, even in 64-bit install mode. }
type
  TDeploymentSecurity = record
    Length, Descriptor, InheritHandle: LongWord;
  end;
  TDeploymentStartup = record
    Size, Reserved, Desktop, Title: LongWord;
    X, Y, XSize, YSize, XCount, YCount, Fill, Flags: LongWord;
    ShowWindow, Reserved2Size: Word;
    Reserved2, StdInput, StdOutput, StdError: LongWord;
  end;
  TDeploymentProcess = record
    ProcessHandle, ThreadHandle, ProcessId, ThreadId: LongWord;
  end;
  TDeploymentMessage = record
    Window, MessageId, WParam, LParam, Time: LongWord;
    X, Y: Integer;
    PrivateData: LongWord;
  end;

function DeploymentCreateFile(Name: String; Access, Share: LongWord;
  var Security: TDeploymentSecurity; Creation, Flags, Template: LongWord): LongWord;
  external 'CreateFileW@kernel32.dll stdcall';
function DeploymentCreateProcess(Application, CommandLine: String;
  ProcessSecurity, ThreadSecurity: LongWord; InheritHandles: Boolean;
  Flags, Environment: LongWord; WorkingDirectory: String;
  var Startup: TDeploymentStartup; var Process: TDeploymentProcess): Boolean;
  external 'CreateProcessW@kernel32.dll stdcall';
function DeploymentCloseHandle(Handle: LongWord): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function DeploymentWait(Handle, Milliseconds: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function DeploymentExitCode(Handle: LongWord; var Code: Integer): Boolean;
  external 'GetExitCodeProcess@kernel32.dll stdcall';
function DeploymentPeekMessage(var Msg: TDeploymentMessage; Window, First, Last, Remove: LongWord): Boolean;
  external 'PeekMessageW@user32.dll stdcall';
function DeploymentTranslateMessage(var Msg: TDeploymentMessage): Boolean;
  external 'TranslateMessage@user32.dll stdcall';
function DeploymentDispatchMessage(var Msg: TDeploymentMessage): LongWord;
  external 'DispatchMessageW@user32.dll stdcall';

var
  DeploymentPage: TOutputMarqueeProgressWizardPage;
  DeploymentHistory: TNewMemo;
  DeploymentStage: String;
  DeploymentLastLabel: String;
  DeploymentHistoryToggle: TNewCheckBox;
  DeploymentProduct: String;
  DeploymentCurrentVersion: String;
  DeploymentTargetVersion, DeploymentFileDetail, DeploymentLastSeconds: String;
  DeploymentStageStarted: Integer;
  DeploymentActive: Boolean;

function DeploymentStageLabel(const Stage: String): String;
begin
  Result := '';
  if Stage = 'Checking' then Result := '检查安装环境及事务状态'
  else if Stage = 'PausingCleanup' then Result := '暂停后台自动清理'
  else if Stage = 'WaitingForDirectoryActivation' then Result := '等待程序目录释放'
  else if Stage = 'WaitingForInstallationLock' then Result := '等待安装锁释放'
  else if Stage = 'CleaningOldVersions' then Result := '清理过期版本（保留可回滚版本）'
  else if Stage = 'VerifyingPayload' then Result := '检查已展开的程序文件'
  else if Stage = 'Verifying' then Result := '校验发行包完整性'
  else if Stage = 'StoppingService' then Result := '停止后台服务'
  else if Stage = 'BackingUp' then Result := '备份现有数据'
  else if Stage = 'Staging' then Result := '部署并校验程序文件'
  else if Stage = 'Activating' then Result := '切换至新版本'
  else if Stage = 'Registering' then
  begin
    if DeploymentProduct = 'CRS Worker' then Result := '注册后台服务' else Result := '更新开始菜单快捷方式';
  end
  else if Stage = 'StartingService' then Result := '启动后台服务'
  else if Stage = 'CheckingHealth' then
  begin
    if DeploymentProduct = 'CRS Worker' then Result := '启动或检查后台服务健康状态' else Result := '确认桌面程序和快捷方式';
  end
  else if Stage = 'Finalizing' then Result := '提交事务并完成安装'
  else if Stage = 'DownloadingRepairBaseline' then Result := '下载原版本以修复安装'
  else if Stage = 'RepairingInstallation' then Result := '修复不完整的安装（保留原有数据）'
  else if Stage = 'Recovering' then Result := '处理未完成的安装事务';
end;

procedure ToggleDeploymentHistory(Sender: TObject);
begin
  DeploymentHistory.Visible := DeploymentHistoryToggle.Checked;
end;

procedure InitializeDeploymentProgress(const Product, Version: String);
begin
  DeploymentProduct := Product;
  DeploymentTargetVersion := Version;
  DeploymentPage := CreateOutputMarqueeProgressPage('正在部署 ' + Product, '目标版本：' + Version);
  DeploymentHistoryToggle := TNewCheckBox.Create(DeploymentPage);
  DeploymentHistoryToggle.Parent := DeploymentPage.Surface;
  DeploymentHistoryToggle.Left := 0;
  DeploymentHistoryToggle.Top := DeploymentPage.ProgressBar.Top + DeploymentPage.ProgressBar.Height + ScaleY(10);
  DeploymentHistoryToggle.Width := DeploymentPage.SurfaceWidth;
  DeploymentHistoryToggle.Height := ScaleY(18);
  DeploymentHistoryToggle.Caption := '显示部署阶段记录';
  DeploymentHistoryToggle.Checked := True;
  DeploymentHistoryToggle.OnClick := @ToggleDeploymentHistory;
  DeploymentHistory := TNewMemo.Create(DeploymentPage);
  DeploymentHistory.Parent := DeploymentPage.Surface;
  DeploymentHistory.Left := 0;
  DeploymentHistory.Top := DeploymentHistoryToggle.Top + DeploymentHistoryToggle.Height + ScaleY(4);
  DeploymentHistory.Width := DeploymentPage.SurfaceWidth;
  DeploymentHistory.Height := DeploymentPage.SurfaceHeight - DeploymentHistory.Top;
  DeploymentHistory.ReadOnly := True;
  DeploymentHistory.ScrollBars := ssVertical;
  DeploymentHistory.WordWrap := True;
end;

procedure BeginDeploymentProgress();
begin
  DeploymentActive := True;
  DeploymentStage := '';
  DeploymentLastLabel := '解压安装文件';
  DeploymentCurrentVersion := '未确认';
  DeploymentFileDetail := '';
  DeploymentLastSeconds := '0';
  DeploymentStageStarted := 0;
  DeploymentHistory.Lines.Clear();
  DeploymentHistory.Lines.Add('正在解压安装文件…');
  DeploymentPage.SetText('正在解压安装文件…', '请勿关闭安装程序。');
  DeploymentPage.Show();
  DeploymentPage.Animate();
end;

procedure EndDeploymentProgress();
begin
  DeploymentActive := False;
  DeploymentPage.Hide();
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  { Dragging, minimizing and viewing history are allowed, cancellation is not. }
  if DeploymentActive then
  begin
    Cancel := False;
    Confirm := False;
  end;
end;

procedure ShowDeploymentPreparation(const LabelText: String);
begin
  DeploymentLastLabel := LabelText;
  DeploymentPage.SetText(LabelText, '目标版本：' + DeploymentTargetVersion + '    请勿关闭安装程序');
  DeploymentHistory.Lines.Add(LabelText);
  DeploymentHistory.SelStart := Length(DeploymentHistory.Text);
  WizardForm.Update;
end;

procedure RefreshDeploymentStage();
var
  Detail: String;
begin
  Detail := '原版本：' + DeploymentCurrentVersion + '    目标版本：' + DeploymentTargetVersion +
    '    已用：' + DeploymentLastSeconds + ' 秒';
  if DeploymentStage = 'WaitingForInstallationLock' then
    Detail := '等待安装锁：' + IntToStr(StrToIntDef(DeploymentLastSeconds, 0) - DeploymentStageStarted) +
      ' / 90 秒（等待其他安装或维护完成）'
  else if DeploymentStage = 'WaitingForDirectoryActivation' then
    Detail := '正在重试目录切换，最长等待 12 秒（请勿关闭安装程序）'
  else if ((DeploymentStage = 'Staging') or (DeploymentStage = 'BackingUp')) and (DeploymentFileDetail <> '') then
    Detail := DeploymentFileDetail + '    已用：' + DeploymentLastSeconds + ' 秒';
  DeploymentPage.SetText('正在' + DeploymentLastLabel + '…', Detail);
  WizardForm.Update;
end;

procedure ReceiveDeploymentProgress(const Line: String; const Error, FirstLine: Boolean);
var
  Payload, Stage, LabelText, Seconds: String;
  Separator, Completed, Total: Integer;
begin
  if Error or (Pos('CRS_PROGRESS_V1|', Line) <> 1) then
  begin
    Log(Line);
    Exit;
  end;
  Payload := Copy(Line, Length('CRS_PROGRESS_V1|') + 1, Length(Line));
  Separator := Pos('|', Payload);
  if Separator = 0 then Exit;
  Stage := Copy(Payload, 1, Separator - 1);
  Seconds := Copy(Payload, Separator + 1, Length(Payload));
  if Stage = 'Files' then
  begin
    Separator := Pos('|', Seconds);
    if Separator = 0 then Exit;
    Completed := StrToIntDef(Copy(Seconds, 1, Separator - 1), -1);
    Total := StrToIntDef(Copy(Seconds, Separator + 1, Length(Seconds)), -1);
    if (Total <= 0) or (Completed < 0) or (Completed > Total) then Exit;
    if DeploymentStage = 'BackingUp' then DeploymentFileDetail := '已备份文件：'
    else DeploymentFileDetail := '已部署条目：';
    DeploymentFileDetail := DeploymentFileDetail + IntToStr(Completed) + ' / ' + IntToStr(Total);
    if Completed = Total then
    begin
      Log(Line);
      DeploymentHistory.Lines.Add(DeploymentFileDetail);
      DeploymentHistory.SelStart := Length(DeploymentHistory.Text);
    end;
    RefreshDeploymentStage();
    Exit;
  end;
  if Stage = 'Versions' then
  begin
    Separator := Pos('|', Seconds);
    if Separator = 0 then Exit;
    DeploymentCurrentVersion := Copy(Seconds, 1, Separator - 1);
    if DeploymentCurrentVersion = 'none' then DeploymentCurrentVersion := '未安装'
    else if DeploymentCurrentVersion = 'unknown' then DeploymentCurrentVersion := '未确认';
    RefreshDeploymentStage();
    Log(Line);
    Exit;
  end;
  if StrToIntDef(Seconds, -1) < 0 then Exit;
  if Stage = 'Failed' then
  begin
    Log(Line);
    DeploymentPage.SetText('部署失败：' + DeploymentLastLabel, '请查看安装日志。');
    DeploymentHistory.Lines.Add('失败：' + DeploymentLastLabel + '（' + Seconds + ' 秒）');
    Exit;
  end;
  if Stage = 'Completed' then
  begin
    Log(Line);
    { Exit code and final verification remain authoritative. }
    DeploymentPage.SetText('安装管理器已完成，正在确认结果…', '已用时间：' + Seconds + ' 秒');
    DeploymentHistory.Lines.Add('安装管理器已完成（' + Seconds + ' 秒）');
    Exit;
  end;
  LabelText := DeploymentStageLabel(Stage);
  if LabelText = '' then Exit;
  DeploymentLastSeconds := Seconds;
  if Stage <> DeploymentStage then
  begin
    Log(Line);
    DeploymentStage := Stage;
    DeploymentLastLabel := LabelText;
    DeploymentStageStarted := StrToIntDef(Seconds, 0);
    DeploymentFileDetail := '';
    DeploymentHistory.Lines.Add('[' + Seconds + ' 秒] ' + LabelText);
    DeploymentHistory.SelStart := Length(DeploymentHistory.Text);
  end
  else if Stage = 'WaitingForInstallationLock' then Log(Line);
  RefreshDeploymentStage();
end;

function DeploymentFailure(const Product: String): String;
begin
  Result := Product + ' 部署失败。最后阶段：' + DeploymentLastLabel + #13#10 +
    '请查看安装日志：' + ExpandConstant('{log}');
  if DeploymentStage = 'WaitingForInstallationLock' then
    Result := Result + #13#10 + '其他安装或维护正在占用安装锁。关闭其他安装程序，等待维护结束后重试。';
end;

procedure PumpDeploymentMessages();
var
  Msg: TDeploymentMessage;
  Count: Integer;
begin
  Count := 0;
  while (Count < 100) and DeploymentPeekMessage(Msg, 0, 0, 0, 1) do
  begin
    DeploymentTranslateMessage(Msg);
    DeploymentDispatchMessage(Msg);
    Count := Count + 1;
  end;
end;

procedure ReadDeploymentOutput(const Path: String; var Offset: Integer; const Finished: Boolean);
var
  Raw, Pending: AnsiString;
  Line: String;
  Separator: Integer;
begin
  if not LoadStringFromLockedFile(Path, Raw) then Exit;
  Pending := Copy(Raw, Offset + 1, Length(Raw));
  Separator := Pos(#10, Pending);
  while Separator > 0 do
  begin
    Line := Trim(UTF8Decode(Copy(Pending, 1, Separator - 1)));
    ReceiveDeploymentProgress(Line, False, Offset = 0);
    Offset := Offset + Separator;
    Delete(Pending, 1, Separator);
    Separator := Pos(#10, Pending);
  end;
  if Finished and (Length(Pending) > 0) then
  begin
    ReceiveDeploymentProgress(UTF8Decode(Pending), False, Offset = 0);
    Offset := Offset + Length(Pending);
  end;
end;

function RunDeploymentManager(const Filename, Args, WorkingDirectory: String; var Code: Integer): Boolean;
var
  Security: TDeploymentSecurity;
  Startup: TDeploymentStartup;
  Process: TDeploymentProcess;
  OutputHandle, InputHandle, WaitResult: LongWord;
  OutputPath: String;
  Offset: Integer;
begin
  Result := False;
  Code := 0;
  Offset := 0;
  OutputPath := ExpandConstant('{tmp}\deployment-output.log');
  Security.Length := 12;
  Security.Descriptor := 0;
  Security.InheritHandle := 1;
  { GENERIC_WRITE, FILE_SHARE_READ/WRITE, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL }
  OutputHandle := DeploymentCreateFile(OutputPath, $40000000, 3, Security, 2, $80, 0);
  if OutputHandle = $FFFFFFFF then
  begin
    Code := DLLGetLastError();
    Exit;
  end;
  try
    InputHandle := DeploymentCreateFile('NUL', $80000000, 3, Security, 3, $80, 0);
    if InputHandle = $FFFFFFFF then
    begin
      Code := DLLGetLastError();
      Exit;
    end;
    try
      Startup.Size := 68;
      Startup.Flags := $100; { STARTF_USESTDHANDLES }
      Startup.StdInput := InputHandle;
      Startup.StdOutput := OutputHandle;
      Startup.StdError := OutputHandle;
      { CREATE_NO_WINDOW; direct execution, no shell or external script. }
      Result := DeploymentCreateProcess(Filename, AddQuotes(Filename) + ' ' + Args,
        0, 0, True, $08000000, 0, WorkingDirectory, Startup, Process);
      if not Result then Code := DLLGetLastError();
    finally
      DeploymentCloseHandle(InputHandle);
    end;
  finally
    DeploymentCloseHandle(OutputHandle);
  end;
  if not Result then Exit;
  DeploymentCloseHandle(Process.ThreadHandle);
  try
    repeat
      PumpDeploymentMessages();
      try
        ReadDeploymentOutput(OutputPath, Offset, False);
      except
        { Progress is advisory; never abandon a running installation transaction. }
        Log('Unable to refresh deployment output: ' + GetExceptionMessage);
      end;
      WaitResult := DeploymentWait(Process.ProcessHandle, 50);
    until WaitResult <> 258; { WAIT_TIMEOUT }
    if WaitResult <> 0 then
      RaiseException('Could not wait for deployment manager: ' + IntToStr(DLLGetLastError()));
    if not DeploymentExitCode(Process.ProcessHandle, Code) then
      RaiseException('Could not read deployment exit code: ' + IntToStr(DLLGetLastError()));
    try
      ReadDeploymentOutput(OutputPath, Offset, True);
    except
      Log('Unable to read final deployment output: ' + GetExceptionMessage);
    end;
  finally
    DeploymentCloseHandle(Process.ProcessHandle);
  end;
end;
