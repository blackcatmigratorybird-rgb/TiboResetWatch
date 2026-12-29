using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TiboResetWatch;

internal enum OnReset { Notify, Close, Shutdown, Off }

// Profile is an opaque field from the app server. It is compared only in memory.
internal sealed record Meter(string Profile, string Plan, int Minutes, int Used, long? Next)
{
    internal int Remaining => 100 - Used;
    internal string Label => Minutes == 10080 ? "周额度" : "5 小时额度";
    internal bool SameAs(Meter other) => Profile == other.Profile && Plan == other.Plan && Minutes == other.Minutes;
    internal string ResetText(LocalClock clock)
    {
        if (Next is not long epoch) return "常规重置时间暂未确定";
        var when = DateTimeOffset.FromUnixTimeSeconds(epoch);
        return $"常规重置（{clock.Name}）{clock.Stamp(when)}  {clock.Offset(when)}";
    }
}

// Peak is the recovery actually observed. After is the reading used to confirm
// the cycle and may already show substantially less remaining than Before.
internal sealed record Refill(Meter Before, Meter Peak, Meter After)
{
    internal bool NewWindow => ResetDetector.Advanced(Before, After);

    internal bool Matches(Meter current)
    {
        if (!Before.SameAs(current)) return false;
        if (NewWindow)
        {
            // Bind the action to this particular cycle, not a percentage that
            // has to survive the countdown. Allow minor timestamp jitter.
            if (!ResetDetector.Advanced(Before, current)) return false;
            long shift = current.Next!.Value - After.Next!.Value;
            // At 100%, an estimated end can move forward when work resumes
            // during the 60s countdown. A different later cycle is not valid.
            return Math.Abs(shift) <= 15 ||
                (Peak.Used == 0 && After.Used == 0 && shift is > 0 and <= CountdownGate.Seconds + 45);
        }
        // Some full balances have no end date until the first billable request.
        return ResetDetector.Advanced(Before, current) ||
            (current.Used == 0 && !ResetDetector.Backwards(Before, current));
    }
}

internal sealed class ResetDetector
{
    internal Meter? Last { get; private set; }
    internal const int ConfirmSeconds = 5;
    private static readonly TimeSpan SplitUpdate = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);
    private readonly List<(Meter Reading, DateTimeOffset At)> history = new();
    private Refill? candidate;
    private DateTimeOffset observedAt;
    private DateTimeOffset? confirmedSince;
    internal bool Verifying => candidate != null;

    internal static bool Advanced(Meter old, Meter current) =>
        old.Next is long previous && current.Next > previous + 60;
    internal static bool Backwards(Meter old, Meter current) =>
        old.Next is long previous && current.Next < previous - 15;

    internal static bool Restored(Meter old, Meter current)
    {
        return old.SameAs(current) && current.Remaining > old.Remaining &&
            (Advanced(old, current) || (current.Used == 0 && !Backwards(old, current)));
    }

    private Refill? FindRecovery(Meter reading, DateTimeOffset now)
    {
        if (Last == null) return null;
        if (Restored(Last, reading)) return new Refill(Last, reading, reading);

        // The two fields sometimes update in different responses. Only pair
        // nearby observations from the same account. A timestamp jump alone
        // or a percentage correction alone must never initiate a power action.
        Meter peak = reading;
        for (int i = history.Count - 1; i >= 0; i--)
        {
            var (prior, at) = history[i];
            if (now < at || now - at > SplitUpdate) break;
            if (Advanced(prior, reading) && peak.Remaining > prior.Remaining)
                return new Refill(prior, peak, reading);
            if (prior.Remaining > peak.Remaining) peak = prior;
        }
        return null;
    }

    private void ClearEvidence()
    {
        history.Clear();
        candidate = null;
        confirmedSince = null;
    }

    internal Refill? Observe(Meter reading, DateTimeOffset now)
    {
        bool incompatible = Last != null && (!Last.SameAs(reading) || Backwards(Last, reading));
        if (incompatible || (history.Count != 0 && now < history[^1].At))
        {
            ClearEvidence();
            Last = null;
        }
        Refill? confirmed = null;
        if (candidate is { } signal)
        {
            if (now < observedAt || now - observedAt > MaxAge)
                ClearEvidence();
            else if (signal.Matches(reading))
            {
                // If a full balance was observed before the new timestamp
                // arrived, require another sample of that new window.
                if (!signal.NewWindow && Advanced(signal.Before, reading) && reading.Used != 0)
                {
                    candidate = signal with { After = reading };
                    confirmedSince = now;
                }
                else
                {
                    confirmedSince ??= now;
                    if (now - confirmedSince.Value >= TimeSpan.FromSeconds(ConfirmSeconds))
                    {
                        confirmed = signal with { After = reading };
                        ClearEvidence();
                    }
                }
            }
            else
            {
                // A changed target during confirmation is a different event.
                // A full allowance may be spent before its timestamp arrives.
                if (signal.NewWindow) history.Clear();
                candidate = null;
                confirmedSince = null;
            }
        }
        if (confirmed == null && candidate == null && FindRecovery(reading, now) is { } found)
        {
            candidate = found;
            observedAt = now;
            confirmedSince = now;
        }
        history.RemoveAll(s => now - s.At > SplitUpdate);
        history.Add((reading, now));
        Last = reading;
        return confirmed;
    }

    // A timeout breaks the consecutive-read check, but keep a short-lived
    // recovery observation in case consumption continues while offline.
    internal void Interrupted()
    {
        confirmedSince = null;
    }
}

