using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace TiboResetWatch;

internal enum Phase { Planned, Rolling, Complete, Banked, Update, Delayed, Cancelled, Observed }

internal sealed record Notice(string Id, Phase Phase, DateTimeOffset Posted, DateTimeOffset? Target,
    bool Deadline, string Source, bool Uncertain = false, bool PlusConfirmed = false, PacificDay? DayRange = null)
{
    public string XUrl => "https://x.com/thsottiaux/status/" + Id;
    public string Key => $"{Id}/{Phase}/{Target?.ToUnixTimeSeconds()}/{Deadline}/{Uncertain}" +
        (DayRange is { } day ? $"/day/{day.Start.ToUnixTimeSeconds()}" : "");
    public bool Expired(DateTimeOffset now) => Phase == Phase.Planned && (Target ?? DayRange?.End) <= now;
    public string Title(DateTimeOffset now) => Phase switch
    {
        Phase.Planned when DayRange != null && Expired(now) => "预告日期已过，等待确认",
        Phase.Planned when Expired(now) => "预告时间已到，等待确认",
        Phase.Planned when Uncertain => "有新预告，时间待核实",
        Phase.Planned when DayRange != null => "已预告重置，时间未定",
        Phase.Planned => "下一次额度重置",
        Phase.Rolling => "重置正在分批生效",
        Phase.Complete => PlusConfirmed ? "Tibo 已确认 Plus 重置" : "Tibo 已确认重置",
        Phase.Banked => "可领取的重置有新消息",
        Phase.Delayed => "额度重置已延期",
        Phase.Cancelled => "本次重置已取消",
        Phase.Observed => "第三方记录了重置进度",
        _ => "Tibo 更新了重置消息"
    };
    internal string Timing(LocalClock clock, DateTimeOffset now)
    {
        if (DayRange != null) return DayRange.Display(clock, now);
        if (Target is { } when)
            return "预计 " + clock.Stamp(when) + (Deadline ? " 前" : "") + clock.OffsetIfDifferent(when, now);
        var prefix = Phase == Phase.Observed ? "记录时间 " : Phase == Phase.Planned ? "预告发布于 " : "公告发布于 ";
        return prefix + clock.Stamp(Posted) + clock.OffsetIfDifferent(Posted, now);
    }
    public string Explanation(DateTimeOffset now) => Phase switch
    {
        Phase.Planned when DayRange != null => "原帖只说“明天”。若按美国太平洋时间理解，对应上面的本地日期范围。",
        Phase.Planned when Expired(now) => "尚未查到这轮重置的完成公告。请以账户用量页为准。",
        Phase.Planned when Uncertain => "两个来源给出的时间不同，请查看 Tibo 的原帖。",
        Phase.Planned when Target == null => "公开记录里没有可核实的具体时刻，请以原帖为准。",
        Phase.Planned when Deadline => "可能提前重置，实际到账请查看账户用量。",
        Phase.Planned => "这是预计重置时间。实际到账请查看账户用量。",
        Phase.Rolling => "部分账户可能已更新，各账户的到账时间可能不同。",
        Phase.Complete => "以上是公告发布时间，实际到账请查看账户用量。",
        Phase.Observed => "这是跟踪网站的记录时间。请查看个人用量，确认自己的额度是否已恢复。",
        Phase.Banked => "请在用量页核对领取条件和有效期。领取前额度不会自动恢复。",
        Phase.Delayed or Phase.Cancelled => "原定时间有变动，请查看 Tibo 的最新说明。",
        _ => "请查看原帖，确认重置的时间和适用范围。"
    };
}

internal sealed record Snapshot(string Feed, List<Notice> Notices);

internal static class News
{
    public const string Codex = "https://codex-resets.com/";
    public const string Gpt = "https://gpt-resets.com/";
    public const string Usage = "https://chatgpt.com/codex/settings/usage";
    public const string Account = "https://x.com/thsottiaux";
    private static readonly HttpClient Http = new(new HttpClientHandler {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(16), MaxResponseContentBufferSize = 256 * 1024 };

    public static async Task<Snapshot[]> Fetch()
    {
        var results = await Task.WhenAll(Read(Codex), Read(Gpt));
        return results.OfType<Snapshot>().ToArray();
    }

    private static async Task<Snapshot?> Read(string feed)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, feed + "api/v1/status");
            request.Headers.UserAgent.ParseAdd("TiboResetWatch/1.3");
            using var reply = await Http.SendAsync(request);
            if (!reply.IsSuccessStatusCode) return null;
            return Parse(await reply.Content.ReadAsStringAsync(), feed, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        { return null; }
    }

