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
            account.TextChanged += (_,_) =>
            {
                if (string.IsNullOrWhiteSpace(account.Text)) { lookup.Text=""; return; }
                try { lookup.Text = Duplicate(WatchInput.AccountId(account.Text)) ?? "本地未匹配，当前后台未提供公开昵称核验，请填写显示名称。"; }
                catch(ArgumentException) { lookup.Text="请输入数字账号或雪球主页链接。"; }
            };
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
        Finish(new Button { Content = "取消", IsCancel = true, Margin = new(0, 0, 8, 5), Padding = new(9, 5, 9, 5) }, save);
        Loaded += (_, _) => (author is null ? account : name).Focus();
    }
}
