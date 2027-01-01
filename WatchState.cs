using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TiboResetWatch;

internal sealed record NoticeView(List<Notice> Items, DateTimeOffset? CheckedAt, DateTimeOffset? AttemptedAt,
    bool Failed = false, bool Checking = false, int? NewCount = null, bool Partial = false);

internal sealed class WatchState
{
    private const int CurrentSchema = 2;
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TiboResetWatch");
    private static readonly string FileName = Path.Combine(Root, "state.json");
    internal static readonly string Startup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Tibo 额度提醒.lnk");
    internal static readonly string Disabled = Path.Combine(Root, "startup-off.lnk");
    public DateTimeOffset? CheckedAt { get; set; }
    public DateTimeOffset? AttemptedAt { get; set; }
    public DateTimeOffset? RetryAt { get; set; }
    public int Failures { get; set; }
    public bool MonitorQuota { get; set; } = true;
    public int NoticeSchema { get; set; }
    public string[] Feeds { get; set; } = [];
    public List<Notice> Last { get; set; } = [];
    public List<string> Seen { get; set; } = [];

    internal bool NeedCheck(DateTimeOffset now, LocalClock? clock = null)
    {
        var local = clock ?? LocalClock.Current;
        return CheckedAt is not { } last || (NoticeSchema < CurrentSchema && Last.Count > 0) || local.Day(now) != local.Day(last);
    }
    internal static int WaitSeconds(DateTimeOffset? attempt, DateTimeOffset now)
    {
        if (attempt is not { } start || start > now) return 0;
        return Math.Max(0, (int)Math.Ceiling(65 - (now - start).TotalSeconds));
    }
    internal bool CanFetch(DateTimeOffset now) => WaitSeconds(AttemptedAt, now) == 0;
    internal NoticeView View(bool checking = false, List<Notice>? fresh = null)
    {
        // A new confirmation should be visible even if there is an older pending schedule.
        var cards = fresh is { Count: > 0 } ? fresh.Concat(Last).DistinctBy(n => n.Key).ToList() : Last;
        return new NoticeView(cards, CheckedAt, AttemptedAt, Failures > 0, checking, fresh?.Count, Feeds.Length == 1);
    }
    internal bool Due(DateTimeOffset now) => (NeedCheck(now) || Failures > 0) && !(RetryAt > now) && CanFetch(now);

    internal void Fail(DateTimeOffset now)
    {
        Failures = Math.Min(Failures + 1, 3);
        RetryAt = now.AddMinutes(Failures switch { 1 => 2, 2 => 5, _ => 15 });
    }

    internal List<Notice> Accept(Snapshot[] snapshots, DateTimeOffset now)
    {
        var first = !CheckedAt.HasValue;
        var current = News.Combine(snapshots, now);
        var fresh = new List<Notice>();
        foreach (var n in current)
        {
            if (Seen.Contains(n.Key)) continue;
            Seen.Add(n.Key);
            // A pending deadline is useful immediately. Do not replay old completed rounds on installation.
            if (n.Phase == Phase.Planned)
            {
                if (!n.Expired(now) && (n.Target != null || n.DayRange != null || n.Posted > now.AddHours(-24))) fresh.Add(n);
            }
            else if (n.Posted > now.AddDays(-3) && (!first || n.Posted > now.AddHours(-3)))
                fresh.Add(n);
        }
        Seen = Seen.TakeLast(120).ToList();
        Last = current;
        NoticeSchema = CurrentSchema;
        Feeds = snapshots.Select(s => s.Feed).ToArray();
        CheckedAt = now;
        Failures = 0;
        RetryAt = null;
        return fresh;
    }

    internal static WatchState FromJson(string json)
    {
        var state = JsonSerializer.Deserialize<WatchState>(json);
        static bool ValidId(string? id) => id is { Length: >= 15 and <= 22 } && id.All(char.IsAsciiDigit);
        if (state?.Seen == null || state.Last == null || !state.Last.All(n => n != null && ValidId(n.Id) &&
            (n.Prior == null || ValidId(n.Prior.Id)))) return new WatchState();
        // Old snapshots do not record whether a predicted time was a day boundary.
        // Refetch once, retaining the cooldown, user preferences and deduplication.
        if (state.NoticeSchema == 0 && state.Last.Count > 0)
        {
            state.Last.Clear();
            state.Feeds = [];
            state.CheckedAt = null;
        }
        return state;
    }

    internal static WatchState Load()
    {
        try
        {
            return FromJson(File.ReadAllText(FileName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new WatchState();
    }

    internal bool Save()
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(FileName + ".tmp", JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(FileName + ".tmp", FileName, true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
