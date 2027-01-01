using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TiboResetWatch;

internal partial class NoticeCard : Window
{
    private readonly DispatcherTimer timeout = new() { Interval = TimeSpan.FromSeconds(24) };
    private readonly DispatcherTimer cooldown = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DateTimeOffset? clock;
    private NoticeView view;
    private bool transient;
    private int index;
    private Notice? Current => view.Items.Count > 0 ? view.Items[index] : null;
    internal event Action? CheckRequested;

    internal NoticeCard(NoticeView view, bool automatic, DateTimeOffset? clock = null)
    {
        this.view = view;
        this.clock = clock;
        transient = automatic;
        InitializeComponent();
        Present(view, automatic);
        Dismiss.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Post.Click += (_, _) => Open(Current?.XUrl ?? News.Account);
        PriorPost.Click += (_, _) => { if (Current?.Prior is { } prior) Open(News.Account + "/status/" + prior.Id); };
        AccountUsage.Click += (_, _) => Open(News.Usage);
        Credit.Click += (_, _) => Open(Current?.Source == News.Gpt ? News.Gpt : News.Codex);
        Next.Click += (_, _) => { index = (index + 1) % this.view.Items.Count; RefreshPage(); };
        CheckNews.Click += (_, _) =>
        {
            if (!CheckNews.IsEnabled || this.view.Checking) return;
            Pin();
            CheckRequested?.Invoke();
        };
        SizeChanged += (_, _) => Position();
        cooldown.Tick += (_, _) => UpdateButton();
        timeout.Tick += (_, _) => Close();
        Loaded += (_, _) =>
        {
            Position();
            UpdateButton();
            if (transient && !IsMouseOver) timeout.Start();
        };
        MouseEnter += (_, _) => timeout.Stop();
        MouseLeave += (_, _) => { if (transient) timeout.Start(); };
        Closed += (_, _) => { timeout.Stop(); cooldown.Stop(); };
    }
    private void Pin()
    {
        transient = false;
        timeout.Stop();
    }
    internal void Present(NoticeView current, bool automatic)
    {
        if (!automatic) Pin();
        view = current;
        index = 0;
        ResultText.Text = view.Checking ? "正在检查重置消息…" :
            view.Failed ? "查询失败，暂时无法确认" :
            view.NewCount is > 0 ? $"发现 {view.NewCount} 条新消息" :
            view.NewCount == 0 ? "暂无新的重置消息" :
            view.CheckedAt.HasValue ? "最近的重置消息" : "还没有查询记录";
        ResultText.Foreground = new SolidColorBrush(view.Failed && !view.Checking
            ? Color.FromRgb(155, 67, 26) : Color.FromRgb(8, 105, 91));
        RefreshTimes();
    }
    internal void RefreshTimes()
    {
        UpdateButton();
        RefreshPage();
    }
    private void UpdateButton()
    {
        var wait = WatchState.WaitSeconds(view.AttemptedAt, clock ?? DateTimeOffset.UtcNow);
        CheckNews.IsEnabled = !view.Checking && wait == 0;
        CheckLabel.Text = view.Checking ? "正在检查…" : wait > 0 ? $"检查重置消息 · {wait} 秒" : "检查重置消息";
        CheckNews.ToolTip = view.Checking ? "正在获取最新公告" : wait > 0
            ? $"还需 {wait} 秒才可再次联网查询" : "联网检查 Tibo 的最新重置预告和进度";
        if (IsLoaded && !view.Checking && wait > 0) cooldown.Start();
        else cooldown.Stop();
    }
    private void Position()
    {
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - ActualWidth - 4);
        Top = Math.Max(area.Top, area.Bottom - ActualHeight - 4);
    }
    private void Open(string address)
    {
        try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
        catch (Exception) { Detail.Text = "未能打开默认浏览器。请检查浏览器设置。"; }
    }
    private void RefreshPage()
    {
        var now = clock ?? DateTimeOffset.UtcNow;
        var local = LocalClock.Current;
        ZoneLabel.Text = $"·  {local.Name} {local.Offset(now)}";
        ZoneLabel.ToolTip = local.Zone.DisplayName;
        Checked.Text = view.CheckedAt is { } time
            ? (view.Failed || view.Checking ? "上次成功 " : "检查于 ") + local.Checked(time) + local.OffsetIfDifferent(time, now)
            : "查询 Tibo 的公开公告";
        var items = view.Items;
        var current = Current;
        Heading.Text = current?.Title(now) ?? (view.Checking ? "正在获取公告" : view.Failed ? "暂时无法获取公告" : "暂无重置公告");
        if (current is { Phase: Phase.Rolling } && items.Exists(n => n.Phase == Phase.Planned && n.Id == current.Id))
            Heading.Text = "上一轮重置已陆续生效";
        TimeLine.Text = current?.Timing(local, now) ?? (view.Checking ? "正在同步公开来源…" : view.Failed ? "稍后会自动重试" : "未发现新的重置安排");
        NextReset.Text = Notice.NextSummary(items, local, now, "\n");
        NextReset.Visibility = current != null && current.Phase != Phase.Planned ? Visibility.Visible : Visibility.Collapsed;
        var hasPreview = NextReset.Visibility == Visibility.Visible &&
            items.Exists(n => n.Phase == Phase.Planned && !n.Expired(now) && (n.Target != null || n.DayRange != null));
        TimeLine.FontSize = hasPreview ? 13 : TimeLine.Text.Length > 28 ? 16 : 19;
        NextReset.FontSize = hasPreview ? 16 : 13;
        Detail.Text = ((view.Failed || view.Checking) && current != null ? "当前显示的是上次记录。" : "") +
            (current?.Explanation(local, now) ?? "你也可以直接打开 Tibo 的 X 主页，或查看账户的实际额度。");
        Post.Content = current == null ? "打开 Tibo 主页  ↗" : "查看 X 原帖  ↗";
        PriorPost.Visibility = current?.Prior != null ? Visibility.Visible : Visibility.Collapsed;
        Credit.Content = current?.Source == News.Gpt ? "GPT Resets" : "Codex Resets";
        SourceRow.Visibility = current != null ? Visibility.Visible : Visibility.Collapsed;
        SourceStatus.Text = view.Failed || view.Checking ? "·  缓存" : view.Partial ? "·  仅一个来源可用" : "";
        Next.Content = $"下一条  {index + 1}/{items.Count}  ›";
        Next.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }
    internal void SavePreview(string path)
    {
        var host = new System.Windows.Controls.Grid { Resources = Resources };
        Content = null;
        host.Children.Add(Panel);
        host.Measure(new Size(Width, double.PositiveInfinity));
        host.Arrange(new Rect(0, 0, Width, host.DesiredSize.Height));
        host.UpdateLayout();
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(Width * 2), (int)Math.Ceiling(host.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        bmp.Render(host);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var file = File.Create(path);
        png.Save(file);
    }
}
