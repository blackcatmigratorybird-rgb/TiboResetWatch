using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TiboResetWatch;

internal sealed class CountdownGate
{
    internal const int Seconds = 60;
    private double previous;
    internal bool Cancelled { get; private set; }
    private bool consumed;
    internal void Cancel() => Cancelled = true;

    // Do not execute immediately on resume after sleep or a stalled window.
    internal bool Tick(double elapsed)
    {
        if (elapsed < previous || elapsed - previous > 8) Cancel();
        previous = elapsed;
        if (Cancelled || consumed || elapsed < Seconds) return false;
        consumed = true;
        return true;
    }
}

internal partial class CountdownWindow : Window
{
    private readonly Stopwatch watch = new();
    private readonly CountdownGate gate = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly TaskCompletionSource<bool> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<bool> Elapsed => result.Task;
    internal bool Cancelled => gate.Cancelled;

    internal CountdownWindow(OnReset mode, Refill refill)
    {
        InitializeComponent();
        bool power = mode == OnReset.Shutdown;
        string action = power ? "关机" : "关闭窗口";
        Caption.Text = "Codex  ·  " + refill.Before.Label + "已恢复";
        Heading.Text = power ? "电脑即将关机" : "即将关闭 ChatGPT 窗口";
        Usage.Text = $"检测到剩余额度从 {refill.Before.Remaining}% 回升到 {refill.Peak.Remaining}%";
        if (refill.After.Remaining != refill.Peak.Remaining)
            Usage.Text += $"，复核时为 {refill.After.Remaining}%";
        Warning.Text = power ? "请保存所有应用中的工作。Windows 可能会等待未保存的文件处理完毕。"
                             : "Codex 和 ChatGPT 使用同一桌面窗口。请先保存正在进行的工作。";
        CancelAction.Content = "取消" + action;
        Dismiss.Click += (_, _) => Close();
        CancelAction.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => { timer.Stop(); gate.Cancel(); result.TrySetResult(false); };
        ContentRendered += (_, _) => { if (!watch.IsRunning) { watch.Start(); timer.Start(); } };
        Seconds.Text = "60 秒后" + action;
        timer.Tick += (_, _) =>
        {
            double passed = watch.Elapsed.TotalSeconds;
            bool ready = gate.Tick(passed);
            if (gate.Cancelled) { Close(); return; }
            var remaining = Math.Max(0, CountdownGate.Seconds - passed);
            Remaining.ScaleX = remaining / CountdownGate.Seconds;
            Seconds.Text = $"{Math.Ceiling(remaining)} 秒后" + action;
            if (!ready) return;
            timer.Stop();
            Seconds.Text = "正在核对账号，仍可取消";
            result.TrySetResult(true);
        };
    }

    internal void SavePreview(string destination)
    {
        var host = new System.Windows.Controls.Grid();
        Content = null;
        host.Children.Add(Panel);
        host.Measure(new Size(Width, double.PositiveInfinity));
        host.Arrange(new Rect(0, 0, Width, host.DesiredSize.Height));
        host.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(Width * 2), (int)Math.Ceiling(host.ActualHeight * 2), 192, 192, System.Windows.Media.PixelFormats.Pbgra32);
        image.Render(host);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(destination);
        png.Save(file);
    }
}
