using CRS.Plugins.XueqiuWatch.Core;
using CRS.Plugins.XueqiuWatch.Wpf;
using NPOI.XSSF.UserModel;
using System.IO;

internal static class XueqiuAuthorListChecks
{
    internal static async Task PickerAsync()
    {
        var selector = new AuthorSelector { ItemsSource = [new("", "全部作者"), new("100", "示例作者")], SelectedIndex = 0 };
        var owner = new System.Windows.Window { Content = selector, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        owner.Show();
        try
        {
            for (int i = 0; i < 2; i++)
            {
                bool shown = false;
                var close = owner.Dispatcher.InvokeAsync(() =>
                {
                    foreach (System.Windows.Window dialog in owner.OwnedWindows.Cast<System.Windows.Window>().ToArray())
                    {
                        shown = dialog.Title == "选择作者" && dialog.IsVisible;
                        dialog.Close();
                    }
                }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                selector.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, selector));
                await close;
                if (!shown || selector.SelectedItem?.Account != "") throw new Exception("全部作者弹窗或取消选择异常");
            }
            Console.WriteLine("PASS 真实点击两次全部作者，弹窗可关闭并保留原选择");
            try { selector.ItemsSource = null!; selector.SelectedIndex = 0; throw new InvalidOperationException("未触发测试异常"); }
            catch (ArgumentNullException error)
            {
                if (CRS.PluginHost.PluginRuntime.UiFailureOrigin(error) != typeof(AuthorSelector).Assembly ||
                    !CRS.PluginHost.PluginRuntime.IsRecoverableUiFailure(error) ||
                    CRS.PluginHost.PluginRuntime.IsRecoverableUiFailure(new AccessViolationException()))
                    throw new Exception("插件异常归属或致命异常判定错误");
            }
            Console.WriteLine("PASS 识别插件事件调用来源，拒绝接管致命异常");
        }
        finally { owner.Close(); }
        var dir = Directory.CreateTempSubdirectory("CRS.PluginFault-");
        try
        {
            var settings = CRS.DesktopClient.Composition.DesktopComposition.CreateSettings(dir.FullName);
            var config = settings.Load() with { LoggingEnabled = true, LogLevel = "Error" };
            await settings.SaveAsync(config);
            CRS.DesktopClient.Composition.DesktopComposition.LogRuntimeFailure("PluginIsolated",
                new ArgumentException("private-marker"), "crs.fixture");
            CRS.DesktopClient.Composition.DesktopComposition.Shutdown();
            var text = File.ReadAllText(Path.Combine(config.LogDirectory, "crs.log"));
            if (!text.Contains("PluginIsolated") || !text.Contains("ArgumentException") ||
                !text.Contains("crs.fixture") || text.Contains("private-marker")) throw new Exception("异常日志或脱敏失败");
            Console.WriteLine("PASS 插件异常写入本地日志且不包含异常原文");
        }
        finally { dir.Delete(true); }
    }

