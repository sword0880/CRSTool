using System.Windows;
using System.Windows.Controls;
using CRS.Plugins.XueqiuWatch.Core;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class AuthorDetailsEditor : WatchEditor
{
    private readonly TextBox account = new() { MaxLength = 200 };
    private readonly TextBox name = new() { MaxLength = 40 };
    private readonly ComboBox group = new() { IsEditable = true, IsTextSearchEnabled = false };
    private readonly TextBox note = new() { MaxLength = 80 };
    private readonly ComboBox priority = new() { ItemsSource = new[] { "普通", "重点", "低活跃" } };
    private readonly CheckBox active = new() { Content = "启用跟踪", Margin = new(0, 10, 0, 4) };

    public string SavedAccount { get; private set; } = "";
    public bool SavedActive { get; private set; }

    public AuthorDetailsEditor(Window owner, Author? author, string[] groups, WorkerWatchClient client, CancellationToken lifetime, Author[] directory)
        : base(owner, author is null ? "添加雪球作者" : "编辑雪球作者", 520)
    {
        ResizeMode = ResizeMode.NoResize;
        account.IsReadOnly = author is not null;
        account.Text = author?.Account ?? "";
        name.Text = author?.Name ?? "";
        group.ItemsSource = groups;
        group.Text = author?.Group ?? "";
        note.Text = author?.Note ?? "";
        priority.SelectedIndex = (int)(author?.Priority ?? AuthorPriority.Normal);
        active.IsChecked = author is null || author.Archived || author.Active;

        Field(author is null ? "雪球账号 ID 或主页链接" : "雪球账号 ID", account);
        var known = directory.ToLookup(item=>item.Account, StringComparer.Ordinal);
        string? Duplicate(string id) => known[id].FirstOrDefault() switch
        {
            { Archived:true } => "该作者已移出名单，请在已移出名单中恢复。",
            { } => "该作者已在观察名单中，请编辑原记录。",
            _ => null
        };
        if (author == null)
        {
            var lookup = new TextBlock { TextWrapping=TextWrapping.Wrap, Margin=new(0,4,0,0) };
            lookup.SetResourceReference(StyleProperty, "UiHintText");
            System.Windows.Automation.AutomationProperties.SetLiveSetting(lookup, System.Windows.Automation.AutomationLiveSetting.Polite);
            Fields.Children.Add(lookup);
            CancellationTokenSource? request=null;
            var automatic=false;
            var writing=false;
            var manual=false;
            var delaying=false;
            Fields.Children.Add(Action("重新查询昵称",()=>Lookup(true)));
            async void Lookup(bool immediate)
            {
                // 从账号框点击重查会先失焦、再 Click。已发出的同一次查询不能取消重发；
                // 账号文本变更始终走非立即路径，仍会取消旧账号的查询。
                if (immediate && request is not null && !delaying) return;
                request?.Cancel();
                request=null;
                if(automatic)
                {
                    writing=true;
                    name.Clear();
                    writing=false;
                    automatic=false;
                }
                if (string.IsNullOrWhiteSpace(account.Text)) { lookup.Text=""; return; }
                string id;
                try { id=WatchInput.AccountId(account.Text); }
                catch(ArgumentException) { lookup.Text="请输入数字账号或雪球主页链接。"; return; }
                if (Duplicate(id) is { } message) { lookup.Text=message; return; }
                if (manual) { lookup.Text="已保留手填名称，清空后可重新查名。"; return; }
                delaying=!immediate;
                using var read=CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                request=read;
                read.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    lookup.Text="正在核对作者…";
                    if (!immediate) await Task.Delay(650,read.Token);
                    if (read.IsCancellationRequested || request!=read || manual) return;
                    delaying=false;
                    var reply=await client.AskAsync(new("author-nickname",new(Account:id)),read.Token);
                    if (read.IsCancellationRequested || request!=read || manual) return;
                    if(reply.Authors is not [var matched] || matched.Account!=id ||
                        string.IsNullOrWhiteSpace(matched.Name) || matched.Name.Length>40 || matched.Name.Any(char.IsControl))
                    { lookup.Text="未匹配昵称，请手填。"; return; }
                    writing=true;
                    name.Text=matched.Name;
                    writing=false;
                    automatic=true;
                    lookup.Text="已匹配公开昵称，可手动修改。";
                }
                catch(OperationCanceledException) { if(request==read)lookup.Text="查名已停止，可重试或手填。"; }
                catch(Exception error) when(error is not OutOfMemoryException)
                {
                    if(request==read) lookup.Text=error switch
                    {
                        ArgumentException => error.Message,
                        WatchAccessException {Code:"JobUnavailable"} => "未配置作者动态计划，请手填昵称。",
                        WatchAccessException {Code:"Forbidden"} => "当前身份无权查名，请手填。",
                        _ => "查名服务暂不可用，请检查后台版本与连接，或手填名称。"
                    };
                }
                finally { if(request==read)request=null; }
            }
            account.TextChanged+=(_,_)=>Lookup(false);
            account.LostKeyboardFocus+=(_,_)=> { if(request!=null && delaying && !automatic) Lookup(true); };
            account.PreviewKeyDown+=(_,e)=>
            {
                if(e.Key!=System.Windows.Input.Key.Enter)return;
                e.Handled=true;
                Lookup(true);
            };
            name.TextChanged+=(_,_) =>
            {
                if(writing)return;
                request?.Cancel();
                request=null;
                manual=name.Text.Length!=0;
                automatic=false;
                lookup.Text=manual?"已保留手填名称。":"可重新查询昵称。";
            };
            Closed+=(_,_)=>{request?.Cancel();request=null;};
        }
        Field("显示名称", name);
        Field("分组（可选择已有分组或输入新名称）", group);
        Field("备注（选填）", note);
        Field("采集优先级（大名单调度）", priority);
        Fields.Children.Add(active);
        if (author is null || author.Archived)
        {
            var hint = new TextBlock
            {
                Text = author is null ? "启用跟踪后，保存即提交最近 30 天的公开动态下载。" :
                    "保存后会将这位作者重新加入观察名单。",
                Margin = new(0, 4, 0, 0)
            };
            hint.SetResourceReference(StyleProperty, "UiHintText");
            Fields.Children.Add(hint);
        }

        var save = AsyncAction(author is null ? "添加" : "保存", () => WithFeedbackAsync(async () =>
        {
            var id = WatchInput.AccountId(account.Text);
            if (author == null && Duplicate(id) is { } duplicate) throw new ArgumentException(duplicate);
            var draft = new Author(id, WatchInput.Text(name.Text, 40, true), note.Text,
                active.IsChecked == true, Revision: author?.Revision ?? 0)
            {
                Group = WatchInput.Text(group.Text, WatchProtocol.AuthorGroupMaxLength), Priority = (AuthorPriority)priority.SelectedIndex
            };
            await client.SaveAsync(new("author-save", Author: draft), lifetime);
            SavedAccount = id;
            SavedActive = draft.Active;
            CloseAfterSave();
        }, lifetime));
        save.SetResourceReference(StyleProperty, "UiPrimaryButton");
        Finish(Cancel(), save);
        Loaded += (_, _) => (author is null ? account : name).Focus();
    }
}