    private static JsonElement Get(this JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;
    private static string Str(this JsonElement node, string name) =>
        node.Get(name).ValueKind == JsonValueKind.String ? node.Get(name).GetString()! : "";
    private static DateTimeOffset? Date(this JsonElement node, string name) =>
        DateTimeOffset.TryParse(node.Str(name), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;

    // Read only published notices. In particular, active_watch and forecast are predictions.
    internal static Snapshot? Parse(string json, string feed, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var data = root.Get("data");
        var generated = root.Get("meta").Date("generated_at");
        if (data.ValueKind != JsonValueKind.Object || data.Get("latest_reset").ValueKind == JsonValueKind.Undefined
            || data.Get("scheduled_reset").ValueKind == JsonValueKind.Undefined
            || generated == null || generated < now.AddHours(-6) || generated > now.AddMinutes(10)) return null;

        var list = new List<Notice>();
        foreach (bool planned in new[] { true, false })
        {
            var item = data.Get(planned ? "scheduled_reset" : "latest_reset");
            if (item.ValueKind != JsonValueKind.Object) continue;
            var source = item.Get("source");
            var url = source.Str("url") is { Length: > 0 } link ? link : item.Str("tweet_url");
            var match = Regex.Match(url, @"^https://(?:www\.)?(?:x|twitter)\.com/thsottiaux/status/([0-9]{15,22})(?:[/?#].*)?$", RegexOptions.IgnoreCase);
            if (!match.Success || item.Get("announced").ValueKind == JsonValueKind.False) continue;
            var id = match.Groups[1].Value;
            var posted = item.Date("announced_at") ?? item.Date("confirmed_at") ?? item.Date("observed_at");
            if (posted is null || posted > now.AddMinutes(10)) continue;
            var words = item.Str("text").ToLowerInvariant();
            var status = item.Str("status").ToLowerInvariant();
            if (words.Length is 0 or > 15000) continue;
            var target = planned ? item.Date("scheduled_for") : null;
            PacificDay? dayRange = null;
            Phase phase;
            if (status is "canceled" or "cancelled" || Regex.IsMatch(words, @"\breset (?:is |has been )?cancel(?:l)?ed\b"))
                phase = Phase.Cancelled;
            else if (status is "postponed" or "delayed" || Regex.IsMatch(words, @"\breset (?:is |has been )?(delayed|postponed)\b"))
                phase = Phase.Delayed;
            else if (planned)
            {
                if (status is not ("pending" or "scheduled" or "awaiting_confirmation")) continue;
                // Trackers sometimes put a day boundary in scheduled_for even
                // when the post never specifies a clock time.
                if (!Regex.IsMatch(words, @"\b(?:\d{1,2}(?::[0-5]\d)?\s*(?:[ap]\.?m|pst|pdt|pt|utc|gmt)|\d{1,2}:[0-5]\d|noon|midnight|in \d+ (?:minutes?|hours?))\b"))
                {
                    target = null;
                    if (Regex.IsMatch(words, @"\btomorrow\b") && !words.Contains("day after tomorrow")
                        && item.Date("announced_at") is { } published)
                        dayRange = PacificDay.Tomorrow(published);
                }
                if (target < posted || target > now.AddDays(90)) continue;
                phase = Phase.Planned;
            }
            else if (source.Str("type") == "observed") phase = Phase.Observed;
            else if (item.Str("reset_type") == "banked") phase = Phase.Banked;
            else if (Regex.IsMatch(words, @"\b(mostly propagated|rolling out|propagating|started rolling|starting to roll|still rolling|partially propagated)\b"))
                phase = Phase.Rolling;
            else if (Regex.IsMatch(words, @"\breset\b[^.!?]{0,85}\bbut done now\b(?!\?)")) phase = Phase.Complete;
            else if (!Regex.IsMatch(words, @"\b(not|isn.t|hasn.t|haven.t|will be|won.t|almost|nearly|yet)\b.{0,35}\b(done|complete|landed|reset|back|live|100)")
                && Regex.IsMatch(words, @"\b(back to 100%|reset (?:is |has |has been )?(?:done|complete[d]?|live|landed|finished)\b|all done\b|fully propagated\b|we.ve reset\b|we (?:have |just )reset\b|limits (?:have been |were )reset\b)"))
                phase = Phase.Complete;
            else phase = Phase.Update;
            var deadline = target != null && Regex.IsMatch(words, @"\b(by|before|no later than|at the latest|eod|end of day)\b");
            list.Add(new Notice(id, phase, posted.Value, phase == Phase.Planned ? target : null, deadline, feed,
                PlusConfirmed: phase == Phase.Complete && Regex.IsMatch(words, @"\bplus reset\b"), DayRange: dayRange));
        }
        return new Snapshot(feed, list);
    }

    internal static List<Notice> Combine(IEnumerable<Snapshot> snapshots, DateTimeOffset now)
    {
        var all = snapshots.SelectMany(x => x.Notices).OrderByDescending(x => x.Posted).ToList();
        var progress = all.FirstOrDefault(n => n.Phase != Phase.Planned);
        var schedule = all.FirstOrDefault(n => n.Phase == Phase.Planned);
        var result = new List<Notice>();
        // The same post can confirm one round and preview the next. One feed may
        // record the later collection time instead of the original post time.
        if (progress != null && schedule?.Id == progress.Id && schedule.Posted < progress.Posted)
            progress = progress with { Posted = schedule.Posted };
        if (schedule != null)
        {
            var same = all.Where(n => n.Id == schedule.Id && n.Phase == Phase.Planned).ToList();
            var targets = same.Where(n => n.Target != null).Select(n => n.Target).Distinct().ToArray();
            var dates = same.Where(n => n.DayRange != null).Select(n => n.DayRange).Distinct().ToArray();
            var conflict = targets.Length + dates.Length > 1;
            schedule = schedule with {
                Target = conflict ? null : targets.FirstOrDefault(), DayRange = conflict ? null : dates.FirstOrDefault(),
                Deadline = !conflict && same.Any(n => n.Deadline), Uncertain = conflict
            };
            bool superseded = progress != null && progress.Posted >= schedule.Posted
                && (progress.Phase is Phase.Cancelled or Phase.Delayed ||
                   (progress.Id != schedule.Id && progress.Phase is Phase.Rolling or Phase.Complete));
            if (!superseded && (schedule.Target ?? schedule.DayRange?.End ?? schedule.Posted) > now.AddDays(-1)) result.Add(schedule);
        }
        if (progress != null && !(schedule?.Id == progress.Id && progress.Phase == Phase.Update)) result.Add(progress);
        return result;
    }
}
