using System.Diagnostics;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Dates and times read from a notice's words (NoticeMoments): Chinese/English parsing, ranges, midnight/year boundaries,
// false-positive rejection, deduplication, and performance bounds. Fixed clocks and a made-up zone.
internal static class NoticeMomentsTests
{
    private static readonly TimeZoneInfo China = TimeZoneInfo.CreateCustomTimeZone("Test/China", TimeSpan.FromHours(8), "Test China", "Test China");
    private static readonly DateTimeOffset Sunday = At(2026, 11, 22, 14, 18);

    private static DateTimeOffset At(int y, int mo, int d, int h, int mi) => new DateTimeOffset(y, mo, d, h, mi, 0, TimeSpan.FromHours(8));
    private static DateTime T(int mo, int d, int h = 0, int mi = 0, int y = 2026) => new(y, mo, d, h, mi, 0);

    private static IReadOnlyList<NoticeMoment> Find(string body, DateTimeOffset? at = null) => NoticeMoments.Find("", body, at ?? Sunday, China);
    private static bool One(string body, DateTime start, DateTime? end = null, bool allDay = false, DateTimeOffset? at = null)
        => Find(body, at) is [var m] && m.Start == start && m.End == end && m.AllDay == allDay;

    private static void All(Action<string, bool> check, string name, (string Text, DateTime Start, DateTime? End)[] cases, DateTimeOffset? at = null, bool allDay = false)
    {
        var wrong = cases.Where(c => !One(c.Text, c.Start, c.End, allDay, at)).Select(c => c.Text).ToList();
        if (wrong.Count > 0) Console.WriteLine("  not read as expected: " + string.Join(" | ", wrong));
        check(name, wrong.Count == 0);
    }

    private static void None(Action<string, bool> check, string name, string[] texts, DateTimeOffset? at = null)
    {
        var wrong = texts.Where(text => Find(text, at).Count > 0).ToList();
        if (wrong.Count > 0) Console.WriteLine("  read though it must not be: " + string.Join(" | ", wrong));
        check(name, wrong.Count == 0);
    }