    internal static void Run()
    {
        XueqiuCollectionLogChecks.RunAsync().GetAwaiter().GetResult();
        var day = new DateOnly(2026, 1, 1);
        PortfolioNav[] left = [new(day, 1), new(day.AddDays(1), 2), new(day.AddDays(3), 2.4m)];
        PortfolioNav[] right = [new(day.AddDays(1), 1), new(day.AddDays(2), 3), new(day.AddDays(3), 0.95m)];
        if (PortfolioComparison.Align(left, right) is not [{ First: 0, Second: 0 }, { First: 20, Second: -5 }] ||
            PortfolioComparison.Align(left, [right[0]]).Length != 0 ||
            PortfolioComparison.Align(left, [.. right, right[0]]).Length != 0)
            throw new Exception("组合净值对比日期或基准错误。");
        Console.WriteLine("PASS 组合对比按共同观测日计算，拒绝重复日期和不足样本");
        CheckPortfolioMonitorAsync().GetAwaiter().GetResult();
        CheckPortfolioMarketsAsync().GetAwaiter().GetResult();
        CheckPortfolioImport();
        CheckLargeExcelImport();
        foreach (var size in new[] { 800, 2000, 801, 2101 })
        {
            var authors = Enumerable.Range(1, size).Select(i => new Author($"{i:D8}", $"作者{i:D4}", Active: i % 2 == 0) { Group = i % 4 == 0 ? "测试组" : null }).Reverse().ToArray();
            var rows = AuthorListFilter.Filter(authors, false, "", null, null);
            var pages = AuthorListFilter.PageCount(rows.Length);
            var combined = Enumerable.Range(0, pages).SelectMany(p => AuthorListFilter.Page(rows, p)).ToArray();
            if (combined.Length != size || !combined.SequenceEqual(rows) || AuthorListFilter.Page(rows, pages - 1).Length != (size - 1) % 200 + 1)
                throw new Exception("作者列表分页存在漏项、重复或末页长度不正确。");
            if (AuthorListFilter.Filter(authors, false, " 00000001 ", null, null).Single().Name != "作者0001" ||
                AuthorListFilter.Filter(authors, false, "作者0001", null, null).Single().Account != "00000001" ||
                AuthorListFilter.Filter(authors, false, "", "测试组", true).Length != size / 4 ||
                AuthorListFilter.Filter(authors, false, "", "测试组", false).Length != 0 ||
                AuthorListFilter.Filter(authors, false, "", "", null).Length != size - size / 4)
                throw new Exception("作者搜索或分组/状态组合筛选错误。");
        }
        var archived = new Author("100", "已移出", Active: false, Archived: true);
        if (AuthorListFilter.Filter([archived], false, "", null, null).Length != 0 ||
            AuthorListFilter.Filter([archived], true, "", null, null).Length != 1 || AuthorListFilter.PageCount(0) != 1)
            throw new Exception("作者归档或空列表状态错误。");
        Console.WriteLine("作者名单回归通过：800/801/2000/2101 位分页、搜索、组合筛选、归档与空列表。");
    }

    private static async Task CheckPortfolioMarketsAsync()
    {
        var filter = new PortfolioMarketFilter();
        var headers = Enumerable.Range(0, 65).Select(i => new PortfolioHeader($"ZH{i:D6}", Guid.NewGuid(),
            State: i == 64 ? "已归档" : i == 63 ? "待预览" : "跟踪中", Unread: i == 62 ? 1 : 0,
            Synced: i == 63 ? null : DateTimeOffset.UtcNow)).ToArray();
        var query = new PortfolioCommand("", Search: "组合", Group: "测试");
        var details = 0;
        Task<PortfolioPage> Read(PortfolioCommand request, CancellationToken token)
        {
            if (request.Action == "list")
            {
                if (request with { Offset = 0 } != query) throw new Exception("分组或检索条件未传递。");
                return Task.FromResult(new PortfolioPage(headers.Skip(request.Offset).Take(30).ToArray(), headers.Length));
            }
            var i = int.Parse(request.Symbol[2..]);
            if (request.Action != "detail" || i > 62 || request.Revision != headers[i].Revision) throw new Exception("读取了无效组合。");
            details++;
            PortfolioStock[] stocks = i switch
            {
                0 => [],
                1 => [new("BRK.B", "", 50), new("HK.00700", "", 50), new("SH600000", "", 0)],
                2 => [new("US.AAPL", "", 100)],
                3 => [new("00700", "", 100)],
                4 => [new("bj920001", "", 100)],
                _ => [new(i % 2 == 0 ? "600000.SH" : "SZ000001", "", 100)]
            };
            return Task.FromResult(new PortfolioPage([headers[i]], Snapshot: new(stocks, 0, null, [])));
        }
        var a = await filter.ReadAsync(query, "A股", Read, default);
        var rest = await filter.ReadAsync(query with { Offset = 30 }, "A股", Read, default);
        var hk = await filter.ReadAsync(query, "港股", Read, default);
        var us = await filter.ReadAsync(query, "美股", Read, default);
        if (a.Total != 59 || a.New != 1 || !a.Items.Concat(rest.Items).SequenceEqual(headers[4..63]) ||
            !hk.Items.SequenceEqual([headers[1], headers[3]]) || !us.Items.SequenceEqual([headers[1], headers[2]]) || details != 63)
            throw new Exception("组合市场分类、跨页、缓存或空仓判断错误。");
        headers[1] = headers[1] with { Revision = Guid.NewGuid() };
        await filter.ReadAsync(query, "美股", Read, default);
        var empty = await filter.ReadAsync(query, "港股", (_, _) => Task.FromResult(new PortfolioPage([])), default);
        if (details != 64 || empty.Items.Length != 0 || empty.Total != 0) throw new Exception("组合修订或空列表未更新。");
        Console.WriteLine("PASS 组合市场跨页、分组搜索、混合持仓、空仓、归档排除、修订和空列表");
    }

