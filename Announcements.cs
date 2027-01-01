using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TiboResetWatch;

internal enum Phase { Planned, Rolling, Complete, Banked, Update, Delayed, Cancelled, Observed }

internal sealed record PriorPlan(string Id, DateTimeOffset At, bool Deadline, bool Approximate);

internal sealed record Notice(string Id, Phase Phase, DateTimeOffset Posted, DateTimeOffset? Target,
    bool Deadline, string Source, bool Uncertain = false, bool PlusConfirmed = false, ResetDay? DayRange = null,
    bool Approximate = false, bool AssumedPacific = false, DateTimeOffset? RecordedAt = null, PriorPlan? Prior = null)
{
    public string XUrl => "https://x.com/thsottiaux/status/" + Id;
    public string Key => $"{Id}/{Phase}/{Target?.ToUnixTimeSeconds()}/{Deadline}/{Uncertain}" +
        (DayRange is { } day ? $"/day/{day.Start.ToUnixTimeSeconds()}" : "") + (Approximate ? "/approx" : "");
    public bool Expired(DateTimeOffset now) => Phase == Phase.Planned && (Target ?? DayRange?.End) <= now;
    public string Title(DateTimeOffset now) => Phase switch
    {
        Phase.Planned when DayRange != null && Expired(now) => "预告日期已过，等待确认",
        Phase.Planned when Expired(now) => "预告时间已到，等待确认",
        Phase.Planned when Uncertain => "下一次重置 · 时间待核实",
        Phase.Planned when DayRange != null => Deadline ? "下一次重置 · 最晚日期范围" : "下一次重置 · 预计范围",
        Phase.Planned when Target == null => "下一次重置 · 时间待定",
        Phase.Planned when Deadline => "下一次重置 · 最晚时间",
        Phase.Planned when Approximate || AssumedPacific => "下一次重置 · 预计时间",
        Phase.Planned => "下一次重置 · 已明确预告",
        Phase.Rolling => "重置正在分批生效",
        Phase.Complete => PlusConfirmed ? "Tibo 已确认 Plus 重置" : "Tibo 已确认本轮重置",
        Phase.Banked => "可领取的重置有新消息",
        Phase.Delayed => "额度重置已延期",
        Phase.Cancelled => "本次重置已取消",
        Phase.Observed => "第三方记录了重置进度",
        _ => "Tibo 更新了重置消息"
    };
    internal string Timing(LocalClock clock, DateTimeOffset now)
    {
        string Time(DateTimeOffset at) => clock.Stamp(at) + clock.OffsetIfDifferent(at, now);
        if (DayRange != null) return DayRange.Display(clock, now);
        if (Target is { } when)
            return (Phase == Phase.Complete ? AssumedPacific ? "推算 " : "重置于 " : "") +
                Time(when) + (Deadline ? " 前" : Approximate ? " 左右" : "");
        if (Phase == Phase.Planned) return Uncertain ? "来源给出的时间不一致" : "尚无可核实的重置时间";
        if (Prior is { } plan)
            return "原预告 " + Time(plan.At) + (plan.Deadline ? " 前" : plan.Approximate ? " 左右" : "");
        if (RecordedAt is { } recorded) return "第三方记录 " + Time(recorded);
        if (Phase is Phase.Complete or Phase.Rolling or Phase.Update) return "本轮具体时刻未公布";
        return (Phase == Phase.Observed ? "记录时间 " : "公告发布于 ") + Time(Posted);
    }
    internal string Explanation(LocalClock clock, DateTimeOffset now)
    {
        string Short(DateTimeOffset at) => clock.Short(at) + clock.OffsetIfDifferent(at, now);
        string basis = AssumedPacific ? "原帖未注明时区，按美国太平洋时间推算。" : "";
        return Phase switch
        {
            Phase.Planned when Expired(now) => "尚未查到这轮重置的完成公告。请以账户用量页为准。",
            Phase.Planned when Uncertain => "请查看 Tibo 的原帖，等待时间核实。",
            Phase.Planned when DayRange is { } day => $"原帖说“{day.Label}”，按{day.ZoneName}的整天换算。\n具体重置时刻尚未公布。",
            Phase.Planned when Target == null => $"预告发布于 {Short(Posted)}，具体时间请以原帖为准。",
            Phase.Planned when Deadline => basis + "这是预告的最晚时间，可能提前重置。",
            Phase.Planned => basis + "实际到账时间请查看个人用量。",
            Phase.Rolling => $"进度公告发布于 {Short(Posted)}，各账户到账时间可能不同。",
            Phase.Complete => basis + (Prior != null && RecordedAt is { } at ? $"第三方记录 {Short(at)}，" : "") +
                $"确认公告 {Short(Posted)}。\n实际到账时间请查看个人用量。",
            Phase.Observed => "这是跟踪网站的记录时间。请查看个人用量，确认自己的额度是否已恢复。",
            Phase.Banked => "请在用量页核对领取条件和有效期。领取前额度不会自动恢复。",
            Phase.Delayed or Phase.Cancelled => "原定时间有变动，请查看 Tibo 的最新说明。",
            _ => $"公告发布于 {Short(Posted)}，请查看原帖核对重置进度。"
        };
    }

    internal static string NextSummary(List<Notice> notices, LocalClock clock, DateTimeOffset now, string separator = "  ")
    {
        var plan = notices.Find(n => n.Phase == Phase.Planned);
        if (plan == null) return "下一次重置时间尚未公布";
        if (plan.Expired(now)) return "预告时间已过，等待重置确认";
        if (plan.Uncertain || (plan.Target == null && plan.DayRange == null)) return plan.Title(now);
        var prefix = plan.Deadline ? "下一次最晚" : plan.DayRange != null ? "下一次预计范围" :
            plan.Approximate || plan.AssumedPacific ? "下一次预计" : "下一次重置";
        return prefix + separator + plan.Timing(clock, now);
    }
}

