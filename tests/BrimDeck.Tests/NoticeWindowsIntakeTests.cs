using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// Windows list changes, icon access, path/AppId security guards, probe pacing, and local pipe admission.
internal static class NoticeWindowsIntakeTests
{
    internal static void Run(Action<string, bool> check)
    {
        Probe(check);
        NoticeList(check);
        IconsAndIntake(check);
        SecurityGuards(check);
    }

    private static readonly DateTimeOffset T0 = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    private static NoticeInput Input(uint id, string title = "", int minute = 0) => new()
    {
        Origin = NoticeOrigin.Windows, AppKey = "windows:App", AppName = "App", InstanceKey = "windows:App:" + id,
        Title = title.Length > 0 ? title : "t" + id, CreatedAt = T0.AddMinutes(minute == 0 ? id : minute)
    };

    private static WindowsNoticeList.Changes Read(WindowsNoticeList list, params uint[] ids) => list.Compare(ids, id => Input(id));

    private static void NoticeList(Action<string, bool> check)
    {
        var list = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        var first = Read(list, 1, 2);
        bool baseline = first is { Arrived.Count: 0, Missed.Count: 0, Removed.Count: 0 } && list.Newest == 2 && !list.Confirmed;
        var next = Read(list, 1, 2, 3);
        bool arrived = next.Arrived is [{ InstanceKey: "windows:App:3" }] && list.Confirmed && list.Newest == 3;
        var gone = Read(list, 1, 3);
        var replaced = list.Compare([1, 4], id => Input(id, id == 4 ? "t3" : ""));
        check("WindowsNoticeList: baseline, arrival, removal, and same-title replacement pairing",
            baseline && arrived && gone.Removed.SequenceEqual(["windows:App:2"])
            && replaced.Arrived is [{ Replaces: "windows:App:3" }] && replaced.Removed.Count == 0);

        list.ExpectBaseline(WindowsNoticeBaseline.Resume);
        var resumed = list.Compare([1, 4, 6, 5], id => Input(id));
        var after = Read(list, 1, 4, 5, 6, 7);
        var fresh = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        fresh.ExpectBaseline(WindowsNoticeBaseline.Start);
        fresh.ExpectBaseline(WindowsNoticeBaseline.Resume);
        bool startWins = fresh.Baseline == WindowsNoticeBaseline.Start && Read(fresh, 1, 2, 3) is { Arrived.Count: 0, Missed.Count: 0 };
        fresh.Reset();
        var empty = Read(fresh);
        check("WindowsNoticeList: Resume yields missed oldest-first, Start outranks Resume, and Reset forgets without removals",
            resumed.Arrived.Count == 0 && resumed.Missed.Select(i => i.InstanceKey).SequenceEqual(["windows:App:5", "windows:App:6"])
            && after.Arrived.Count == 1 && startWins && empty.Removed.Count == 0 && fresh.Newest == 0 && !fresh.Confirmed);

        var calls = 0;
        var odd = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        Read(odd, 1);
        var skipped = odd.Compare([1, 2, 2, 3], id => { calls++; return id == 2 ? null : Input(id, minute: 10 - (int)id); });
        var again = odd.Compare([1, 2, 3], id => { calls++; return Input(id); });
        var order = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        Read(order);
        var sorted = order.Compare([8, 9], id => Input(id, minute: id == 8 ? 30 : 20));
        check("WindowsNoticeList: skips unreadable once, deduplicates ids, and sorts arrivals oldest first",
            skipped.Arrived.Select(i => i.InstanceKey).SequenceEqual(["windows:App:3"]) && calls == 2 && again.Arrived.Count == 0
            && sorted.Arrived.Select(i => i.InstanceKey).SequenceEqual(["windows:App:9", "windows:App:8"]));
    }

    private static void IconsAndIntake(Action<string, bool> check)
    {
        var now = new DateTime(2026, 10, 24, 9, 0, 0, DateTimeKind.Utc);
        var gate = new IntakeGate(3, TimeSpan.FromSeconds(10));
        bool filled = gate.Admit(0) && gate.Admit(1) && gate.Admit(2) && !gate.Admit(3) && !gate.Admit(9_999) && gate.Admit(10_000) && !gate.Admit(10_000);
        check("Icon mark & IntakeGate: marks daily or on clock-back, and slides rate-limit window per gate",
            !NoticeIconStore.NeedsMark(now.AddHours(-23), now) && NoticeIconStore.NeedsMark(now.AddDays(-1), now)
            && NoticeIconStore.NeedsMark(now.AddDays(3), now) && !NoticeIconStore.NeedsMark(now.AddSeconds(5), now)
            && filled && new IntakeGate(1, TimeSpan.FromSeconds(10)).Admit(6));
    }