    private static async Task CheckPortfolioMonitorAsync()
    {
        var time = new DateTimeOffset(2026, 1, 2, 3, 4, 0, TimeSpan.Zero);
        var rows = Enumerable.Range(1, 61).Select(i => new PortfolioHeader($"ZH{i:D6}", Guid.NewGuid(),
            $"组合{i}", State: "跟踪中", Synced: time)).ToArray();
        rows[0] = rows[0] with { State = "已暂停", Issue = "暂停前异常" };
        rows[1] = rows[1] with { State = "预览" };
        rows[2] = rows[2] with { Queued = true };
        rows[3] = rows[3] with { Synced = null };
        rows[30] = rows[30] with { Backfilling = true, Queued = true, Group = "测试分组", History = new(50, 10, 8, time, time, false) };
        rows[60] = rows[60] with { Issue = "读取失败", Manager = "测试主理人", Backfilling = true };
        var requests = new List<int>();
        var data = await PortfolioMonitor.ReadAsync((command, _) =>
        {
            if (command.Action != "list" || command.Group != null || command.Search != null)
                throw new Exception("采集状态应只读查询全部未归档组合。");
            requests.Add(command.Offset);
            return Task.FromResult(new PortfolioPage(rows.Skip(command.Offset).Take(30).ToArray(), rows.Length, RestrictedUntil: time));
        }, default);
        if (requests is not [0, 30, 60] || data.Rows.Length != 61 || data.RestrictedUntil != time ||
            data.Rows[0].Id != rows[60].Symbol || !data.Rows[0].Details.Contains("读取失败") ||
            data.Filter("主理人", PortfolioState.Abnormal).Length != 1 ||
            data.Filter("测试分组", PortfolioState.Backfill) is not [var backfill] || !backfill.Details.Contains("10/50") ||
            data.Filter("zh000001", PortfolioState.Paused).Length != 1 ||
            data.Filter("", PortfolioState.Preview).Length != 1 || data.Filter("", PortfolioState.Waiting).Length != 2 ||
            data.Filter("", PortfolioState.Normal).Length != 55 || data.Rows[0].SucceededTime != "01-02 11:04" ||
            data.Normal != 55 || data.Active != 59 || data.LastSucceeded != time)
            throw new Exception("组合采集状态跨页汇总、状态分类、时间或筛选错误。");
        var empty = await PortfolioMonitor.ReadAsync((_, _) => Task.FromResult(new PortfolioPage([])), default);
        if (empty.Rows.Length != 0 || empty.LastSucceeded != null || empty.Active != 0) throw new Exception("空组合名单应显示零项。");
        Console.WriteLine("PASS 组合采集状态跨页汇总、状态筛选、异常与回补明细、北京时间和空名单");
    }

