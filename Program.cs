using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace TiboResetWatch;

internal static class Program
{
    private const string Name = @"Local\TiboResetWatch.";
    [STAThread]
    public static int Main(string[] args)
    {
        var verb = args.Length > 0 ? args[0] : "";
        if (verb == "--test" && args.Length == 2) return Checks.Run(args[1]);
        if (verb == "--stop") { Send("Stop"); return 0; }
        using var single = new Mutex(true, Name + "Main", out bool created);
        if (!created)
        {
            if (verb != "--startup") Send("Show");
            return 0;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var watcher = new Watcher(app, verb);
        return app.Run();
    }

    private static void Send(string command)
    {
        if (EventWaitHandle.TryOpenExisting(Name + command, out var signal))
            using (signal) signal.Set();
    }

    internal static EventWaitHandle Receive(string command) => new(false, EventResetMode.AutoReset, Name + command);
}

internal sealed class Watcher : IDisposable
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    private readonly WatchState state = WatchState.Load();
    private readonly DispatcherTimer timer = new();
    private readonly Forms.NotifyIcon tray = new();
    private readonly Forms.ContextMenuStrip menu = new();
    private readonly Forms.ToolStripMenuItem summary = new() { Enabled = false };
    private readonly Forms.ToolStripMenuItem check = new("检查重置消息");
    private readonly Forms.ToolStripMenuItem startup = new("登录 Windows 时启动");
    private readonly Application app;
    private readonly QuotaMonitor quota;
    private readonly Icon icon = MakeIcon();
    private readonly EventWaitHandle stop = Program.Receive("Stop");
    private readonly EventWaitHandle show = Program.Receive("Show");
    private readonly RegisteredWaitHandle stopListener, showListener;
    private NoticeCard? card;
    private bool busy, disposed, manualRequested, saveFailed;
    private DateTimeOffset? previewEnds;
    private IntPtr previous;
    private bool matched;