internal static class CodexQuota
{
    // Resolve only the CLI bundled with the signed Windows ChatGPT package.
    private static string? lastExecutable;
    internal static string? LocateDesktop(Process p)
    {
        try
        {
            if (p.SessionId != Session || !p.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase)) return null;
            var file = p.MainModule?.FileName;
            if (file == null) return null;
            var folder = Directory.GetParent(file);
            var package = folder?.Parent;
            if (folder?.Name != "app" || package == null ||
                !package.Name.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) ||
                !package.Name.EndsWith("_2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(package.Parent?.Name, "WindowsApps", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(package.Parent?.Parent?.Name, "Program Files", StringComparison.OrdinalIgnoreCase)) return null;
            var cli = Path.Combine(folder.FullName, "resources", "codex.exe");
            return File.Exists(cli) ? cli : null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return null; }
    }

    private static readonly int Session = CurrentSession();
    private static int CurrentSession() { using var p = Process.GetCurrentProcess(); return p.SessionId; }

    internal static string? FindCli(bool allowClosed)
    {
        var processes = Process.GetProcessesByName("ChatGPT");
        try
        {
            foreach (var p in processes)
                if (LocateDesktop(p) is string path) return lastExecutable = path;
        }
        finally { foreach (var p in processes) p.Dispose(); }
        return allowClosed && File.Exists(lastExecutable) ? lastExecutable : null;
    }

    private static JsonElement Get(JsonElement parent, string key) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out var value) ? value : default;
    private static string? String(JsonElement parent, string key) =>
        Get(parent, key) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
    internal static Meter? Parse(JsonElement result)
    {
        var profile = String(result, "accountId");
        var codex = Get(Get(result, "rateLimitsByLimitId"), "codex");
        if (codex.ValueKind != JsonValueKind.Object) codex = Get(result, "rateLimits");
        if (String(codex, "limitId") != "codex" || string.IsNullOrWhiteSpace(profile)) return null;
        var plan = String(codex, "planType");
        if (string.IsNullOrWhiteSpace(plan)) return null;

        Meter? shortWindow = null;
        foreach (string key in new[] { "primary", "secondary" })
        {
            var entry = Get(codex, key);
            var window = Get(entry, "windowDurationMins");
            var usage = Get(entry, "usedPercent");
            if (window.ValueKind != JsonValueKind.Number || !window.TryGetInt32(out var minutes) || minutes is not (300 or 10080)) continue;
            if (usage.ValueKind != JsonValueKind.Number || !usage.TryGetInt32(out var used) || used is < 0 or > 100) return null;
            long? next = null;
            var reset = Get(entry, "resetsAt");
            if (reset.ValueKind == JsonValueKind.Number && reset.TryGetInt64(out var timestamp) && timestamp is > 0 and < 253402214400)
                next = timestamp;
            else if (reset.ValueKind != JsonValueKind.Null || used != 0) return null;
            var reading = new Meter(profile, plan, minutes, used, next);
            if (minutes == 10080) return reading;
            shortWindow = reading;
        }
        return shortWindow;
    }

    private static async Task<JsonElement> Reply(Process process, int id, CancellationToken token)
    {
        for (int i = 0; i < 64; i++)
        {
            var line = await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false);
            if (line == null || line.Length > 2_000_000) break;
            using var message = JsonDocument.Parse(line);
            var response = message.RootElement;
            var got = Get(response, "id");
            if (got.ValueKind == JsonValueKind.Number && got.TryGetInt32(out int actual) && actual == id)
                return Get(response, "result").Clone();
        }
        throw new IOException("Codex 未返回额度。");
    }

    // Use a fresh, read-only app-server session. No model turn, credit redemption,
    // local credential reading or TCP listener is involved.
    internal static async Task<Meter?> Read(string executable, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        using var instance = new Process
        {
            StartInfo = new ProcessStartInfo(executable, "app-server --stdio")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = AppContext.BaseDirectory
            }
        };
        token.ThrowIfCancellationRequested();
        if (!instance.Start()) return null;
        try
        {
            instance.BeginErrorReadLine();
            var input = instance.StandardInput;
            input.AutoFlush = true;
            await input.WriteLineAsync("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"tibo_reset_watch","title":"Tibo Reset Watch","version":"1.3.1"}}}""").ConfigureAwait(false);
            if ((await Reply(instance, 1, token).ConfigureAwait(false)).ValueKind != JsonValueKind.Object) return null;
            await input.WriteLineAsync("""{"method":"initialized","params":{}}""").ConfigureAwait(false);
            await input.WriteLineAsync("""{"id":2,"method":"account/rateLimits/read"}""").ConfigureAwait(false);
            return Parse(await Reply(instance, 2, token).ConfigureAwait(false));
        }
        finally
        {
            try
            {
                instance.StandardInput.Close();
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await instance.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
            {
                // Only our short-lived stdio reader, never an existing user process.
                if (!instance.HasExited) instance.Kill();
            }
        }
    }
}