    private static void CheckPortfolioImport()
    {
        foreach (var format in new[] { ".xlsx", ".xls" })
        {
            var path = Path.Combine(Path.GetTempPath(), $"CRS.PortfolioImport-{Guid.NewGuid():N}{format}");
            try
            {
                if (format == ".xlsx")
                {
                    using (var stream = File.Create(path)) PortfolioExcelImport.Template(stream);
                    using var source = File.OpenRead(path);
                    using var template = new XSSFWorkbook(source);
                    if (template.GetSheetAt(0).GetRow(0).GetCell(0).StringCellValue != "组合代码")
                        throw new Exception("导入模板列名错误。");
                }
                using (NPOI.SS.UserModel.IWorkbook book = format == ".xlsx" ? new XSSFWorkbook() : new NPOI.HSSF.UserModel.HSSFWorkbook())
                {
                    var sheet = book.CreateSheet("组合");
                    void Row(int number, params string[] values)
                    {
                        var row = sheet.CreateRow(number);
                        for (var i = 0; i < values.Length; i++) row.CreateCell(i).SetCellValue(values[i]);
                    }
                    Row(0, "组合代码", "组合链接", "分组");
                    Row(1, "zh162137", "", " 红利 ");
                    Row(2, "", "https://xueqiu.com/P/ZH162137");
                    Row(3, "ZH000002");
                    Row(4, "zh1228317", "https://xueqiu.com/P/ZH1228317?abc=1");
                    Row(5, "ZH000004", "https://xueqiu.com/P/ZH162137");
                    Row(6, "", "https://example.org/P/ZH162137");
                    sheet.CreateRow(7).CreateCell(0).SetCellFormula("1+1");
                    using var stream = File.Create(path);
                    book.Write(stream);
                }
                var rows = PortfolioExcelImport.Read(path, new HashSet<string> { "ZH000002" }, "默认", default);
                if (rows.Length != 7 || rows.Count(x => x.Selected) != 2 || rows[0].Group != "红利" ||
                    rows[1].Result != "表内重复" || rows[2].Result != "已存在" ||
                    rows[3] is not { Symbol: "ZH1228317", Group: "默认" } || rows.Skip(4).Any(x => x.Allowed))
                    throw new Exception("组合导入校验或分组错误。");
                Console.WriteLine($"PASS 组合 {format} 代码、链接、默认分组、重复、冲突、异域链接及公式");
            }
            finally { File.Delete(path); }
        }
    }

    private static void CheckLargeExcelImport()
    {
        var path = Path.Combine(Path.GetTempPath(), $"CRS.AuthorImport-{Guid.NewGuid():N}.xlsx");
        const int count = 2101;
        try
        {
            using (var workbook = new XSSFWorkbook())
            {
                var sheet = workbook.CreateSheet("authors");
                sheet.CreateRow(0).CreateCell(0).SetCellValue("account");
                for (var i = 1; i <= count; i++)
                    sheet.CreateRow(i).CreateCell(0).SetCellValue((9000000000L + i).ToString());
                sheet.CreateRow(count + 1).CreateCell(0).SetCellValue("9000000001");
                sheet.CreateRow(count + 2).CreateCell(0).SetCellValue("invalid");
                using var stream = File.Create(path);
                workbook.Write(stream);
            }
            var preview = AuthorExcelImport.Read(path, new HashSet<string> { "9000000002" }, CancellationToken.None);
            if (preview.UnnamedAccounts.Length != count-1 || preview.UnnamedAccounts.Contains("9000000002"))
                throw new Exception("仅 ID 的名单未正确识别缺名项或重复账号。");
            if (preview.Authors.Length != count - 1 || preview.Duplicates != 2 || preview.InvalidRows != 1 ||
                preview.Authors[^1].Account != (9000000000L + count).ToString())
                throw new Exception("Excel large author preview lost rows or changed deduplication.");
            Console.WriteLine("PASS 2101-row Excel author preview with duplicates and invalid rows.");
        }
        finally { File.Delete(path); }
        try
        {
            using(var workbook=new XSSFWorkbook())
            {
                var sheet=workbook.CreateSheet("authors");
                var headers=sheet.CreateRow(0);
                headers.CreateCell(0).SetCellValue("ID");
                headers.CreateCell(1).SetCellValue("显示名称");
                var manual=sheet.CreateRow(1);
                manual.CreateCell(0).SetCellValue("9000000001");
                manual.CreateCell(1).SetCellValue("9000000001");
                sheet.CreateRow(2).CreateCell(0).SetCellValue("https://xueqiu.com/u/9000000002");
                sheet.CreateRow(3).CreateCell(0).SetCellFormula("1+2");
                using var stream=File.Create(path);
                workbook.Write(stream);
            }
            var mixed=AuthorExcelImport.Read(path,new HashSet<string>(),default);
            if(mixed.Authors[0].AwaitingNickname || !mixed.Authors[1].AwaitingNickname || mixed.UnnamedAccounts is not ["9000000002"] || mixed.Authors.Length!=2 || mixed.InvalidRows!=1)
                throw new Exception("手填同名 ID、缺名链接或公式未正确区分。");
        }
        finally { File.Delete(path); }
    }
}
