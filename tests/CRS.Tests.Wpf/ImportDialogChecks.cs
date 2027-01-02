using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CRS.Application;
using CRS.DesktopClient.Views;
using UiButton=Wpf.Ui.Controls.Button;

internal static class ImportDialogChecks
{
    internal static async Task RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        const string date="2027-01-01T01:20:00+08:00";
        var names=Enumerable.Range(1,8).Select(i=>$"模拟报表-{i}-"+new string('A',205)+".csv").ToArray();
        async Task Show(Window window,string route,Action verify)
        {
            window.Opacity=0;
            window.ShowActivated=false;
            ((Panel)window.Content).Background=window.Background;
            window.Show();
            await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            WorkspaceWindowChecks.Capture(window,Path.Combine(directory,route+"-normal.png"));
            if (window.SizeToContent==SizeToContent.Height)
            {
                // 先测系统自适应高度，再锁定实测尺寸以检查相同 DIP 下的缩放。
                window.Height=window.ActualHeight;
                window.SizeToContent=SizeToContent.Manual;
            }
            if(window.MinWidth>0) window.Width=window.MinWidth;
            if(window.MinHeight>0) window.Height=window.MinHeight;
            await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,route,()=>
            {
                var actions=WatchEditorChecks.Elements<UiButton>(window).Where(b=>b.IsVisible).ToArray();
                if (!actions.Any(b=>b.IsCancel && b.IsEnabled) || actions.Count(b=>b.IsDefault)!=1 ||
                    actions.Count(b=>b.Appearance==Wpf.Ui.Controls.ControlAppearance.Primary)>1)
                    throw new Exception(route+" 主操作或取消入口异常");
                foreach(var button in actions.Where(b=>b.IsCancel || b.IsDefault))
                {
                    var pos=button.TranslatePoint(new Point(),window);
                    if(pos.X<0 || pos.Y<0 || pos.X+button.ActualWidth>window.ActualWidth+1 ||
                        pos.Y+button.ActualHeight>window.ActualHeight+1) throw new Exception(route+" 操作越界");
                }
                verify();
            });
        }
        foreach(var kind in Enum.GetValues<ImportMatchKind>())
        {
            var review=new ImportReviewWindow(new ImportReview(kind,new HistoryItem("demo",2026,date,false,2),names,["合成差异"]));
            await Show(review,kind.ToString(),()=>
            {
                var open=(UiButton)review.FindName("OpenExistingButton");
                var save=(UiButton)review.FindName("SaveNewButton");
                if (open.IsVisible!=(kind==ImportMatchKind.Identical) || save.IsDefault==open.IsVisible ||
                    review.Decision!=ImportDecision.Cancel) throw new Exception("导入决策预选错误");
            });
            review.Close();
        }
        foreach(var ready in new[]{true,false})
        {
            var originals=names.Select(n=>new HistoricalOriginal(n,new string('0',64),HistoricalOriginalKind.Activity,ready)).ToArray();
            var recalc=new HistoricalRecalculationWindow(new("demo","合成券商",2026,true,true,!ready,false,originals));
            await Show(recalc,ready?"ready":"missing",()=>
            {
                if (((UiButton)recalc.FindName("CalculateButton")).IsEnabled!=ready || recalc.Request!=null)
                    throw new Exception("原件和结转门禁错误");
            });
            recalc.Close();
        }
        var rows=Enumerable.Range(0,100).Select(i=>new ImportHistoryComparison($"demo-{i:D3}-"+new string('a',24),
            date,false,999,true,-12345678901234.56m,null,["合成差异","期间范围待复核"],i==0)).ToArray();
        var comparison=new ImportHistoryComparisonWindow(rows);
        var grid=(DataGrid)comparison.FindName("ComparisonGrid");
        await Show(comparison,"comparison",()=>
        {
            if(grid.Items.Count!=100 || !grid.IsReadOnly || !grid.EnableRowVirtualization ||
                grid.ItemContainerGenerator.ContainerFromIndex(99)!=null)throw new Exception("只读或虚拟化异常");
            var amount=(TextBlock)grid.Columns[1].GetCellContent(grid.Items[0]);
            var tax=(TextBlock)grid.Columns[2].GetCellContent(grid.Items[0]);
            if (tax.Text!="—" || tax.TranslatePoint(new Point(),grid).X+tax.ActualWidth>grid.ActualWidth-12 ||
                amount.TranslatePoint(new Point(),grid).X<grid.Columns[0].ActualWidth)
                throw new Exception("最小窗口金额列不完整");
            var measure=new TextBlock { Text=amount.Text, FontFamily=amount.FontFamily, FontSize=amount.FontSize };
            measure.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            var id=(TextBlock)grid.Columns[0].GetCellContent(grid.Items[0]);
            if (measure.DesiredSize.Width>amount.ActualWidth+1 || !Equals(id.ToolTip,rows[0].Id))
                throw new Exception($"金额或编号不完整 {measure.DesiredSize.Width} / {amount.ActualWidth}");
            if(amount.TextAlignment!=TextAlignment.Right || amount.Text!=rows[0].RealizedGainCny!.Value.ToString("N2",System.Globalization.CultureInfo.GetCultureInfo(amount.Language.IetfLanguageTag)) ||
                !grid.Columns[0].IsFrozen) throw new Exception($"金额对齐或任务身份冻结异常 {amount.TextAlignment} {grid.FrozenColumnCount}");
        });
        grid.ScrollIntoView(grid.Items[99],grid.Columns[^1]);
        await comparison.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
        comparison.UpdateLayout();
        var lastId=(TextBlock)grid.Columns[0].GetCellContent(grid.Items[99]);
        var lastDiff=(TextBlock)grid.Columns[^1].GetCellContent(grid.Items[99]);
        if (lastId.ActualWidth<100 || lastId.TranslatePoint(new Point(),grid).X>15 ||
            lastDiff.TranslatePoint(new Point(),grid).X+lastDiff.ActualWidth>grid.ActualWidth ||
            !Equals(lastId.ToolTip,rows[^1].Id)) throw new Exception("滚动到末列时身份或差异不可见");
        var wrapped=new TextBlock { Text=lastDiff.Text, FontSize=lastDiff.FontSize, FontFamily=lastDiff.FontFamily, TextWrapping=TextWrapping.Wrap };
        wrapped.Measure(new Size(lastDiff.ActualWidth,double.PositiveInfinity));
        if (!lastDiff.Text.Contains("期间范围待复核") || wrapped.DesiredSize.Height>lastDiff.ActualHeight+1)
            throw new Exception("多行差异说明被裁切");
        WorkspaceWindowChecks.Capture(comparison,Path.Combine(directory,"comparison-end.png"));
        comparison.Close();
    }
}