    public static void Run(Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            CoreParsing(check);
            Ranges(check);
            MidnightAndYears(check);
            ContextAndRejected(check);
            RepeatsAndLong(check);
        }
        finally { Loc.Use(language); }
    }

    private static void CoreParsing(Action<string, bool> check)
    {
        var two = NoticeMoments.Find("【重要】评审改到周四 15:00", "各位好：原定 11 月 25 日的评审改期。", Sunday, China);
        check("Title and body moments are both extracted with title first and exact span",
            two is [var a, var b] && a is { InTitle: true, Text: "周四 15:00" } && a.Start == T(11, 26, 15)
            && b is { InTitle: false, AllDay: true, Text: "11 月 25 日" } && b.Start == T(11, 25));

        var wednesday = At(2026, 11, 25, 10, 0);
        check("Relative day words, weekdays (including next-week crossing), and bare times resolve in Chinese and English",
            One("明晚七点半", T(11, 23, 19, 30)) && One("Lunch tomorrow at 12:30 PM", T(11, 23, 12, 30))
            && Find("明天见").Count == 0 && Find("周三 9:00", wednesday).Count == 0
            && One("周四 15:00", T(11, 26, 15), at: wednesday) && One("next Thursday 3pm", T(12, 3, 15), at: wednesday)
            && One("周四见", T(11, 26), allDay: true) && One("三点半开会", T(11, 22, 15, 30)) && One("3pm", T(11, 22, 15)));

        All(check, "Explicit Chinese, ISO, and English dates parse with time",
        [
            ("十一月二十六日下午三点", T(11, 26, 15), null),
            ("2026-11-26 15:00", T(11, 26, 15), null),
            ("Thursday, November 26, 2026 at 3:00 PM", T(11, 26, 15), null)
        ]);
        check("Date-only parses as all-day while ambiguous/contradictory/impossible dates are skipped",
            One("11月26日", T(11, 26), allDay: true)
            && new[] { "11/26", "11月26日 周五 15:00", "2月30日 15:00" }.All(t => Find(t).Count == 0));
    }

    private static void Ranges(Action<string, bool> check)
    {
        All(check, "Time ranges (same-day, AM/PM crossover, cross-midnight, multi-day)",
        [
            ("15:00–16:00", T(11, 22, 15), T(11, 22, 16)), ("周四下午三点到四点", T(11, 26, 15), T(11, 26, 16)),
            ("Thursday 11am-1pm", T(11, 26, 11), T(11, 26, 13)), ("周四上午11点到1点", T(11, 26, 11), T(11, 26, 13)),
            ("周五 22:00-02:00", T(11, 27, 22), T(11, 28, 2)), ("Nov 23 8pm - Nov 25 noon", T(11, 23, 20), T(11, 25, 12))
        ]);
        All(check, "Date ranges parse as all-day spans including month crossover",
        [
            ("11月23日至25日", T(11, 23), T(11, 25)), ("11月28日至12月2日", T(11, 28), T(12, 2)),
            ("Nov 23-25, 2026", T(11, 23), T(11, 25))
        ], allDay: true);
        check("Invalid/overlong ranges fall back to start; ongoing ranges are kept while past ones are dropped",
            One("周四 15:00-14:00", T(11, 26, 15)) && One("11月25日 12:00 – 11月23日 20:00", T(11, 25, 12))
            && One("11月23日至2027年3月1日", T(11, 23), allDay: true)
            && One("14:00-15:00 的会议已开始", T(11, 22, 14), T(11, 22, 15))
            && Find("14:00 的会议开始了").Count == 0 && One("14:10 开始", T(11, 22, 14, 10))
            && Find("11:00-12:00").Count == 0 && Find("11月20日至21日").Count == 0);
    }

    private static void MidnightAndYears(Action<string, bool> check)
    {
        var lateNight = At(2026, 11, 22, 23, 30);
        var beforeMidnight = At(2026, 11, 22, 23, 50);
        var afterMidnight = At(2026, 11, 23, 0, 5);
        check("Undated times and midnight/timezone boundaries roll days accurately",
            One("早上8点集合", T(11, 23, 8), at: lateNight) && Find("12:00 的会", lateNight).Count == 0
            && One("明天9点", T(11, 23, 9), at: beforeMidnight) && One("00:30 上线", T(11, 23, 0, 30), at: beforeMidnight)
            && One("明天 9:00", T(11, 24, 9), at: afterMidnight) && One("今晚11点", T(11, 23, 23), at: afterMidnight)
            && One("周一 15:00", T(11, 23, 15), at: afterMidnight) && Find("昨天下午3点", afterMidnight).Count == 0
            && NoticeMoments.Find("", "今天下午3点", new DateTimeOffset(2026, 11, 22, 16, 30, 0, TimeSpan.Zero), China) is [{ Start: var z }] && z == T(11, 23, 15));

        var december = At(2026, 12, 28, 10, 0);
        check("Year crossover resolves December->January forward, drops January->December past and far-future years",
            One("1月5日 10:00", T(1, 5, 10, y: 2027), at: december) && One("Jan 5 10am", T(1, 5, 10, y: 2027), at: december)
            && One("下周一 9:00", T(1, 4, 9, y: 2027), at: december)
            && One("12月30日至1月2日", T(12, 30), T(1, 2, y: 2027), allDay: true, at: december)
            && Find("12月31日 15:00", At(2027, 1, 2, 10, 0)).Count == 0
            && Find("11月20日的会议纪要").Count == 0 && One("3月1日", T(3, 1, y: 2027), allDay: true)
            && One("2027年1月5日 10:00", T(1, 5, 10, y: 2027))
            && Find("2025-11-26").Count == 0 && Find("2030年1月1日").Count == 0);
    }

    private static void ContextAndRejected(Action<string, bool> check)
    {
        All(check, "Rescheduled and realistic meeting notices take the target moment",
        [
            ("王五：今天3点的会改到4点", T(11, 22, 16), null), ("周会从周四改到周五下午三点", T(11, 27, 15), null),
            ("The review on Nov 26 moved to Nov 27 at 3pm", T(11, 27, 15), null),
            ("11月20日的纪要\n3点开会", T(11, 22, 15), null),
            ("时间：周四（11/26）14:00-15:30 地点：3楼大会议室", T(11, 26, 14), T(11, 26, 15, 30)),
            ("Invitation: Weekly sync @ Thu Nov 26, 2026 3pm - 4pm (GMT+8)", T(11, 26, 15), T(11, 26, 16)),
            ("Your package arrives Monday between 2pm and 6pm", T(11, 23, 14), T(11, 23, 18)),
            ("Windows 更新将在今晚 23:00 重启", T(11, 22, 23), null)
        ]);
        None(check, "Non-calendar numbers, timestamps, durations, and past-date contexts are rejected",
        [
            "比分 3:2", "订单 2026-11-26-0012 已发货", "您的验证码是 153000，15:30 前有效", "会员将于11月30日到期",
            "我有3点建议", "倒计时 05:00", "见 report_2026-11-26.pdf", "每周四下午三点例会",
            "11月20日的纪要已发，3点开会", "QQ音乐：正在播放 晴天 (4:29)", "PR #215 merged at 2026-11-22 14:00", "14:37 已签收"
        ]);
    }

    private static void RepeatsAndLong(Action<string, bool> check)
    {
        var both = NoticeMoments.Find("周四下午三点开会", "周四 15:00 在 5 楼", Sunday, China);
        var differs = NoticeMoments.Find("周四下午三点开会", "周四 15:00-16:00 在 5 楼", Sunday, China);
        var many = Find("周一 9:00，周二 10:00，周三 11:00，周四 15:00，周五 16:00，周六 17:00");
        var wide = Find("会议：１１月２６日　１５：００");
        check("Deduplication, MaxCount cap, full-width digits, and empty input",
            both is [{ InTitle: true }] && differs.Count == 2
            && many.Count == NoticeMoments.MaxCount && many.Select(m => m.Start).SequenceEqual([T(11, 23, 9), T(11, 24, 10), T(11, 25, 11), T(11, 26, 15)])
            && wide is [{ Text: "１１月２６日　１５：００" } w] && w.Start == T(11, 26, 15)
            && NoticeMoments.Find(null, null, Sunday, China).Count == 0);

        string noise = string.Concat(Enumerable.Repeat("1:1 3点 11/26 周 2026- 下午 Nov 3 ", 200));
        string body = noise[..(VerificationCode.MaxBody - 20)] + " 周五 16:00";
        var clock = Stopwatch.StartNew();
        IReadOnlyList<NoticeMoment> found = [];
        for (int i = 0; i < 20; i++) found = NoticeMoments.Find(new string('9', 600), body, Sunday, China);
        clock.Stop();
        check("Long/adversarial text reads within time bound and ignores text past MaxBody",
            clock.ElapsedMilliseconds < 2000 && found.Count >= 1 && found[^1].Start == T(11, 27, 16)
            && Find(new string('x', VerificationCode.MaxBody) + " 周四 15:00").Count == 0);
    }
}
