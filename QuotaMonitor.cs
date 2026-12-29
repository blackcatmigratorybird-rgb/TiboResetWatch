using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace TiboResetWatch;

// Separate from the public news feed. No web announcement can trigger a power action.
internal sealed class QuotaMonitor : IDisposable
{
    private readonly WatchState state;
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ToolStripMenuItem usage = new() { Enabled = false };
    private readonly Forms.ToolStripMenuItem latest = new() { Enabled = false };
    private readonly Forms.ToolStripMenuItem mode = new();
    private readonly Forms.ToolStripMenuItem cancel = new();
    private readonly Forms.ToolStripMenuItem refresh = new("重新读取我的额度");
    private readonly Dictionary<OnReset,Forms.ToolStripMenuItem> choices = new();
    private readonly DispatcherTimer poll = new();
    private readonly ResetPlan plan = new();
    private readonly CancellationTokenSource ending = new();
    private readonly string statusFile = Path.Combine(WatchState.Root, "quota-status.json");
    private CountdownWindow? countdown;
    private DateTimeOffset? lastRead;
    private bool busy, disposed;
    private int changes, failures;
    private string issue = "";
    internal const int ArmedSeconds = 15;
    internal const int NotifySeconds = 60;

    internal static TimeSpan Delay(bool armed, bool verifying, int failures, TimeSpan work)
    {
        if (failures > 0) return TimeSpan.FromSeconds(failures switch { 1 => 15, 2 => 30, _ => 60 });
        if (verifying) return TimeSpan.FromSeconds(ResetDetector.ConfirmSeconds);
        // Aim for a start-to-start interval without overlapping server processes.
        double period = armed ? ArmedSeconds : NotifySeconds;
        return TimeSpan.FromSeconds(Math.Max(5, period - work.TotalSeconds));
    }

    internal QuotaMonitor(Forms.NotifyIcon tray, Forms.ContextMenuStrip menu, WatchState state)
    {
        this.tray = tray;
        this.state = state;
        menu.Items.Add(usage);
        menu.Items.Add(latest);
        menu.Items.Add(mode);
        AddChoice(OnReset.Notify, "仅提醒");
        AddChoice(OnReset.Close, "关闭 ChatGPT 窗口一次");
        AddChoice(OnReset.Shutdown, "关机一次…");
        mode.DropDownItems.Add(new Forms.ToolStripSeparator());
        AddChoice(OnReset.Off, "停止监测账号额度");
        menu.Items.Add(cancel);
        cancel.Click += (_, _) => Select(OnReset.Notify);
        menu.Items.Add(refresh);
        refresh.Click += (_, _) => _ = Poll();
        poll.Tick += (_, _) => _ = Poll();
        menu.Opening += (_, _) => UpdateMenu();
    }

    internal void Start(bool once)
    {
        plan.Choose(once ? OnReset.Shutdown : state.MonitorQuota ? OnReset.Notify : OnReset.Off);
        if (once && !state.MonitorQuota) { state.MonitorQuota = true; state.Save(); }
        UpdateMenu();
        _ = Poll();
    }

