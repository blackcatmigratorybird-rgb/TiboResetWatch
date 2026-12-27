using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace TiboResetWatch;

internal sealed record PendingAction(OnReset Choice, Refill Change);

internal sealed class ResetPlan
{
    internal OnReset Choice { get; private set; } = OnReset.Notify;
    internal ResetDetector Detector { get; private set; } = new();
    internal PendingAction? Pending { get; private set; }

    internal void Choose(OnReset choice)
    {
        Pending = null;
        Choice = choice;
        Detector = new ResetDetector();
    }
    internal bool Armed => Choice is OnReset.Close or OnReset.Shutdown;
    internal bool ProfileChanged(Meter reading) => Detector.Last != null && !Detector.Last.SameAs(reading);

    internal Refill? Track(Meter reading, DateTimeOffset time)
    {
        if (Choice == OnReset.Off || Pending != null) return null;
        if (ProfileChanged(reading)) Choose(OnReset.Notify);
        var change = Detector.Observe(reading, time);
        if (change != null && Armed)
        {
            Pending = new PendingAction(Choice, change);
            Choice = OnReset.Notify;
        }
        return change;
    }

    internal void Cancel() => Pending = null;

    internal bool TryFinish(PendingAction pending, Meter? verification, Func<OnReset,bool> execute)
    {
        if (!ReferenceEquals(Pending, pending)) return false;
        Pending = null;
        return verification != null && pending.Change.Matches(verification)
            && pending.Choice is OnReset.Shutdown or OnReset.Close && execute(pending.Choice);
    }
}

internal static class WindowsActions
{
    internal static bool Run(OnReset mode)
    {
        if (mode == OnReset.Close)
        {
            var processes = Process.GetProcessesByName("ChatGPT");
            try
            {
                foreach (var p in processes)
                {
                    try
                    {
                        if (CodexQuota.LocateDesktop(p) != null && p.MainWindowHandle != IntPtr.Zero)
                            return p.CloseMainWindow();
                    }
                    catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                }
            }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        if (mode != OnReset.Shutdown) return false;
        // Countdown happens in our UI. Windows implies /f when /t is positive.
        using var request = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "/s", "/t", "0" }
        });
        return request != null && request.WaitForExit(3000) && request.ExitCode == 0;
    }
}
