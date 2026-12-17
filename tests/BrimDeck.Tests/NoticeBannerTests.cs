using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Windows' banner switch (NoticeBanners): AUMID safety, direct switching, ledger write-ahead/restore, user-released
// tracking, crash-pending recovery, non-DWORD preservation, and ledger backup fallback.
internal static class NoticeBannerTests
{
    private sealed class FakeRegistry : IBannerRegistry
    {
        public readonly Dictionary<string, Dictionary<string, int>> Keys = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, BannerValue> Others = new(StringComparer.OrdinalIgnoreCase);
        public bool FailWrites, Ignore;
        public int Writes;

        public BannerReading Read(string appId) => Keys.TryGetValue(appId, out var values)
            ? new(true, values.TryGetValue("ShowBanner", out var banner) ? banner : null, values.TryGetValue("Enabled", out var enabled) ? enabled : null,
                Others.TryGetValue(appId, out var other) ? other : null)
            : new(false, null, null);

        public void Write(string appId, int? showBanner)
        {
            if (FailWrites) throw new UnauthorizedAccessException();
            Writes++;
            if (Ignore) return;
            Others.Remove(appId);
            if (showBanner is { } value) { if (!Keys.TryGetValue(appId, out var values)) Keys[appId] = values = []; values["ShowBanner"] = value; }
            else if (Keys.TryGetValue(appId, out var values)) values.Remove("ShowBanner");
        }

        public void WriteValue(string appId, BannerValue value)
        {
            if (FailWrites) throw new UnauthorizedAccessException();
            Writes++;
            if (!Keys.TryGetValue(appId, out var values)) Keys[appId] = values = [];
            values.Remove("ShowBanner"); Others[appId] = value;
        }

        public void DeleteKeyIfEmpty(string appId) { if (Keys.TryGetValue(appId, out var values) && values.Count == 0 && !Others.ContainsKey(appId)) Keys.Remove(appId); }
    }

    internal static void Run(string root, Action<string, bool> check)
    {
        IdsAndSwitch(check);
        Reconcile(check);
        ReleasedAndPending(check);
        OtherKindsAndLedger(root, check);
    }