    private void AddChoice(OnReset choice, string label)
    {
        var item = new Forms.ToolStripMenuItem(label);
        choices[choice] = item;
        item.Click += (_, _) =>
        {
            if (plan.Choice == choice && countdown == null) return;
            if (choice is OnReset.Close or OnReset.Shutdown)
            {
                string description = choice == OnReset.Shutdown
                    ? "下次确认额度重置后，电脑将在 60 秒倒计时结束后关机。请保存工作，避免影响其他应用。"
                    : "下次确认额度重置后，将在 60 秒倒计时结束后请求关闭 Codex 所在的 ChatGPT 窗口。";
                if (MessageBox.Show(description + "\n\n只执行一次，倒计时期间可以取消。确定启用吗？",
                    "额度重置后操作", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            }
            Select(choice);
        };
        mode.DropDownItems.Add(item);
    }

    private void Select(OnReset choice)
    {
        changes++;
        plan.Choose(choice);
        if (countdown is { IsVisible: true } active) active.Close();
        poll.Stop();
        state.MonitorQuota = choice != OnReset.Off;
        state.Save(); // Saves the monitor preference only, never arms on a later login.
        issue = "";
        lastRead = null;
        failures = 0;
        UpdateMenu();
        SaveStatus();
        if (!busy && choice != OnReset.Off) _ = Poll();
    }

    private static string Name(OnReset choice) => choice switch
    {
        OnReset.Close => "关闭窗口一次",
        OnReset.Shutdown => "关机一次",
        OnReset.Notify => "仅提醒",
        _ => "已停用"
    };

    internal void UpdateMenu()
    {
        var clock = LocalClock.Current;
        var meter = plan.Detector.Last;
        var action = plan.Pending?.Choice ?? plan.Choice;
        bool on = action != OnReset.Off;
        usage.Text = meter == null ? (on ? "Codex · 等待读取额度" : "Codex · 额度监测已停用")
            : $"Codex · {meter.Label}剩余 {meter.Remaining}%   {clock.At(lastRead!.Value):HH:mm:ss}";
        latest.Text = issue != "" ? issue : plan.Pending != null ? "已确认重置，等待倒计时" :
            plan.Detector.Verifying ? "检测到额度变化，正在复核" :
            meter != null ? meter.ResetText(clock) : "等待 ChatGPT 启动";
        latest.Visible = on;
        mode.Text = "额度重置后  ·  " + Name(action) + (plan.Armed ? $"（约 {ArmedSeconds} 秒检查）" : "");
        foreach (var pair in choices) pair.Value.Checked = pair.Key == action;
        cancel.Visible = plan.Armed || plan.Pending != null;
        cancel.Text = action == OnReset.Shutdown ? "取消本次自动关机" : "取消本次自动关闭";
        refresh.Visible = on;
        refresh.Enabled = !busy && (lastRead == null || DateTimeOffset.UtcNow - lastRead >= TimeSpan.FromSeconds(10));
    }

    // Diagnostic snapshot only. Never read back as an instruction or a baseline.
    private void SaveStatus()
    {
        if (disposed) return;
        try
        {
            Directory.CreateDirectory(WatchState.Root);
            var snapshot = new {
                processId = Environment.ProcessId, mode = (plan.Pending?.Choice ?? plan.Choice).ToString(),
                lastSuccess = lastRead, windowMinutes = plan.Detector.Last?.Minutes,
                checkingReset = plan.Detector.Verifying, countingDown = plan.Pending != null, issue,
                intervalSeconds = plan.Armed ? ArmedSeconds : plan.Choice == OnReset.Off ? 0 : NotifySeconds,
                nextDelaySeconds = poll.IsEnabled ? (double?)Math.Round(poll.Interval.TotalSeconds, 2) : null
            };
            File.WriteAllText(statusFile + ".tmp", JsonSerializer.Serialize(snapshot));
            File.Move(statusFile + ".tmp", statusFile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Notify(string title, string body)
    {
        if (!disposed) tray.ShowBalloonTip(8000, title, body, Forms.ToolTipIcon.Info);
    }

    private async Task<Meter?> Read(bool allowClosed)
    {
        try
        {
            var cli = CodexQuota.FindCli(allowClosed);
            if (cli == null) { issue = "等待 ChatGPT 启动"; return null; }
            var value = await CodexQuota.Read(cli, ending.Token);
            if (value != null) { issue = ""; return value; }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException
                                   or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { }
        issue = "额度读取失败，将自动重试";
        return null;
    }

    private async Task Poll()
    {
        if (disposed || busy || plan.Choice == OnReset.Off) return;
        poll.Stop();
        busy = true;
        int version = changes;
        var elapsed = Stopwatch.StartNew();
        try
        {
            var meter = await Read(plan.Armed);
            if (disposed || version != changes) return;
            if (meter == null) { failures++; plan.Detector.Interrupted(); return; }
            failures = 0;
            if (plan.Armed && plan.ProfileChanged(meter))
                Notify("已取消自动操作", "当前账号、套餐或额度周期发生变化，已恢复为仅提醒。");
            lastRead = DateTimeOffset.UtcNow;
            var refill = plan.Track(meter, lastRead.Value);
            if (refill == null) return;
            if (plan.Pending is not { } pending)
            {
                Notify("Codex 额度已恢复", $"{meter.Label}剩余从 {refill.Before.Remaining}% 回升至 {refill.Peak.Remaining}%，复核时为 {meter.Remaining}%。");
                return;
            }
            await CountDown(pending, version);
        }
        finally
        {
            busy = false;
            if (!disposed)
            {
                UpdateMenu();
                if (plan.Choice != OnReset.Off)
                {
                    poll.Interval = version != changes ? TimeSpan.FromSeconds(1) :
                        Delay(plan.Armed, plan.Detector.Verifying, failures, elapsed.Elapsed);
                    poll.Start();
                }
                SaveStatus();
            }
        }
    }

    private async Task CountDown(PendingAction pending, int version)
    {
        try
        {
            var window = new CountdownWindow(pending.Choice, pending.Change);
            countdown = window;
            window.Show();
            UpdateMenu();
            SaveStatus();
            if (!await window.Elapsed || disposed || changes != version) return;
            var verifyStarted = Stopwatch.StartNew();
            var current = await Read(true);
            if (disposed || changes != version || window.Cancelled || !window.IsVisible) return;
            if (verifyStarted.Elapsed > TimeSpan.FromSeconds(45) ||
                !plan.TryFinish(pending, current, WindowsActions.Run))
                Notify("自动操作已停止", "额度复核或系统操作未通过，已恢复为仅提醒。");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        { Notify("未执行自动操作", "无法完成本次操作，已恢复为仅提醒。"); }
        finally
        {
            plan.Cancel();
            if (countdown is { IsVisible: true }) countdown.Close();
            countdown = null;
        }
    }

    public void Dispose()
    {
        disposed = true;
        plan.Cancel();
        poll.Stop();
        ending.Cancel();
        ending.Dispose();
        if (countdown is { IsVisible: true }) countdown.Close();
        try { File.Delete(statusFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