    internal Watcher(Application app, string verb)
    {
        this.app = app;
        menu.Items.Add(summary);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("查看最近公告", null, (_, _) => ShowLast());
        check.Click += (_, _) => CheckNews();
        menu.Items.Add(check);
        menu.Items.Add(new Forms.ToolStripSeparator());
        quota = new QuotaMonitor(tray, menu, state);
        menu.Items.Add(new Forms.ToolStripSeparator());
        startup.Click += (_, _) => ToggleStartup();
        menu.Items.Add(startup);
        menu.Items.Add("退出提醒", null, (_, _) => app.Shutdown());
        menu.Opening += (_, _) => UpdateStatus();
        tray.Icon = icon;
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowLast(); };
        tray.Visible = true;
        stopListener = ThreadPool.RegisterWaitForSingleObject(stop, (_, _) => app.Dispatcher.InvokeAsync(app.Shutdown), null, -1, false);
        showListener = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => app.Dispatcher.InvokeAsync(ShowLast), null, -1, false);
        timer.Tick += (_, _) => Tick();
        Microsoft.Win32.SystemEvents.TimeChanged += OnTimeChanged;
        app.Startup += (_, _) =>
        {
            UpdateStatus();
            quota.Start(verb == "--arm-shutdown-once");
            if (verb == "--show") ShowLast();
            else Tick();
        };
    }

    private void OnTimeChanged(object? sender, EventArgs e)
    {
        app.Dispatcher.InvokeAsync(() =>
        {
            if (disposed) return;
            TimeZoneInfo.ClearCachedData();
            UpdateStatus();
            quota.UpdateMenu();
            card?.RefreshTimes();
            Tick();
        });
    }

    private void ToggleStartup()
    {
        try
        {
            if (File.Exists(WatchState.Startup))
            {
                Directory.CreateDirectory(WatchState.Root);
                File.Move(WatchState.Startup, WatchState.Disabled);
            }
            else File.Move(WatchState.Disabled, WatchState.Startup);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { MessageBox.Show("未能切换登录启动，请检查启动文件夹中的 Tibo 额度提醒快捷方式。", "Tibo 额度提醒"); }
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var clock = LocalClock.Current;
        var plan = state.Last.Find(n => n.Phase == Phase.Planned && !n.Expired(DateTimeOffset.UtcNow));
        previewEnds = plan?.Target ?? plan?.DayRange?.End;
        summary.Text = busy ? "正在查询公开公告…" :
            saveFailed ? "未能保存记录，请检查本地目录" :
            state.Failures > 0 ? "上次查询失败，等待重试" :
            state.CheckedAt is { } time ? $"上次查询（{clock.Name}）{clock.Short(time)}  {clock.Offset(time)}" : "等待打开 ChatGPT";
        var next = state.Last.Count > 0 && !busy && state.Failures == 0
            ? Notice.NextSummary(state.Last, clock, DateTimeOffset.UtcNow) + "\n" : "";
        var tip = "Tibo 额度提醒\n" + next + summary.Text;
        tray.Text = tip.Length > 127 ? tip[..127] : tip;
        check.Text = busy ? "检查重置消息（查询中）" : "检查重置消息";
        startup.Checked = File.Exists(WatchState.Startup);
        startup.Enabled = startup.Checked || File.Exists(WatchState.Disabled);
    }

    private bool ChatGptActive()
    {
        var handle = GetForegroundWindow();
        if (handle == IntPtr.Zero) return false;
        if (handle == previous) return matched;
        previous = handle;
        return matched = IsChatGptWindow(handle);
    }

    internal static bool IsChatGptWindow(IntPtr handle)
    {
        GetWindowThreadProcessId(handle, out var id);
        try
        {
            using var process = Process.GetProcessById((int)id);
            return process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    private void Tick()
    {
        if (disposed || busy) return;
        var now = DateTimeOffset.UtcNow;
        if (now >= previewEnds)
        {
            UpdateStatus();
            card?.RefreshTimes();
        }
        if (state.Due(now) && ChatGptActive()) { _ = Refresh(false); return; }
        // Resume foreground checks when the local calendar date changes.
        timer.Interval = state.Due(now) ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);
        timer.Start();
    }

    private void ShowLast()
    {
        if (busy) manualRequested = true;
        else if (state.Due(DateTimeOffset.UtcNow)) { _ = Refresh(true); return; }
        Display(state.View(checking: busy), false);
        if (!timer.IsEnabled) Tick();
    }

    private void CheckNews()
    {
        if (busy || !state.CanFetch(DateTimeOffset.UtcNow)) { ShowLast(); return; }
        _ = Refresh(true);
    }

    private async Task Refresh(bool manual)
    {
        if (disposed || busy) return;
        timer.Stop();
        busy = true;
        manualRequested = manual;
        state.AttemptedAt = DateTimeOffset.UtcNow;
        saveFailed = !state.Save();
        UpdateStatus();
        if (manual) Display(state.View(checking: true), false);
        else card?.Present(state.View(checking: true), true);
        System.Collections.Generic.List<Notice>? fresh = null;
        try
        {
            var snapshots = await News.Fetch(state.Last.Find(n => n.Prior != null));
            if (disposed) return;
            var now = DateTimeOffset.UtcNow;
            if (snapshots.Length == 0) state.Fail(now);
            else fresh = state.Accept(snapshots, now);
        }
        catch (Exception error) when (error is IOException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException or TimeoutException)
        { state.Fail(DateTimeOffset.UtcNow); }
        finally
        {
            busy = false;
            if (!disposed)
            {
                saveFailed = !state.Save();
                UpdateStatus();
                // Closing a manual check dismisses it even if the request is still in flight.
                if (!manualRequested && fresh is { Count: > 0 }) Display(state.View(fresh: fresh), true);
                else card?.Present(state.View(fresh: fresh), !manualRequested);
                Tick();
            }
        }
    }

    private void Display(NoticeView view, bool automatic)
    {
        if (card != null)
        {
            card.Present(view, automatic);
            return;
        }
        card = new NoticeCard(view, automatic);
        card.CheckRequested += CheckNews;
        card.Closed += (_, _) => card = null;
        card.Show();
    }

    private static Icon MakeIcon()
    {
        using var image = new Bitmap(64, 64);
        using var g = Graphics.FromImage(image);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(Color.FromArgb(8, 116, 101));
        g.FillEllipse(bg, 1, 1, 62, 62);
        using var pen = new Pen(Color.White, 5.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawArc(pen, 14, 14, 36, 36, 7, 319);
        g.DrawLines(pen, new System.Drawing.Point[] {new(47, 11), new(47, 22), new(36, 22)});
        g.DrawLines(pen, new System.Drawing.Point[] {new(31, 24), new(31, 34), new(39, 39)});
        var handle = image.GetHicon();
        try { using var raw = Icon.FromHandle(handle); return (Icon)raw.Clone(); }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        disposed = true;
        Microsoft.Win32.SystemEvents.TimeChanged -= OnTimeChanged;
        quota.Dispose();
        timer.Stop();
        stopListener.Unregister(null);
        showListener.Unregister(null);
        stop.Dispose();
        show.Dispose();
        tray.Visible = false;
        tray.Dispose();
        menu.Dispose();
        icon.Dispose();
    }
}