internal sealed record Promise(string Id, DateTimeOffset Posted, DateTimeOffset ResetDate);
internal sealed record Snapshot(string Feed, List<Notice> Notices, Promise? Related = null);

internal static class News
{
    public const string Codex = "https://codex-resets.com/";
    public const string Gpt = "https://gpt-resets.com/";
    public const string Usage = "https://chatgpt.com/codex/settings/usage";
    public const string Account = "https://x.com/thsottiaux";
    private static readonly HttpClient Http = new(new HttpClientHandler {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(16), MaxResponseContentBufferSize = 256 * 1024 };

    public static async Task<Snapshot[]> Fetch(Notice? previous = null)
    {
        var results = await Task.WhenAll(Read(Codex), Read(Gpt, previous));
        return results.OfType<Snapshot>().ToArray();
    }

    private static async Task<string?> Download(string url, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("TiboResetWatch/1.3");
        using var reply = await Http.SendAsync(request, token);
        return reply.IsSuccessStatusCode ? await reply.Content.ReadAsStringAsync(token) : null;
    }

    private static async Task<Snapshot?> Read(string feed, Notice? previous = null)
    {
        Snapshot? snapshot = null;
        try
        {
            if (await Download(feed + "api/v1/status") is not { } json) return null;
            snapshot = Parse(json, feed, DateTimeOffset.UtcNow);
            // GPT Resets lists the related post ID in JSON, but quotes its time
            // only on the corresponding public detail page. Keep this optional.
            if (snapshot?.Related is { } promise)
            {
                var index = snapshot.Notices.FindIndex(n => n.Phase == Phase.Complete && n.Id == previous?.Id);
                if (index >= 0 && previous?.Prior is { } prior && prior.Id == promise.Id)
                {
                    snapshot.Notices[index] = snapshot.Notices[index] with { Prior = prior };
                    return snapshot;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var date = promise.ResetDate.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (await Download(Gpt + "resets/" + date, timeout.Token) is { } html)
                    ReadPriorPlan(snapshot, html);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        { /* Missing optional context must not discard the confirmation. */ }
        return snapshot;
    }

    internal static void ReadPriorPlan(Snapshot snapshot, string html)
    {
        if (snapshot.Related is not { } promise) return;
        int index = snapshot.Notices.FindIndex(n => n.Phase == Phase.Complete);
        if (index < 0) return;
        var notice = snapshot.Notices[index];
        var marker = $"<blockquote cite=\"{Account}/status/{promise.Id}\">";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0 || !html.Contains($"cite=\"{notice.XUrl}\"", StringComparison.Ordinal)) return;
        start += marker.Length;
        var end = html.IndexOf("</blockquote>", start, StringComparison.Ordinal);
        if (end <= start || end - start > 15000) return;
        var text = WebUtility.HtmlDecode(html[start..end]).ToLowerInvariant();
        if (PostTime.Preview(text, true) is not { } clause) return;
        var plan = PostTime.Read(clause, promise.Posted);
        if (plan.Target is not { } target || target < promise.Posted || target > notice.Posted.AddHours(24)) return;
        snapshot.Notices[index] = notice with {
            Prior = new PriorPlan(promise.Id, target, plan.Deadline, plan.Approximate || plan.AssumedPacific)
        };
    }

    private static JsonElement Get(this JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) ? value : default;
    private static string Str(this JsonElement node, string name) =>
        node.Get(name).ValueKind == JsonValueKind.String ? node.Get(name).GetString()! : "";
    private static DateTimeOffset? Date(this JsonElement node, string name) =>
        DateTimeOffset.TryParse(node.Str(name), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value) ? value : null;

    private static string? PostId(string url)
    {
        var match = Regex.Match(url, @"^https://(?:www\.)?(?:x|twitter)\.com/thsottiaux/status/([0-9]{15,22})(?:[/?#].*)?$", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : null;
    }

    // The GPT scheduled feed sometimes has only observed_at. Use the creation
    // time in a matching X post ID, never the tracker's collection day.
    private static DateTimeOffset? PostDate(string id, DateTimeOffset observed)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return null;
        var date = DateTimeOffset.FromUnixTimeMilliseconds((value >> 22) + 1288834974657L);
        return date <= observed.AddMinutes(10) && date >= observed.AddDays(-7) ? date : null;
    }

    private static Promise? RelatedPromise(JsonElement item, DateTimeOffset posted)
    {
        var related = item.Get("related");
        if (related.ValueKind != JsonValueKind.Array) return null;
        foreach (var entry in related.EnumerateArray())
        {
            if (entry.Str("role") == "promise" && PostId(entry.Str("url")) is { } id && entry.Str("id") == id &&
                entry.Date("announced_at") is { } earlier && earlier < posted && earlier >= posted.AddDays(-7))
                return new Promise(id, earlier, item.Date("announced_at") ?? posted);
        }
        return null;
    }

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
        Promise? related = null;
        foreach (bool planned in new[] { true, false })
        {
            var item = data.Get(planned ? "scheduled_reset" : "latest_reset");
            if (item.ValueKind != JsonValueKind.Object) continue;
            var source = item.Get("source");
            var url = source.Str("url") is { Length: > 0 } link ? link : item.Str("tweet_url");
            if (PostId(url) is not { } id || item.Get("announced").ValueKind == JsonValueKind.False) continue;
            var announced = item.Date("announced_at");
            var confirmed = item.Date("confirmed_at");
            var stamp = confirmed ?? announced ?? item.Date("observed_at");
            if (stamp == null || stamp.Value.Year < 2006 || stamp > now.AddMinutes(10)) continue;
            bool observed = source.Str("type") == "observed";
            var published = observed ? null : PostDate(id, stamp.Value) ?? confirmed ?? announced;
            var posted = published ?? stamp.Value;
            var words = item.Str("text").ToLowerInvariant();
            var status = item.Str("status").ToLowerInvariant();
            if (words.Length is 0 or > 15000) continue;
            Phase phase;
            if (status is "canceled" or "cancelled" || Regex.IsMatch(words, @"\breset (?:is |has been )?cancel(?:l)?ed\b"))
                phase = Phase.Cancelled;
            else if (status is "postponed" or "delayed" || Regex.IsMatch(words, @"\breset (?:is |has been )?(delayed|postponed)\b"))
                phase = Phase.Delayed;
            else if (observed) phase = Phase.Observed;
            else if (planned)
            {
                if (status is not ("" or "pending" or "scheduled" or "awaiting_confirmation") ||
                    Regex.IsMatch(words, @"\b(?:no (?:more |another )?reset|won.t reset|not resetting)\b")) continue;
                phase = Phase.Planned;
            }
            else if (item.Str("reset_type") == "banked") phase = Phase.Banked;
            else if (Regex.IsMatch(words, @"\b(mostly propagated|rolling out|propagating|started rolling|starting to roll|still rolling|partially propagated)\b"))
                phase = Phase.Rolling;
            else if (Regex.IsMatch(words, @"\breset\b[^.!?]{0,85}\bbut done now\b(?!\?)")) phase = Phase.Complete;
            else if (!Regex.IsMatch(words, @"\b(not|isn.t|hasn.t|haven.t|will be|won.t|almost|nearly|yet)\b.{0,35}\b(done|complete|landed|reset|back|live|100)")
                && Regex.IsMatch(words, @"\b(back to 100%|reset (?:is |was |has |has been )?(?:done|complete[d]?|live|landed|finished)\b|all done\b|fully propagated\b|we.ve reset\b|we (?:have |just )reset\b|limits (?:have been |were )reset\b|enjoy (?:a |your )?(?:full )?(?:usage |codex )?reset\b(?![^.!?]{0,45}\b(?:tomorrow|later|soon|at|by)\b))"))
                phase = Phase.Complete;
            else phase = Phase.Update;

            // A confirmation and the next promise can be in the same X post,
            // even when the feed has no separate scheduled_reset entry.
            if (phase is Phase.Planned or Phase.Update or Phase.Complete or Phase.Rolling)
            {
                var preview = PostTime.Preview(words, planned);
                if (planned || preview != null)
                {
                    var timing = preview == null ? new PostTime() :
                        PostTime.Read(preview, published, planned ? item.Date("scheduled_for") : null);
                    if (!(timing.Target < posted || timing.Target > now.AddDays(90)) &&
                        (planned || timing.Target != null || timing.Day != null))
                    {
                        list.Add(new Notice(id, Phase.Planned, posted, timing.Target, timing.Deadline, feed,
                            DayRange: timing.Day, Approximate: timing.Approximate, AssumedPacific: timing.AssumedPacific));
                        if (phase == Phase.Update) continue;
                    }
                    if (planned) continue;
                }
            }
            DateTimeOffset? recorded = null;
            if (phase == Phase.Complete && feed == Gpt)
            {
                if (item.Str("kind") == "reset" && announced < confirmed && announced >= posted.AddDays(-1))
                    recorded = announced;
                related = RelatedPromise(item, posted);
            }
            var actual = phase == Phase.Complete ? PostTime.Completed(words, posted) : null;
            list.Add(new Notice(id, phase, posted, actual?.Target, false, feed,
                PlusConfirmed: phase == Phase.Complete && Regex.IsMatch(words, @"\bplus reset\b"), RecordedAt: recorded,
                AssumedPacific: actual?.AssumedPacific == true, Approximate: actual?.Approximate == true));
        }
        return new Snapshot(feed, list, related);
    }

    internal static List<Notice> Combine(IEnumerable<Snapshot> snapshots, DateTimeOffset now)
    {
        var all = snapshots.SelectMany(x => x.Notices).OrderByDescending(x => x.Posted).ToList();
        var progress = all.Where(n => n.Phase != Phase.Planned).OrderByDescending(n => n.Posted)
            .ThenByDescending(n => n.Prior != null).ThenByDescending(n => n.RecordedAt != null).FirstOrDefault();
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
            var dates = same.Select(n => n.DayRange).OfType<ResetDay>().DistinctBy(d => (d.Start, d.End)).ToArray();
            var conflict = targets.Length > 1 || dates.Length > 1 ||
                (targets.Length == 1 && dates.Length == 1 && (targets[0] < dates[0].Start || targets[0] >= dates[0].End));
            var precise = same.Find(n => n.Target != null) ?? same.Find(n => n.DayRange != null) ?? schedule;
            schedule = precise with {
                Target = conflict ? null : targets.FirstOrDefault(), DayRange = conflict || targets.Length != 0 ? null : dates.FirstOrDefault(),
                Deadline = !conflict && same.Any(n => n.Deadline), Uncertain = conflict,
                Approximate = !conflict && same.Any(n => n.Approximate)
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