    // Security guards: AppId shell safety and local Windows/Linux icon path containment.
    private static void SecurityGuards(Action<string, bool> check)
    {
        check("AppIds: accepts valid packaged/desktop AUMIDs and refuses switches, paths, shell names, and overlong ids",
            WindowsNoticeList.IsAppId("Microsoft.WindowsAlarms_8wekyb3d8bbwe!App")
            && WindowsNoticeList.IsAppId(@"{6D809377-6AF0-444B-8957-A3773F02200E}\Vendor\app.exe")
            && WindowsNoticeList.IsAppId(new string('a', 512))
            && new[] { "-x", "/x", @"\x", ".x", "a..b", "a,b", "a:b", "shell:x", "a\"b", "'a'", new string('a', 513), "", "a/b", "a\tb" }.All(id => !WindowsNoticeList.IsAppId(id)));

        string[] badWindows =
        [
            @"\\server\share\a.png", @"\\?\C:\a.png", @"\\.\pipe\x", @"\\?\UNC\server\share\a.png", "//server/share/a.png", @"C:a.png", @"C:\a\..\b.png",
            @"C:\a.png:stream", @"C:\a\\b.png", @"C:\a*.png", "C:\\a\".png", "1:\\a.png", "C:\\"
        ];
        check("Icon paths: accepts local Windows/Linux icons and refuses UNC, device, traversal, ADS, web, and overlong paths",
            NoticeIntake.IsLocalWindowsPath(@"C:\icons\a.png") && NoticeIntake.IsLocalWindowsPath("D:/icons/a.png")
            && badWindows.All(path => !NoticeIntake.IsLocalWindowsPath(path))
            && NoticeIntake.IconRef("file://server/share/a.png", NoticeOrigin.Cli, null) is null
            && NoticeIntake.IconRef("https://example.com/a.png", NoticeOrigin.Cli, null) is null
            && NoticeIntake.IconRef(@"C:\" + new string('a', 1022), NoticeOrigin.Cli, null) is null
            && NoticeIntake.IconRef(@"C:\" + new string('a', 1021), NoticeOrigin.Cli, null) is not null
            && NoticeIntake.IconRef("C:\\a\u0001.png", NoticeOrigin.Cli, null) is null
            && NoticeIntake.IsLinuxIcon("/usr/share/icons/a.png") && NoticeIntake.IsLinuxIcon("firefox")
            && new[] { "../x", "/a/../b", "..", "//x", "a/b", "C:/x", @"a\b", "a*" }.All(icon => !NoticeIntake.IsLinuxIcon(icon))
            && NoticeIntake.IconRef("../x", NoticeOrigin.Wsl, "Ubuntu") is null);
    }

    private static NoticeInput Toast(uint id) => new()
    {
        Origin = NoticeOrigin.Windows, AppKey = "windows:App", AppName = "App", InstanceKey = "w:" + id, Title = "t" + id, CreatedAt = T0.AddSeconds(id)
    };

    private static void Probe(Action<string, bool> check)
    {
        check("ProbeIds: probes next id, widens after skipped id, and avoids uint overflow",
            WindowsNoticePace.ProbeIds(100, T0, DateTimeOffset.MinValue).SequenceEqual([101u])
            && WindowsNoticePace.ProbeIds(100, T0, T0.AddMinutes(1)).SequenceEqual([101u, 102u, 103u])
            && WindowsNoticePace.ProbeIds(100, T0.AddMinutes(1), T0.AddMinutes(1)).SequenceEqual([101u])
            && WindowsNoticePace.ProbeIds(uint.MaxValue - 1, T0, T0.AddMinutes(1)).SequenceEqual([uint.MaxValue]));

        var list = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        list.Compare([10u], Toast);
        list.Compare([10u, 11u], Toast);
        list.Compare([10u, 11u, 13u], Toast);
        bool sawSkip = list.SkippedProbe && list.Newest == 13;
        list.Compare([10u, 11u, 13u], Toast);
        bool clearedSkip = !list.SkippedProbe;
        list.ExpectBaseline(WindowsNoticeBaseline.Resume);
        list.Compare([10u, 11u, 13u, 30u], Toast);
        var unconfirmed = new WindowsNoticeList(TimeSpan.FromSeconds(15));
        unconfirmed.Compare([10u], Toast);
        unconfirmed.Compare([10u, 20u], Toast);
        check("SkippedProbe & MayRead: detects post-confirmation gaps only (not resume), and bounds hung full reads",
            sawSkip && clearedSkip && !list.SkippedProbe && !unconfirmed.SkippedProbe
            && WindowsNoticePace.MayRead([], T0) && !WindowsNoticePace.MayRead([T0.AddMinutes(-1)], T0)
            && WindowsNoticePace.MayRead([T0 - WindowsNoticePace.StuckAfter], T0)
            && !WindowsNoticePace.MayRead([T0.AddMinutes(-25), T0.AddMinutes(-10)], T0)
            && WindowsNoticePace.MayRead([T0.AddHours(-2), T0.AddHours(-1)], T0));
    }
}
