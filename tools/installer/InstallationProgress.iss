{ Shared CRS installer progress wizard; include only in [Code]. }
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
