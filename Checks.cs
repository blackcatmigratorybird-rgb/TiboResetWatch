using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;

namespace TiboResetWatch;

// Explicit diagnostics run in an isolated directory, never update the live state or show test notifications.
internal static class Checks
{
    internal static int Run(string output)
    {
        Directory.CreateDirectory(output);
        var results = new List<string>();
        void Expect(bool valid, string message)
        {
            if (!valid) throw new InvalidOperationException(message);
            results.Add("OK " + message);
        }
        try
        {
            var now = DateTimeOffset.Parse("2026-12-26T18:00:00Z");
            var due = DateTimeOffset.Parse("2026-12-27T00:00:00Z");
            const string id = "1234567890123456789";
            var parent = new { type = "x_post", author = "thsottiaux", url = News.Account + "/status/" + id };
            string Feed(object? current, object? scheduled, int hours = 0) => JsonSerializer.Serialize(new {
                data = new { latest_reset = current, scheduled_reset = scheduled, forecast = new { mode = "week" }, active_watch = new { text = "rumour" } },
                meta = new { generated_at = now.AddHours(hours) }
            });
            var posted = now.AddHours(-12);
            var a = new { source = parent, text = "Mostly propagated. Second reset landing tomorrow by 4pm PST.", announced_at = posted };
            var b = new { source = parent, text = a.text, scheduled_for = due, status = "scheduled", announced_at = posted };
            var c = new { tweet_url = parent.url, text = a.text, scheduled_for = due, status = "pending", observed_at = posted };
            Snapshot Read(string json, string feed = News.Codex) => News.Parse(json, feed, now)!;
            var one = Read(Feed(a,b));
            var two = Read(Feed(null,c),News.Gpt);
            var state = new WatchState();
            var items = state.Accept([one,two],now);
            Expect(items.Count == 1 && items[0].Phase == Phase.Planned, "One upcoming alert from both trackers, no replay of first round");
            var china = new LocalClock(TimeZoneInfo.FindSystemTimeZoneById("China Standard Time"));
            var display = items[0].Timing(china, now);
            Expect(items[0].Deadline && display.Contains("08:00 前") && display.Contains("周日"), "Deadline and Sunday in Beijing");
            Expect(state.Last.Count == 2 && state.Last[1].Phase == Phase.Rolling, "Separate partially propagated and upcoming events");
            Expect(!state.NeedCheck(now.AddHours(6), china) && state.NeedCheck(now.AddHours(22), china), "Daily gate at Beijing midnight");
            var restarted = JsonSerializer.Deserialize<WatchState>(JsonSerializer.Serialize(state))!;
            Expect(restarted.Accept([two,one],now.AddMinutes(10)).Count == 0, "Deduplication survives restarts and provider order");
            Expect(restarted.Accept([one,two],due.AddMinutes(3)).Count == 0 && restarted.Last[0].Expired(due.AddMinutes(3)), "Elapsed deadline never becomes a new confirmation");
            var completed = new { source = new { url = News.Account + "/status/2222222222222222222" }, text = "The reset is done.", announced_at = now };
            var done = Read(Feed(completed,null));
            Expect(state.Accept([one,done],now.AddMinutes(3)) is [{ Phase: Phase.Complete }] && state.Last.Count == 1, "Confirmation supersedes an older preview");
            Expect(state.Accept([done],now.AddMinutes(6)).Count == 0, "No repeated confirmation");
            Expect(Read(Feed(null,null)).Notices.Count == 0, "Predictions and hints ignored");
            Expect(Read(Feed(new { source = parent, text = "The reset is not done yet.", announced_at = posted },null)).Notices[0].Phase != Phase.Complete, "Negation never reports success");
            Expect(Read(Feed(null,new { source = parent, text = "Reset delayed", announced_at = now, status = "delayed" })).Notices[0].Phase == Phase.Delayed, "Delayed notice");
            Expect(Read(Feed(null,new { source = parent, text = "Reset canceled", announced_at = now, status = "cancelled" })).Notices[0].Phase == Phase.Cancelled, "Cancellation");
            Expect(Read(Feed(null,new { source = new { url = "https://example.com/" }, text = "Reset", scheduled_for = due, status = "scheduled", announced_at = posted })).Notices.Count == 0, "Unknown source discarded");
            Expect(News.Parse(Feed(a,b,-7),News.Codex,now) == null, "Old data does not count as a fresh check");
            var conflict = Read(Feed(null,new { source = parent, text = a.text, scheduled_for = due.AddHours(1), status = "scheduled", announced_at = posted }));
            Expect(News.Combine([one,conflict],now)[0] is { Target: null, Uncertain: true }, "Conflicting times suppressed");
            var offline = new WatchState {AttemptedAt = now};
            offline.Fail(now);
            Expect(!offline.Due(now.AddSeconds(90)) && offline.Due(now.AddMinutes(2)) && offline.CheckedAt == null, "Network failure retries");
            offline.Accept([two],now.AddMinutes(3));
            Expect(!offline.Due(now.AddMinutes(10)) && offline.Failures == 0, "One source sufficient, then silent for the day");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckLocalTimes(Expect, output, china);
            CheckPostTimes(Expect, output, china);
            CheckNewsButton(Expect, output, now, one, two);
            CheckResetAction(Expect, output);
            foreach (var p in Process.GetProcessesByName("ChatGPT"))
            {
                using (p)
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        Expect(Watcher.IsChatGptWindow(p.MainWindowHandle), "Detected actual ChatGPT window by handle without reading its content");
                        break;
                    }
                }
            }
            var sample = new NoticeCard(new NoticeView([items[0], one.Notices[1]], now, null), true, clock: now);
            sample.SavePreview(Path.Combine(output, "sample.png"));
            var network = News.Fetch().GetAwaiter().GetResult();
            var time = DateTimeOffset.UtcNow;
            var combined = News.Combine(network,time);
            results.Add("Live sources: " + string.Join(", ", network.Select(s=>s.Feed)));
            foreach (var n in combined) results.Add($"{n.Title(time)} / {n.Timing(LocalClock.Current, time)} / {n.XUrl}");
            if (network.Length > 0)
            {
                var preview = new NoticeCard(new NoticeView(combined, time, null, Partial: network.Length == 1), false);
                preview.SavePreview(Path.Combine(output, "live.png"));
            }
            Expect(network.Length > 0, "Live response parsed");
            return 0;
        }
        catch (Exception e) { results.Add(e.ToString()); return 1; }
        finally { File.WriteAllLines(Path.Combine(output, "checks.txt"), results); }
    }

    private static void CheckLocalTimes(Action<bool,string> expect, string output, LocalClock china)
    {
        var pacific = new LocalClock(TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"));
        var india = new LocalClock(TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"));
        var posted = DateTimeOffset.Parse("2026-12-29T00:58:05Z");
        var now = DateTimeOffset.Parse("2026-12-29T16:31:00Z");
        var boundary = DateTimeOffset.Parse("2026-12-30T08:00:00Z");
        expect(china.Checked(posted) == "12/29 08:58:05" && pacific.Checked(posted) == "12/28 16:58:05",
            "The same announcement is displayed on the viewer's local date");
        expect(china.Checked(posted.ToOffset(TimeSpan.FromHours(-8))) == china.Checked(posted),
            "Offset-tagged dates are converted from the original instant exactly once");
        expect(india.Short(boundary) == "12/30 13:30" && india.Offset(boundary) == "UTC+05:30", "Half-hour zone");
        var state = new WatchState { CheckedAt = now.AddHours(-1) };
        expect(state.NeedCheck(now, china) && !state.NeedCheck(now, pacific), "Daily gate follows the viewer's zone");
        var meter = new Meter("sample", "sample", 10080, 70, boundary.ToUnixTimeSeconds());
        expect(meter.ResetText(china).Contains("16:00  UTC+08:00") && meter.ResetText(pacific).Contains("00:00  UTC-08:00"),
            "Personal reset uses the epoch once, regardless of the display zone");
        var summer = DateTimeOffset.Parse("2026-07-04T07:30:00Z");
        expect((meter with { Next = summer.ToUnixTimeSeconds() }).ResetText(pacific).Contains("00:30  UTC-07:00"),
            "A future or past event uses its own DST offset");
        expect(pacific.OffsetIfDifferent(summer, now).Contains("UTC-07:00") && china.OffsetIfDifferent(summer, now) == "",
            "Only show a second UTC offset when it differs from the header");
        var spring = PostTime.Read("tomorrow", DateTimeOffset.Parse("2026-03-07T18:00:00Z")).Day!;
        var fall = PostTime.Read("tomorrow", DateTimeOffset.Parse("2026-10-31T18:00:00Z")).Day!;
        expect((spring.End - spring.Start).TotalHours == 23 && (fall.End - fall.Start).TotalHours == 25,
            "Date-only notices use both local midnights across daylight saving transitions");
        var json = JsonSerializer.Serialize(new {
            data = new {
                latest_reset = new { source = new { type = "observed", url = News.Account + "/status/1234567890123456788" },
                    text = "Codex usage limits have been reset.", announced_at = posted.AddHours(-1) },
                scheduled_reset = new { source = new { type = "x_post", url = News.Account + "/status/1234567890123456789" },
                    status = "scheduled", text = "We will reset again tomorrow", announced_at = posted, scheduled_for = boundary }
            }, meta = new { generated_at = now }
        });
        var snapshot = News.Parse(json, News.Codex, now)!;
        var schedule = snapshot.Notices[0];
        expect(schedule.Target == null && !schedule.Deadline && schedule.DayRange?.End == boundary &&
               schedule.Timing(china, now) == "12/29 16:00 至 12/30 16:00" && !schedule.Timing(pacific, now).Contains("00:00"),
               "Tomorrow-only post is shown as a date range, not the tracker's midnight");
        expect(!schedule.Expired(boundary.AddSeconds(-1)) && schedule.Expired(boundary) &&
               !schedule.Title(boundary).Contains("已确认"), "The end of a day does not confirm a reset");
        expect(snapshot.Notices[1].Phase == Phase.Observed && snapshot.Notices[1].Timing(china, now).Contains("记录时间"),
            "Third-party observation time is not a post or personal reset timestamp");
        var legacy = WatchState.FromJson(JsonSerializer.Serialize(new WatchState {
            Last = [schedule with { DayRange = null, Target = boundary }], CheckedAt = now, AttemptedAt = now,
            MonitorQuota = false, Seen = ["old"]
        }));
        expect(!legacy.MonitorQuota && legacy.Last.Count == 0 && legacy.NeedCheck(now) && !legacy.CanFetch(now) &&
               legacy.Seen.Contains("old"), "Discard ambiguous cached times without resetting quota preferences or cooldown");
        legacy.Accept([snapshot], now);
        var restored = WatchState.FromJson(JsonSerializer.Serialize(legacy));
        expect(restored.Last[0].DayRange == schedule.DayRange && !restored.NeedCheck(now) &&
               restored.Accept([snapshot], now.AddMinutes(2)).Count == 0, "Local clock cache survives restart without duplicate notices");
        var viewed = now.AddMinutes(2);
        var card = new NoticeCard(restored.View(), false, clock: viewed);
        expect(card.ZoneLabel.Text.Contains(LocalClock.Current.Offset(viewed)) &&
               card.TimeLine.Text == schedule.Timing(LocalClock.Current, viewed) &&
               card.Checked.Text.Contains(LocalClock.Current.Checked(viewed)), "Card checks, time range and zone use the system clock");
        card.SavePreview(Path.Combine(output, "local-time.png"));
    }

    private static void CheckPostTimes(Action<bool,string> expect, string output, LocalClock china)
    {
        var posted = DateTimeOffset.Parse("2026-12-31T22:10:14Z");
        var now = posted.AddMinutes(2);
        var due = DateTimeOffset.Parse("2027-01-01T01:00:00Z");
        var source = new { type = "x_post", url = News.Account + "/status/1234567890123456789" };
        Snapshot Parse(object? latest, object? slot = null, DateTimeOffset? at = null)
        {
            var json = JsonSerializer.Serialize(new {
                data = new { latest_reset = latest, scheduled_reset = slot }, meta = new { generated_at = at ?? now }
            });
            return News.Parse(json, News.Gpt, at ?? now)!;
        }
        List<Notice> Read(string text) =>
            News.Combine([Parse(new { source, text, announced_at = posted })], now);
        var tomorrow = Read("Tomorrow.").Single();
        expect(tomorrow.Phase == Phase.Planned && tomorrow.Target == null && tomorrow.DayRange?.Label == "明天" &&
            tomorrow.Timing(china, now) == "01/01 16:00 至 01/02 16:00" &&
            tomorrow.Explanation(china, now).Contains("尚未公布"), "Single-word reply uses the author's day across New Year");
        expect(Read("Another reset today.").Single().Timing(china, now) == "12/31 16:00 至 01/01 16:00" &&
            Read("Reset the day after tomorrow.").Single().Timing(china, now) == "01/02 16:00 至 01/03 16:00",
            "Today and the day after tomorrow use the original post, never the viewer's date");
        expect(Read("Next reset on Friday.").Single().DayRange?.Start == tomorrow.DayRange?.Start &&
            Read("Another reset tomorrow morning").Single().DayRange?.Label == "明天上午", "Weekdays and vague times preserve day precision");
        expect(Read("Next reset on January 1st.").Single().DayRange?.Start == tomorrow.DayRange?.Start,
            "A month and day without a year can cross the calendar year");
        var precise = Read("5pm PST").Single();
        expect(precise.Target == due && !precise.Deadline && precise.Title(now).Contains("明确") &&
            precise.Timing(china, now).Contains("09:00"), "Explicit PST reply without a tracker timestamp becomes a local reset time");
        expect(Read("Next reset tomorrow at 17:00 UTC.").Single().Target == due.AddHours(16) &&
            Read("Reset tomorrow at noon PT.").Single().Target == due.AddHours(19),
            "Clock and calendar use the post's specified zone");
        expect(Read("Reset by 5pm PST.").Single() is { Deadline: true } &&
            Read("Next reset no later than 5pm PST.").Single().Timing(china, now).Contains("09:00 前"),
            "Deadline language is preserved even without scheduled_for");
        expect(Read("Another reset around 5 pm PT").Single() is { Approximate: true } &&
            Read("Reset in 2 hours.").Single().Target == posted.AddHours(2), "Approximate and elapsed times keep their uncertainty");
        expect(Read("Reset tomorrow at 4:30 pm.").Single() is { AssumedPacific: true } guessed &&
            guessed.Target == due.AddHours(23.5) && guessed.Explanation(china, now).Contains("太平洋"),
            "Disclose the assumed source zone for an unqualified time");
        expect(PostTime.Read("tomorrow at 4 pm PT", DateTimeOffset.Parse("2026-03-07T20:00:00Z")).Target ==
            DateTimeOffset.Parse("2026-03-08T23:00:00Z"), "PT clock uses the reset day's summer offset");
        expect(PostTime.Read("tomorrow at 2:30 am PT", DateTimeOffset.Parse("2026-03-07T20:00:00Z")).Target == null &&
            PostTime.Read("tomorrow at 1:30 am PT", DateTimeOffset.Parse("2026-10-31T20:00:00Z")).Target == null,
            "No invented instant for skipped or ambiguous local clocks");
        expect(new[] { "No reset tomorrow.", "Will we reset tomorrow?", "We might reset tomorrow.",
            "Yesterday we reset at 5pm.", "The reset is live today.", "I'll post tomorrow.", "Tomorrow we launch a new model." }
            .All(words => Read(words).All(n => n.Phase != Phase.Planned)), "Negations, questions, history and unrelated dates are not promises");
        var pairs = Read("The reset is done. Another reset tomorrow.");
        expect(pairs is [{ Phase: Phase.Planned }, { Phase: Phase.Complete }] && pairs[0].DayRange != null,
            "Extract a new promise embedded in a completion even without scheduled_reset");
        var pairCard = new NoticeCard(new NoticeView([pairs[1], pairs[0]], now, null), false, clock: now);
        expect(pairCard.NextReset.Visibility == Visibility.Visible && pairCard.NextReset.FontSize > pairCard.TimeLine.FontSize &&
            pairCard.NextReset.Text.Contains(pairs[0].Timing(LocalClock.Current, now)),
            "A new confirmation keeps the next local reset range visible on page one");
        pairCard.SavePreview(Path.Combine(output, "combined.png"));
        var exactCard = new NoticeCard(new NoticeView([precise], now, null), false, clock: now);
        expect(exactCard.TimeLine.Text == precise.Timing(LocalClock.Current, now) && exactCard.NextReset.Visibility == Visibility.Collapsed,
            "An explicit reset time has a single prominent display");
        exactCard.SavePreview(Path.Combine(output, "exact.png"));
        var observed = posted.AddHours(4);
        var id = ((posted.ToUnixTimeMilliseconds() - 1288834974657L) << 22).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var link = News.Account + "/status/" + id;
        var observedSlot = Parse(null, new { tweet_url = link, status = "pending", observed_at = observed,
            text = "Tomorrow UTC.", scheduled_for = due.AddDays(1) }, observed);
        expect(observedSlot.Notices.Single().DayRange?.Start == due.AddHours(-1) && observedSlot.Notices.Single().Target == null,
            "X creation date wins over a delayed collection on a different day and a tracker placeholder");
        var noPost = Parse(null, new { source, status = "scheduled", observed_at = posted, text = "Tomorrow" }).Notices.Single();
        expect(noPost.DayRange == null && noPost.Target == null, "No source calendar guess when the post date cannot be established");
        var confirmation = due.AddMinutes(10);
        var done = Parse(new { source, kind = "reset", text = "Enjoy a full usage reset to start the year.",
            announced_at = due.AddMinutes(6), confirmed_at = confirmation,
            related = new[] { new { id, role = "promise", url = link, announced_at = posted } } }, at: confirmation);
        var completed = done.Notices.Single();
        expect(completed.Phase == Phase.Complete && completed.Target == null && completed.Posted == confirmation &&
            completed.RecordedAt == due.AddMinutes(6) && completed.Timing(china, confirmation).Contains("第三方记录"),
            "Confirmation time, observation and personal arrival are distinct");
        var quote = $"<blockquote cite=\"{source.url}\">Confirmed</blockquote><blockquote cite=\"{link}\">5pm PST</blockquote>";
        News.ReadPriorPlan(done, quote.Replace(link, News.Account + "/status/9876543210987654321"));
        expect(done.Notices.Single().Prior == null, "Unrelated quotes cannot supply a reset time");
        News.ReadPriorPlan(done, quote);
        var merged = News.Combine([new Snapshot(News.Codex, [completed with { RecordedAt = null }]), done], confirmation);
        expect(merged.Single().Prior?.At == due && merged[0].Timing(china, confirmation).Contains("原预告") &&
            merged[0].Explanation(china, confirmation).Contains("09:10") && Notice.NextSummary(merged, china, confirmation).Contains("尚未公布"),
            "Summarize a verified prior plan alongside confirmation without predicting a new round");
        var actual = Read("The reset was completed at 1 pm PST.").Single();
        expect(actual.Phase == Phase.Complete && actual.Target == due.AddHours(-4) && actual.Timing(china, now).Contains("重置于"),
            "An explicit actual reset clock can be shown separately from the post timestamp");
        var old = new WatchState { NoticeSchema = 1, Last = [completed], CheckedAt = confirmation, MonitorQuota = false };
        var saved = WatchState.FromJson(JsonSerializer.Serialize(old));
        expect(saved.NeedCheck(confirmation) && !saved.MonitorQuota && saved.Last.Count == 1, "Refresh pre-summary snapshots without losing offline data");
        saved.Accept([done], confirmation);
        var reloaded = WatchState.FromJson(JsonSerializer.Serialize(saved));
        expect(!reloaded.NeedCheck(confirmation) && reloaded.Last.Single().Prior?.At == due &&
            reloaded.Accept([done], confirmation).Count == 0, "Summary survives a restart and does not generate duplicate alerts");
    }

    private static void CheckNewsButton(Action<bool,string> expect, string output, DateTimeOffset now, Snapshot one, Snapshot two)
    {
        var state = new WatchState { AttemptedAt = now.AddMinutes(-5) };
        state.Accept([one,two], now.AddMinutes(-5));
        var card = new NoticeCard(state.View(), false, clock: now);
        int requested = 0;
        void Click() => card.CheckNews.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        card.CheckRequested += () =>
        {
            requested++;
            state.AttemptedAt = now;
            card.Present(state.View(checking:true), false);
        };
        expect(card.CheckNews.IsEnabled && card.CheckLabel.Text == "检查重置消息", "Manual check button available after a prior daily check");
        Click();
        Click();
        expect(requested == 1 && !card.CheckNews.IsEnabled && card.ResultText.Text.Contains("正在检查"), "Click provides feedback and blocks concurrent requests");
        var same = state.Accept([one,two], now);
        card.Present(state.View(fresh:same), false);
        expect(card.ResultText.Text.Contains("暂无新") && card.Heading.Text.Contains("下一次"), "No-change result keeps previous announcement visible");
        Click();
        expect(requested == 1 && !state.CanFetch(now.AddSeconds(64)) && state.CanFetch(now.AddSeconds(65)), "Button respects the shared news request interval");
        card.SavePreview(Path.Combine(output, "manual-unchanged.png"));

        // Two parts of one post. An unrelated later confirmation would correctly supersede the preview.
        var confirmation = new Notice(two.Notices[0].Id, Phase.Complete, now.AddMinutes(-2), null, false, News.Gpt);
        var mixed = new Snapshot(News.Gpt, [confirmation, two.Notices[0]]);
        var fresh = state.Accept([mixed], now.AddSeconds(65));
        var updated = new NoticeCard(state.View(fresh:fresh), false, clock: now.AddSeconds(65));
        expect(updated.CheckNews.IsEnabled && updated.ResultText.Text.Contains("1 条新消息"), "Reports a new announcement and allows the next check");
        expect(updated.Heading.Text.Contains("已确认") && updated.SourceStatus.Text.Contains("一个来源"), "Shows new items first and discloses a partial response");
        updated.Next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        expect(updated.Heading.Text.Contains("下一次"), "Manual news result retains existing pagination");
        state.Fail(now.AddSeconds(80));
        updated.Present(state.View(), false);
        expect(updated.ResultText.Text.Contains("查询失败") && updated.SourceStatus.Text.Contains("缓存"), "Failure is distinct from no new posts and labels saved items");
        updated.SavePreview(Path.Combine(output,"manual-offline.png"));
        var noPosts = new NoticeCard(new NoticeView([], now, null, NewCount:0), false, clock:now);
        expect(noPosts.CheckNews.IsEnabled && noPosts.Heading.Text == "暂无重置公告", "Empty feed still provides manual check");
        var url = News.Account + "/status/2234567890123456790";
        var raw = JsonSerializer.Serialize(new {
            data = new {
                latest_reset = new { source = new { url }, text = "Plus reset was delayed, but done now.", announced_at = now },
                scheduled_reset = new { tweet_url = url, status = "pending", text = "Next reset tomorrow by 4pm PST.", observed_at = now.AddMinutes(-5), scheduled_for = now.AddHours(6) }
            }, meta = new { generated_at = now }
        });
        var both = News.Combine([News.Parse(raw,News.Gpt,now)!],now);
        expect(both.Count == 2 && both[0].Phase == Phase.Planned && both[1].PlusConfirmed && both[1].Posted == both[0].Posted,
            "A shared X post can carry both an upcoming event and a Plus confirmation");
    }

    private static void CheckResetAction(Action<bool,string> expect, string output)
    {
        Meter? Decode(object account)
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(account));
            return CodexQuota.Parse(document.RootElement);
        }
        var shortLimit = new { usedPercent = 82, windowDurationMins = 300, resetsAt = 2000000000 };
        var week = new { usedPercent = 5, windowDurationMins = 10080, resetsAt = 2000400000 };
        var codex = new { limitId = "codex", planType = "sample", primary = shortLimit, secondary = week };
        var old = Decode(new { accountId = "test-account", rateLimitsByLimitId = new { codex } })!;
        expect(old is { Used: 5, Minutes: 10080 }, "Weekly Codex window is preferred over 5-hour usage");
        expect(Decode(new { accountId = "test-account", rateLimits = new { limitId = "other", planType = "sample", primary = shortLimit } }) == null, "Other models cannot trigger the action");
        expect(Decode(new { rateLimits = codex }) == null, "Missing account identity is never accepted");
        expect(Decode(new { accountId = "test-account", rateLimits = new { limitId = "codex", planType = "sample", primary = new {windowDurationMins = 10080, resetsAt = 2000400000} }}) == null, "Missing usage never means 100% remaining");
        var current = old with { Used = 0, Next = old.Next + 7200 };
        expect(!ResetDetector.Restored(old, old with { Next = old.Next + 3600 }), "Time-only change ignored");
        expect(!ResetDetector.Restored(old, old with { Used = 4 }), "Partial correction ignored");
        expect(!ResetDetector.Restored(old, current with { Minutes = 300 }), "A change of quota window cannot cause shutdown");
        expect(!ResetDetector.Restored(old, current with { Plan = "another" }), "Plan changes rejected");
        expect(ResetDetector.Restored(old, current with { Used = 1 }), "New window that has already consumed 1% recognised");
        expect(ResetDetector.Restored(old, current with { Next = null }), "Full allowance with a pending time accepted");
        var now = DateTimeOffset.UtcNow;
        CheckFastConsumption(expect, old, now, output);
        var plan = new ResetPlan();
        expect(!plan.Armed && new WatchState().MonitorQuota, "Startup has no power action by default");
        plan.Choose(OnReset.Shutdown);
        expect(plan.Track(current,now) == null, "Already-full baseline does not fire");
        plan.Track(old,now.AddSeconds(1));
        expect(plan.Track(current,now.AddSeconds(2)) == null && plan.Detector.Verifying, "First recovery requires another reading");
        plan.Detector.Interrupted();
        expect(plan.Track(current,now.AddSeconds(30)) == null && plan.Pending == null, "Failed confirmation cannot act");
        expect(plan.Track(old,now.AddSeconds(50)) == null && !plan.Detector.Verifying, "Transient full reading rolled back");
        plan.Track(current with { Profile = "someone-else" },now.AddSeconds(70));
        expect(!plan.Armed && plan.Pending == null, "Account switch disarms");
        PendingAction Prepare(OnReset action)
        {
            plan.Choose(action);
            plan.Track(old, now);
            plan.Track(current, now.AddMinutes(2));
            if (plan.Track(current, now.AddSeconds(124)) != null) throw new InvalidOperationException("Confirmation too early");
            plan.Track(current, now.AddSeconds(140));
            return plan.Pending ?? throw new InvalidOperationException("No countdown");
        }
        int simulated = 0;
        bool FakeAction(OnReset _) { simulated++; return true; }
        var ticket = Prepare(OnReset.Shutdown);
        expect(!plan.Armed && ticket.Choice == OnReset.Shutdown, "One-time shutdown consumed before countdown");
        plan.Cancel();
        expect(!plan.TryFinish(ticket,current,FakeAction) && simulated == 0, "Cancel invalidates pending action");
        ticket = Prepare(OnReset.Shutdown);
        expect(!plan.TryFinish(ticket,null,FakeAction) && simulated == 0, "Final network failure cancels");
        ticket = Prepare(OnReset.Shutdown);
        expect(!plan.TryFinish(ticket,current with { Profile = "other" },FakeAction) && simulated == 0, "Final account switch cancels");
        ticket = Prepare(OnReset.Shutdown);
        expect(plan.TryFinish(ticket,current,FakeAction) && !plan.TryFinish(ticket,current,FakeAction) && simulated == 1, "Only one simulated shutdown");
        expect(plan.Choice == OnReset.Notify && plan.Pending == null, "Reverts to notifications");
        var gate = new CountdownGate();
        for (int i=0; i<60; i++) if (gate.Tick(i)) throw new InvalidOperationException("Early timer");
        expect(gate.Tick(60) && !gate.Tick(61), "Timer completes once after 60 seconds");
        gate = new CountdownGate();
        gate.Tick(3);
        expect(!gate.Tick(99) && gate.Cancelled, "Suspend or long pause cancels");
        gate = new CountdownGate();
        gate.Cancel();
        for (int i=0; i<=60; i++) if (gate.Tick(i)) throw new InvalidOperationException("Cancel failed");
        expect(gate.Cancelled, "Countdown cancel blocks simulated action");
        var example = new CountdownWindow(OnReset.Shutdown, ticket.Change);
        example.SavePreview(Path.Combine(output, "shutdown-sample.png"));
        ticket = Prepare(OnReset.Close);
        expect(ticket.Choice == OnReset.Close && plan.TryFinish(ticket,current,FakeAction) && simulated == 2, "Window close mode with harmless fake");
        plan.Choose(OnReset.Off);
        expect(plan.Track(current,now) == null && plan.Detector.Last == null, "Disabled mode does not track");
        var cli = CodexQuota.FindCli(false);
        if (cli != null)
        {
            var actual = CodexQuota.Read(cli, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            expect(actual != null && actual.Minutes is 10080 or 300 && actual.Remaining is >=0 and <=100,
                "Live bundled CLI can read the account allowance without a model turn");
        }
    }

    private static void CheckFastConsumption(Action<bool,string> expect, Meter template, DateTimeOffset now, string output)
    {
        var earlier = template with { Used = 90 };
        var fresh = template with { Used = 18, Next = template.Next + 7200 };
        var plan = new ResetPlan();
        int attempts = 0;
        bool Simulate(OnReset action) { if (action != OnReset.Shutdown) return false; attempts++; return true; }
        void Start(Meter initial)
        {
            plan.Choose(OnReset.Shutdown);
            plan.Track(initial, now);
        }
        void Read(Meter m, int seconds) => plan.Track(m, now.AddSeconds(seconds));
        PendingAction Ticket() => plan.Pending ?? throw new InvalidOperationException("Expected a fast-consumption countdown");
        var runtime = TimeSpan.FromSeconds(5);
        expect(QuotaMonitor.Delay(true,false,0,runtime) + runtime == TimeSpan.FromSeconds(15), "15 second armed period includes request time");
        expect(QuotaMonitor.Delay(true,true,0,runtime).TotalSeconds == 5, "5 second follow-up after first recovery");
        expect(QuotaMonitor.Delay(false,false,0,runtime).TotalSeconds == 55, "Notification polling includes request time");
        expect(QuotaMonitor.Delay(true,false,0,TimeSpan.FromSeconds(25)).TotalSeconds >= 5, "Slow responses cannot cause immediate resubmission");
        expect(QuotaMonitor.Delay(true,true,3,runtime).TotalSeconds == 60, "Failed probes back off even while verifying");

        Start(earlier);
        Read(fresh,15);
        expect(plan.Detector.Verifying && plan.Pending == null, "10% to 82% with a new reset time begins verification");
        Read(fresh with { Used = 40 }, 25);
        var pending = Ticket();
        expect(pending.Change.Peak.Remaining == 82 && pending.Change.After.Remaining == 60, "Recovery peak survives further consumption");
        var preview = new CountdownWindow(OnReset.Shutdown, pending.Change);
        preview.SavePreview(Path.Combine(output, "fast-use-sample.png"));
        var drained = fresh with { Used = 97, Next = fresh.Next + 2 };
        expect(plan.TryFinish(pending, drained, Simulate) && attempts == 1, "10% -> 82% -> 60% -> 3% still runs the simulated action");
        expect(!plan.TryFinish(pending, drained, Simulate) && attempts == 1, "A confirmed refill only authorizes one action");

        Start(template);
        Read(fresh with { Used = 2 }, 15);
        Read(fresh with { Used = 35 }, 25);
        expect(plan.TryFinish(Ticket(), fresh with { Used = 100 }, Simulate), "95% -> 98% -> 65% -> 0% detects a reset even after the entire window is consumed");
        Start(earlier);
        Read(earlier with { Next = fresh.Next }, 15);
        expect(!plan.Detector.Verifying, "Timestamp alone does not start the confirmation timer");
        Read(fresh, 30);
        Read(drained, 40);
        expect(Ticket().Change.Peak.Remaining == 82, "Time field before balance is handled");
        Start(earlier);
        Read(fresh with { Next = earlier.Next },15);
        expect(!plan.Detector.Verifying, "Partial balance jump without a time change cannot act");
        Read(drained, 30);
        Read(drained, 40);
        expect(Ticket().Change.Peak.Remaining == 82, "Balance field before time retains the observed peak");
        Start(earlier);
        Read(fresh with { Used = 0, Next = null }, 15);
        Read(fresh, 25);
        expect(plan.Pending == null && plan.Detector.Verifying, "First real date after undated full allowance needs a stable reading");
        Read(drained, 35);
        expect(plan.TryFinish(Ticket(),drained,Simulate), "Full allowance followed by active use and a new deadline works");

        Start(earlier);
        Read(fresh with { Used = 0 },15);
        Read(fresh with { Used = 0 },25);
        expect(plan.TryFinish(Ticket(),drained with { Next = fresh.Next + 64 },Simulate), "First use can settle a previously full window during countdown");
        Start(earlier);
        Read(fresh with { Used = 0 },15);
        Read(fresh with { Used = 0 },25);
        expect(!plan.TryFinish(Ticket(),drained with { Next = fresh.Next + 7200 },Simulate), "A full window cannot legitimize an unrelated later period");
        Start(earlier);
        Read(fresh,15);
        Read(fresh,25);
        expect(!plan.TryFinish(Ticket(),drained with { Next = fresh.Next + 64 },Simulate), "Active windows still require a stable deadline");

        Start(earlier);
        Read(fresh, 15);
        Read(earlier, 25);
        expect(plan.Pending == null && !plan.Detector.Verifying, "Old period rollback invalidates an unconfirmed recovery");
        Start(earlier);
        Read(fresh, 15);
        Read(fresh, 25);
        expect(!plan.TryFinish(Ticket(),earlier with { Used = 0 },Simulate), "Old cycle cannot pass final validation even at 100%");
        Start(earlier);
        Read(fresh, 15);
        Read(fresh, 25);
        expect(!plan.TryFinish(Ticket(),fresh with { Next = fresh.Next + 7200 },Simulate), "A different cycle during the countdown cancels the operation");
        Start(earlier);
        Read(fresh,15);
        plan.Detector.Interrupted();
        Read(drained,35);
        expect(plan.Pending == null, "First reading after timeout never fires");
        Read(drained,45);
        expect(plan.TryFinish(Ticket(),drained,Simulate), "Two good readings after a brief outage can confirm the original jump");
        Start(earlier);
        Read(fresh,15);
        plan.Detector.Interrupted();
        Read(drained,240);
        Read(drained,255);
        expect(plan.Pending == null && !plan.Detector.Verifying, "Long outages expire unconfirmed peaks");
        Start(earlier);
        Read(fresh with { Next = earlier.Next },15);
        Read(drained,90);
        Read(drained,110);
        expect(plan.Pending == null && !plan.Detector.Verifying, "Old corrections cannot combine with a much later date change");
        Start(earlier);
        Read(fresh with { Next = earlier.Next + 45 }, 15);
        Read(fresh with { Next = earlier.Next + 45 }, 25);
        expect(plan.Pending == null && !plan.Detector.Verifying, "Small clock changes are insufficient");
        Start(earlier);
        Read(fresh with { Used = 93 }, 15);
        Read(drained,30);
        Read(drained,45);
        expect(plan.Pending == null && !plan.Detector.Verifying, "Normal consumption plus a later timestamp cannot arm shutdown");
        Start(earlier);
        Read(fresh,15);
        Read(drained with { Profile = "someone-else" },25);
        expect(plan.Choice == OnReset.Notify && plan.Pending == null, "A user switch cancels even after an upward jump");
        Start(earlier);
        Read(earlier with { Used = 0 },15);
        Read(earlier with { Used = 0 },25);
        expect(plan.TryFinish(Ticket(), earlier with { Used = 0 },Simulate), "Traditional full recovery with unchanged deadline is retained");
    }
}