    private static void IdsAndSwitch(Action<string, bool> check)
    {
        check("Banners Ids: accepts packaged, known-folder, and Edge web app AUMIDs; refuses paths, tray balloons, and traversal",
            NoticeBanners.Usable("Microsoft.VisualStudioCode") && NoticeBanners.Usable("Claude_pzs8sxrjxfjjc!Claude")
            && NoticeBanners.Usable(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe")
            && NoticeBanners.Usable("Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe!https://web.whatsapp.com/")
            && !NoticeBanners.Usable(@"C:\Git\cmd\git-gui.exe") && !NoticeBanners.Usable("https://example.com/")
            && !NoticeBanners.Usable("NotifyIconGeneratedAumid_123") && !NoticeBanners.Usable(@"..\..\Run")
            && !NoticeBanners.Usable("") && !NoticeBanners.Usable(new string('a', 257)));

        var registry = new FakeRegistry();
        registry.Keys["Off"] = new() { ["ShowBanner"] = 0 };
        registry.Keys["One"] = new() { ["ShowBanner"] = 1 };
        registry.Keys["Muted"] = new() { ["Enabled"] = 0 };
        bool readOk = NoticeBanners.Shown(registry, "NoKey") == true && NoticeBanners.Shown(registry, "One") == true
            && NoticeBanners.Shown(registry, "Off") == false && NoticeBanners.Shown(registry, "Muted") is null
            && !NoticeBanners.SetShown(registry, "Muted", false) && registry.Writes == 0;
        bool toggleOk = NoticeBanners.SetShown(registry, "One", false) && registry.Keys["One"]["ShowBanner"] == 0
            && NoticeBanners.SetShown(registry, "Off", true) && !registry.Keys["Off"].ContainsKey("ShowBanner");
        int writes = registry.Writes;
        check("Banners Switch: reads/toggles ShowBanner, skips muted/unchanged/invalid ids, and reports write/verify failures",
            readOk && toggleOk && NoticeBanners.SetShown(registry, "NoKey", true) && registry.Writes == writes
            && !NoticeBanners.SetShown(registry, @"C:\tool.exe", false)
            && !NoticeBanners.SetShown(new FakeRegistry { FailWrites = true }, "App", false)
            && !NoticeBanners.SetShown(new FakeRegistry { Ignore = true }, "App", false));
    }

    private static Dictionary<string, BannerState> Apply(HashSet<string> wanted, BannerLedger ledger, FakeRegistry registry, Func<bool>? save = null, bool? holding = null)
        => NoticeBanners.Reconcile(wanted, holding ?? wanted.Count > 0, ledger, registry, save ?? (() => true));

    private static void Reconcile(Action<string, bool> check)
    {
        var registry = new FakeRegistry();
        registry.Keys["Absent"] = new() { ["LastNotificationAddedTime"] = 1 };
        registry.Keys["One"] = new() { ["ShowBanner"] = 1 };
        var ledger = new BannerLedger();
        var all = new HashSet<string>(["NoKey", "Absent", "One"], StringComparer.OrdinalIgnoreCase);
        var states = Apply(all, ledger, registry);
        int writes = registry.Writes, saves = 0;
        Apply(all, ledger, registry, () => { saves++; return true; });
        bool turnedOff = states.Values.All(s => s == BannerState.TurnedOff) && all.All(id => registry.Read(id).ShowBanner == 0)
            && ledger.Find("NoKey") is { Previous: null, CreatedKey: true } && ledger.Find("One") is { Previous: 1, CreatedKey: false }
            && registry.Writes == writes && saves == 0;
        Apply([], ledger, registry);
        bool restoredExact = !registry.Keys.ContainsKey("NoKey") && !registry.Keys["Absent"].ContainsKey("ShowBanner")
            && registry.Keys["One"]["ShowBanner"] == 1 && ledger.Records.Count == 0;

        var used = new FakeRegistry(); var usedLedger = new BannerLedger();
        Apply(["New"], usedLedger, used); used.Keys["New"]["LastNotificationAddedTime"] = 5; Apply([], usedLedger, used);
        check("Banners Reconcile: records exact previous state, is idempotent, restores cleanly, and preserves keys Windows reused",
            turnedOff && restoredExact && used.Keys.TryGetValue("New", out var kept) && kept.Count == 1 && !kept.ContainsKey("ShowBanner"));

        var disabled = new FakeRegistry(); disabled.Keys["Off"] = new() { ["Enabled"] = 0 };
        var already = new FakeRegistry(); already.Keys["Quiet"] = new() { ["ShowBanner"] = 0 };
        var alreadyLedger = new BannerLedger();
        bool leftOff = Apply(["Off"], new BannerLedger(), disabled)["Off"] == BannerState.NotificationsOff && disabled.Writes == 0
            && Apply(["Quiet"], alreadyLedger, already)["Quiet"] == BannerState.AlreadyOff && already.Writes == 0;
        Apply([], alreadyLedger, already);

        var later = new FakeRegistry(); var laterLedger = new BannerLedger();
        Apply(["App"], laterLedger, later); later.Keys["App"]["Enabled"] = 0;
        bool restoredOnMute = Apply(["App"], laterLedger, later)["App"] == BannerState.NotificationsOff && laterLedger.Records.Count == 0;
        var changed = new FakeRegistry(); changed.Keys["Mine"] = new() { ["ShowBanner"] = 1 };
        var changedLedger = new BannerLedger();
        Apply(["Mine"], changedLedger, changed); changed.Keys["Mine"].Remove("ShowBanner"); Apply([], changedLedger, changed);
        check("Banners Reconcile: respects NotificationsOff, AlreadyOff, and externally modified values",
            leftOff && already.Keys["Quiet"]["ShowBanner"] == 0 && restoredOnMute && !changed.Keys["Mine"].ContainsKey("ShowBanner"));

        var noSave = new FakeRegistry(); var noSaveLedger = new BannerLedger();
        bool noWriteOnSaveFail = Apply(["App"], noSaveLedger, noSave, () => false)["App"] == BannerState.Failed && noSave.Writes == 0;
        var order = new FakeRegistry(); var orderLedger = new BannerLedger();
        bool? recordedFirst = null;
        Apply(["A", "B"], orderLedger, order, () => { recordedFirst ??= order.Writes == 0 && orderLedger.Records.Count == 2; return true; });
        var stuck = new FakeRegistry(); var stuckLedger = new BannerLedger();
        Apply(["App"], stuckLedger, stuck); stuck.FailWrites = true;
        bool stuckKeeps = Apply([], stuckLedger, stuck)["App"] == BannerState.Failed && stuckLedger.Records.Count == 1;
        stuck.FailWrites = false; Apply([], stuckLedger, stuck);
        check("Banners Reconcile: writes ledger before registry, leaves no record on write failure, and retries failed restore",
            noWriteOnSaveFail && recordedFirst == true
            && Apply(["App"], new BannerLedger(), new FakeRegistry { FailWrites = true })["App"] == BannerState.Failed
            && Apply(["App"], new BannerLedger(), new FakeRegistry { Ignore = true })["App"] == BannerState.Failed
            && stuckKeeps && stuckLedger.Records.Count == 0 && !stuck.Keys.ContainsKey("App"));
    }

    private static void ReleasedAndPending(Action<string, bool> check)
    {
        var registry = new FakeRegistry(); var ledger = new BannerLedger();
        var wanted = new HashSet<string>(["Rewrites", "Other"], StringComparer.OrdinalIgnoreCase);
        Apply(wanted, ledger, registry, holding: true);
        registry.Keys["Rewrites"]["ShowBanner"] = 1;
        var states = Apply(wanted, ledger, registry, holding: true);
        Apply([], ledger, registry, holding: true);
        bool keptAcrossQuit = ledger.Records.Count == 0 && ledger.IsReleased("Rewrites") && !registry.Keys.ContainsKey("Other");
        Apply([], ledger, registry, holding: false);
        check("Banners Released: user re-enabling banner releases it across quits until global switch turns off",
            states["Rewrites"] == BannerState.Released && keptAcrossQuit && ledger.Released.Count == 0 && registry.Keys["Rewrites"]["ShowBanner"] == 1);

        var pReg = new FakeRegistry(); pReg.Keys["App"] = new() { ["ShowBanner"] = 1 }; pReg.Keys["Gone"] = new() { ["ShowBanner"] = 1 };
        var pLedger = new BannerLedger { Records = [new() { AppId = "App", Previous = 1, Pending = true }, new() { AppId = "Gone", Previous = 1, Pending = true }] };
        var pStates = Apply(["App"], pLedger, pReg, holding: true);
        var uReg = new FakeRegistry(); uReg.Keys["App"] = new() { ["ShowBanner"] = 1 };
        var uLedger = new BannerLedger { Records = [new() { AppId = "App", Previous = null, Pending = true }] };
        Apply(["App"], uLedger, uReg, holding: true);
        var pendingAtSave = new List<bool>();
        var oLedger = new BannerLedger();
        Apply(["A"], oLedger, new FakeRegistry(), () => { pendingAtSave.Add(oLedger.Find("A")?.Pending == true); return true; }, holding: true);
        check("Banners Pending: recovers interrupted writes, drops unwanted pending, detects user override, and saves pending->committed",
            pStates["App"] == BannerState.TurnedOff && pReg.Keys["App"]["ShowBanner"] == 0 && pLedger.Find("App") is { Pending: false }
            && pLedger.Find("Gone") is null && pReg.Keys["Gone"]["ShowBanner"] == 1
            && uLedger.IsReleased("App") && pendingAtSave.SequenceEqual([true, false]));
    }

    private static void OtherKindsAndLedger(string root, Action<string, bool> check)
    {
        var registry = new FakeRegistry(); var text = new BannerValue("String", "1");
        registry.Keys["App"] = []; registry.Others["App"] = text;
        var ledger = new BannerLedger();
        Apply(["App"], ledger, registry, holding: true);
        bool recordedOther = ledger.Find("App") is { PreviousValue: { Kind: "String", Data: "1" } } && registry.Keys["App"]["ShowBanner"] == 0;
        Apply([], ledger, registry, holding: false);
        var odd = new FakeRegistry(); odd.Keys["Odd"] = new() { ["ShowBanner"] = 2 };
        var oddPath = Path.Combine(root, "banners-odd.json");
        var oddLedger = new BannerLedger();
        NoticeBanners.Reconcile(new HashSet<string> { "Odd" }, true, oddLedger, odd, () => oddLedger.Save(oddPath));
        var reloaded = BannerLedger.Load(oddPath);
        bool reloadedOdd = reloaded?.Find("Odd") is { Previous: 2 };
        if (reloaded is not null) NoticeBanners.Reconcile(new HashSet<string>(), false, reloaded, odd, () => reloaded.Save(oddPath));
        check("Banners OtherKinds: preserves non-DWORD values and non-0/1 DWORD values across reload and restore",
            recordedOther && registry.Others.TryGetValue("App", out var back) && back == text
            && reloadedOdd && odd.Keys["Odd"]["ShowBanner"] == 2 && !File.Exists(oddPath));

        string path = Path.Combine(root, "banners", BannerLedger.FileName);
        bool emptyRead = BannerLedger.Load(path) is { Records.Count: 0, Released.Count: 0 };
        var first = new BannerLedger { Records = [new() { AppId = "First", Previous = 1 }], Released = ["C"] };
        var second = new BannerLedger { Records = [new() { AppId = "First", Previous = 1 }, new() { AppId = "Second", Previous = null }] };
        bool savedBackup = first.Save(path) && second.Save(path) && File.Exists(path + BannerLedger.BackupSuffix) && BannerLedger.Load(path) is { Records.Count: 2 };
        File.WriteAllText(path, "{ cut off");
        bool fellBack = BannerLedger.Load(path) is { } fb && fb.Find("First") is not null && fb.Find("Second") is null;
        File.WriteAllText(path + BannerLedger.BackupSuffix, "also damaged");
        bool bothCorrupt = BannerLedger.Load(path) is null;
        File.WriteAllText(path, """{"Records":[{"AppId":"..\\Run","Previous":1},{"AppId":"Zero","Previous":0},{"AppId":"Good","Previous":1},{"AppId":"good","Previous":null}],"Released":["C:\\x.exe","Kept"]}""");
        bool sanitized = BannerLedger.Load(path) is { } cleaned && cleaned.Records is [{ AppId: "Good" }] && cleaned.Released.SequenceEqual(["Kept"]);
        new BannerLedger().Save(path);
        check("BannerLedger: round-trips, sanitizes invalid entries, falls back to backup on corruption, and deletes files when empty",
            emptyRead && savedBackup && fellBack && bothCorrupt && sanitized && !File.Exists(path) && !File.Exists(path + BannerLedger.BackupSuffix));

        var store = new SettingsStore(Path.Combine(root, "banner-settings"));
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, $$"""{"AppVersion":"{{ApplicationVersion.Parse(ApplicationVersion.Current).ToString(3)}}","NoticesEnabled":true,"NoticeAppsListed":true,"NoticeApps":[{"Key":"windows:App","Name":"App","Enabled":true,"Level":0,"HideBanner":true}]}""");
        check("Banners Settings: reads legacy HideBanner field cleanly", store.Load().NoticeRule("windows:App") is { Enabled: true, Name: "App" });
    }
}
