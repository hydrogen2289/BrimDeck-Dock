using System.Net;
using System.Net.Http;
using BrimDeck.Core;

internal static class AntigravityUsageTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        var now = DateTimeOffset.Now;
        var desktopFolder = Path.Combine(root, "antigravity", "conversations");
        var cliFolder = Path.Combine(root, "antigravity-cli", "conversations");
        Directory.CreateDirectory(desktopFolder); Directory.CreateDirectory(cliFolder);
        var desktopDb = Path.Combine(desktopFolder, "desktop.db"); var cliDb = Path.Combine(cliFolder, "cli.db");
        File.WriteAllText(desktopDb, ""); File.WriteAllText(cliDb, "");
        var fake = new Databases();
        fake.Steps[desktopDb] = [Step(now.AddHours(-1), "m1", input: 5000, output: 60, cacheRead: 12000), Step(now.AddHours(-1), "m1", 5000, 60, 12000), Step(now.AddDays(-40), "old", 5, 5, 0)];
        fake.Models[desktopDb] = [Generation("m1", "gemini-3.8-flash")];
        fake.Steps[cliDb] = [Step(now.AddMinutes(-5), "c1", 12000, 150, 0)];
        fake.Models[cliDb] = [Generation("c1", "gemini-3.8-flash")];

        var snapshot = new ProviderSnapshot(ProviderId.Antigravity);
        new AntigravityUsage().Read(snapshot, fake, [desktopFolder, cliFolder], now.AddDays(-29), now);
        var orchestratedDb = Path.Combine(desktopFolder, "orchestrated.db"); File.WriteAllText(orchestratedDb, "");
        fake.Steps[orchestratedDb] = [Step(now.AddMinutes(-9), "o1", 100, 10, 0, 1667), Step(now.AddMinutes(-8), "w1", 50, 5, 0, 1669),
            Step(now.AddMinutes(-7), "k1", 70, 7, 0, 1667), Step(now.AddMinutes(-6), "x1", 30, 3, 0, 1999), Step(now.AddMinutes(-5), "p1", 20, 2, 0, 1402)];
        fake.Models[orchestratedDb] = [Generation("o1", "gemini-pro-orchestrator", "Orchestrator (Carbon)", 1667),
            Generation("w1", "gemini-flash-worker-agy", "Gemini 4 Hydrogen (Orchestrator)", 1669), Generation("p1", "claude-opus-5-5-high", "", 1402)];
        var orchestrated = new ProviderSnapshot(ProviderId.Antigravity);
        new AntigravityUsage().Read(orchestrated, fake, [desktopFolder], now.AddDays(-29), now);
        TokenEntry Orch(string id) => orchestrated.Entries.Single(e => e.Key == "ag:" + id);
        var missing = new ProviderSnapshot(ProviderId.Antigravity);
        new AntigravityUsage().Read(missing, fake, [Path.Combine(root, "none")], now.AddDays(-29), now);
        check("Antigravity parses desktop/CLI protobuf steps, deduplicates, maps orchestrated display/price/checkpoint models, and marks missing folders unavailable",
            snapshot.UsageAvailable && snapshot.Entries.Select(e => e.Key).OrderBy(k => k).SequenceEqual(["ag:c1", "ag:m1"])
            && snapshot.Entries.Single(e => e.Key == "ag:m1") is { Input: 5000, CacheRead: 12000, Output: 60, Model: "gemini-3.8-flash", PriceModel: null }
            && Orch("o1") is { Model: "Orchestrator (Carbon)", PriceModel: "carbon" }
            && Orch("w1") is { Model: "Gemini 4 Hydrogen (Orchestrator)", PriceModel: "gemini-4-hydrogen" }
            && Orch("p1") is { Model: "claude-opus-5-5-high", PriceModel: null }
            && Orch("k1") is { Model: "Orchestrator (Carbon)", PriceModel: "carbon" } && Orch("x1") is { Model: "", PriceModel: null }
            && !missing.UsageAvailable);

        fake.FailSteps = true;
        var partial = new ProviderSnapshot(ProviderId.Antigravity);
        new AntigravityUsage().Read(partial, fake, [desktopFolder], now.AddDays(-29), now);
        check("Antigravity discards incomplete SQLite results even after rows were delivered",
            !partial.UsageComplete && partial.Entries.Count == 0);

        var daemon = Path.Combine(root, "antigravity", "daemon"); Directory.CreateDirectory(daemon);
        File.WriteAllText(Path.Combine(daemon, "hub_64335.json"), """{"pid":29156,"httpsPort":64334,"httpPort":64335,"lsVersion":"2.32.1","csrfToken":"token-a"}""");
        File.WriteAllText(Path.Combine(daemon, "hub_1.json"), """{"pid":1,"httpsPort":0,"httpPort":0,"csrfToken":"no-port"}""");
        File.WriteAllText(Path.Combine(daemon, "hub_3.json"), "{not json");
        File.WriteAllText(Path.Combine(daemon, "other.json"), """{"pid":4,"httpsPort":10,"httpPort":11,"csrfToken":"other"}""");
        check("Antigravity ReadLanguageServers parses valid hub files and skips incomplete/malformed/other files",
            AntigravityUsage.ReadLanguageServers(daemon).SequenceEqual([new AntigravityUsage.LanguageServer(29156, 64334, 64335, "token-a")]));

        CliSwitch(root, now, check);
        CliFallback(root, check);
        RetainedReading(root, check);
        ProbeAndClassify(check);
        WslLanguageServerDiscovery(root, check);
        PrefixPricing(root, now, check);
    }

    private static void CliSwitch(string root, DateTimeOffset now, Action<string, bool> check)
    {
        var saved = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Antigravity }] }))!;
        foreach (var app in saved["Apps"]!.AsArray()) app!.AsObject().Remove("AntigravityCli");
        bool defaultOff = !SettingsMigrations.Read(saved.ToJsonString()).Apps.Single().AntigravityCli;

        var fake = new Databases { Report = $"Gemini Models\tWeekly Limit Remaining\t96%\t{now.AddDays(2).ToUniversalTime():O}" };
        using var service = new UsageService(fake, DataLocations.Resolve(root, root, root, null, null), clock: () => now);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Antigravity, AntigravityCli = true }] };
        settings.Normalize();
        ProviderSnapshot Read() => service.RefreshAsync(settings).GetAwaiter().GetResult().Single(x => x.Id == ProviderId.Antigravity);
        bool onWorks = Read().Source == "Antigravity CLI" && fake.Calls == 1;
        settings.Apps[0].AntigravityCli = false;
        var off = Read();
        settings.Apps = [new AppEntry { QuotaSource = ProviderId.Antigravity, AntigravityCli = false }, new AppEntry { QuotaSource = ProviderId.Antigravity, AntigravityCli = true }];
        settings.Normalize(); now = now.AddMinutes(5);
        check("Antigravity CLI switch defaults off, stops CLI when disabled, and runs if any Antigravity row enables it",
            defaultOff && onWorks && fake.Calls == 1 && !off.LiveQuota && off.Quotas.Count == 0
            && Read().Source == "Antigravity CLI" && fake.Calls == 2);
    }

    private static void CliFallback(string root, Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.FromHours(8));
        var fake = new Databases { Report = "Gemini Models\tWeekly Limit Remaining\t96%\t2026-11-25T02:00:10Z\nbad row\nClaude and GPT models\tFive Hour Limit Remaining\t0%\t2026-11-23T18:00:00Z" };
        using var service = new UsageService(fake, DataLocations.Resolve(root, root, root, null, null), clock: () => now)
        {
            Deadline = TimeSpan.FromSeconds(5), AntigravityCliWait = TimeSpan.FromSeconds(2), AntigravityCliTimeout = TimeSpan.FromSeconds(30)
        };
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Antigravity, AntigravityCli = true }] };
        settings.Normalize();
        ProviderSnapshot Read() => service.RefreshAsync(settings).GetAwaiter().GetResult().Single(x => x.Id == ProviderId.Antigravity);

        var first = Read();
        bool failuresRetainAndRecover = true;
        foreach (var failure in new[] { AntigravityCliStatus.NetworkUnavailable, AntigravityCliStatus.AuthRequired, AntigravityCliStatus.TimedOut })
        {
            fake.CliResult = new(failure);
            var stale = Read();
            fake.CliResult = null;
            failuresRetainAndRecover &= stale.IsStale && stale.QuotaTime == first.QuotaTime && !Read().IsStale;
        }
        check("CLI fallback parses grouped quotas, retains last valid quota on transient/auth/timeout errors, and recovers next refresh",
            first.LiveQuota && first.Source == "Antigravity CLI"
            && first.Quotas is [{ Label: "Gemini · 每周", UsedPercent: 4, Minutes: 10080 }, { UsedPercent: 100, Minutes: 300 }]
            && first.Quotas[0].ResetAt == DateTimeOffset.Parse("2026-11-25T02:00:10Z") && failuresRetainAndRecover);

        // Failing local endpoint must NOT spawn CLI; slow CLI completes in background without blocking.
        now = now.AddMinutes(10);
        using var reserved = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        fake.Endpoints = [new LocalEndpoint(((IPEndPoint)reserved.LocalEndPoint!).Port, "http", "t")];
        var localDown = Read();
        fake.Endpoints = [];
        now = now.AddMinutes(10);
        var release = new TaskCompletionSource(); var finished = new TaskCompletionSource<bool>(); var entered = new TaskCompletionSource();
        service.BackgroundReadFinished += firstRead => finished.TrySetResult(firstRead);
        fake.OnCliRead = async ct => { entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        var pending = Read();
        entered.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        release.SetResult();
        finished.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        fake.OnCliRead = null; now = now.AddSeconds(5);
        var afterBg = service.RefreshAsync(settings, backgroundCompletion: true).GetAwaiter().GetResult().Single(x => x.Id == ProviderId.Antigravity);
        bool noExtraAfterBg = fake.Calls == 8;
        now = now.AddMinutes(5);
        using var lifetime = new CancellationTokenSource();
        fake.OnCliRead = ct => { lifetime.Cancel(); return Task.FromCanceled(ct); };
        bool cancelled = false;
        try { service.RefreshAsync(settings, lifetime.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { cancelled = true; }
        check("Failing local endpoint does not spawn CLI, slow CLI finishes in background without re-calling, and cancellation propagates",
            localDown.IsStale && localDown.StatusLabel == "服务暂不可用" && localDown.Quotas.Count > 0
            && pending.IsStale && pending.Quotas.Count > 0 && !afterBg.IsStale && noExtraAfterBg && fake.Calls == 9 && cancelled);
    }

    private static void RetainedReading(string root, Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.FromHours(8));
        var fake = new Databases();
        using var service = new UsageService(fake, DataLocations.Resolve(root, root, root, null, null), clock: () => now);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Antigravity, AntigravityCli = true }] };
        settings.Normalize();
        var restored = new ProviderSnapshot(ProviderId.Antigravity)
        {
            Plan = "Google AI Pro", QuotaTime = now.AddMinutes(-15), IsStale = true, Source = "Antigravity CLI",
            Metrics = [UsageMetric.FromQuota(new("Gemini · 5 小时", 35, now.AddHours(1), 300)), UsageMetric.FromQuota(new("Gemini · 每周", 12, now.AddDays(3), 10080))]
        };
        var store = new UsageLastSeen(Path.Combine(root, "antigravity-retained.json"), () => now);
        store.Save([restored], settings);
        bool cliOriginKept = store.Load(settings).Single().Source == "Antigravity CLI";
        settings.Apps[0].AntigravityCli = false;
        bool cliHiddenWhenOff = store.Load(settings).All(x => x.Metrics.Count == 0);
        restored.Source = "Antigravity";
        store.Save([restored], settings);
        service.RestoreLastReadings(store.Load(settings));
        ProviderSnapshot Read() => service.RefreshAsync(settings).GetAwaiter().GetResult().Single(x => x.Id == ProviderId.Antigravity);
        var closed = Read();
        now = now.AddHours(2); var partial = Read();
        now = now.AddHours(24); var expired = Read();
        check("Retained Antigravity readings preserve CLI provenance, stay visible when closed, drop reset windows, and expire after MaxAge",
            cliOriginKept && cliHiddenWhenOff && closed.LiveQuota && closed.IsStale && closed.Quotas.Count == 2 && fake.Calls == 0
            && partial.LiveQuota && partial.Quotas is [{ Label: "Gemini · 每周", UsedPercent: 12 }]
            && !expired.LiveQuota && expired.Quotas.Count == 0);
    }

    private static void ProbeAndClassify(Action<string, bool> check)
    {
        var valid = "Gemini Models\tWeekly Limit Remaining\t80%\t2026-11-25T02:00:10Z";
        check("CLI output classifier distinguishes Ok, AuthRequired (OAuth URL/login stderr), NetworkUnavailable, and Failed",
            AntigravityUsage.ClassifyCliOutput(0, valid, "info: cached").Status == AntigravityCliStatus.Ok
            && AntigravityUsage.ClassifyCliOutput(1, "Open this URL: https://accounts.google.com/o/oauth2/v2/auth?client_id=x", "").Status == AntigravityCliStatus.AuthRequired
            && AntigravityUsage.ClassifyCliOutput(1, "", "Error: not signed in, please login").Status == AntigravityCliStatus.AuthRequired
            && AntigravityUsage.ClassifyCliOutput(1, "", "Post https://accounts.google.com/oauth2: dial tcp 142.250.0.1:443: i/o timeout").Status == AntigravityCliStatus.NetworkUnavailable
            && AntigravityUsage.ClassifyCliOutput(1, "", "unexpected internal error").Status == AntigravityCliStatus.Failed);
    }

    private static void WslLanguageServerDiscovery(string root, Action<string, bool> check)
    {
        const string connectCmd = """C:\Windows\System32\wsl.exe -d Ubuntu-26.04 --exec sh -c 'exec "$HOME/.antigravity-server/bin/2.40.0/language_server" --standalone --override_ide_name antigravity --subclient_type hub'""";
        const string quotedCmd = """wsl.exe --distribution="Ubuntu 24.04" --exec /home/u/.antigravity-server/bin/2.40.0/language_server --app_data_dir antigravity""";
        const string defaultCmd = """wsl.exe --exec /home/u/.antigravity-server/bin/2.40.0/language_server --override_ide_name antigravity""";
        const string unrelatedCmd = """wsl.exe -d Ubuntu-26.04 -- ls -d fake-distro""";
        const string traversalCmd = """wsl.exe -d ..\evil --exec /home/u/.antigravity-server/bin/2.40.0/language_server --override_ide_name antigravity""";
        bool cmdlineParseOk = AntigravityUsage.ParseWslAntigravityDistro(connectCmd, "Debian") == "Ubuntu-26.04"
            && AntigravityUsage.ParseWslAntigravityDistro(quotedCmd, "Debian") == "Ubuntu 24.04"
            && AntigravityUsage.ParseWslAntigravityDistro(defaultCmd, "Ubuntu-26.04") == "Ubuntu-26.04"
            && AntigravityUsage.ParseWslAntigravityDistro(unrelatedCmd, "Debian") is null
            && AntigravityUsage.ParseWslDistroArg(unrelatedCmd, "Debian") == "Ubuntu-26.04"
            && AntigravityUsage.ParseWslDistroArg("wsl.exe --list --verbose", "Debian") is null
            && AntigravityUsage.ParseWslDistroArg("wsl.exe -l -q", "Debian") is null
            && AntigravityUsage.ParseWslDistroArg("wsl.exe --status", "Debian") is null
            && AntigravityUsage.ParseWslDistroArg("wsl.exe --terminate Ubuntu-26.04", "Debian") is null
            && AntigravityUsage.ParseWslAntigravityDistro(traversalCmd, "Debian") is null;

        var runningOnlyUbuntu = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Ubuntu-26.04" };
        var mgmtTargets = AntigravityUsage.ResolveWslTargets(
            [(100, "wsl.exe --list --verbose"), (101, "wsl.exe -d Debian --exec /home/u/.antigravity-server/bin/2.40.0/language_server --override_ide_name antigravity")],
            "Debian", runningOnlyUbuntu, guessFromAnyWsl: true);
        var activeDirectTargets = AntigravityUsage.ResolveWslTargets(
            [(100, "wsl.exe --list --verbose"), (102, connectCmd)],
            "Debian", runningOnlyUbuntu, guessFromAnyWsl: true);
        var activeInferredTargets = AntigravityUsage.ResolveWslTargets(
            [(103, unrelatedCmd), (104, "wsl.exe --list --verbose")],
            "Debian", runningOnlyUbuntu, guessFromAnyWsl: true);
        bool targetFilterOk = mgmtTargets.Count == 0
            && activeDirectTargets.Count == 1 && activeDirectTargets.TryGetValue("Ubuntu-26.04", out var dt) && dt == (102, true)
            && activeInferredTargets.Count == 1 && activeInferredTargets.TryGetValue("Ubuntu-26.04", out var it) && it == (103, false)
            && AntigravityUsage.ResolveWslTargets([(102, connectCmd)], "Ubuntu-26.04", new HashSet<string>(StringComparer.OrdinalIgnoreCase), guessFromAnyWsl: true).Count == 0
            // Without forwarding, a terminal's wsl.exe is not looked behind.
            && AntigravityUsage.ResolveWslTargets([(103, unrelatedCmd)], "Debian", runningOnlyUbuntu, guessFromAnyWsl: false).Count == 0;

        // Real filesystem simulation of a WSL distro root with live server, stale hub file, and reused PID.
        string wslRoot = Path.Combine(root, "wsl-antigravity");
        string daemonDir = Path.Combine(wslRoot, "home", "alice", ".gemini", "antigravity", "daemon");
        Directory.CreateDirectory(daemonDir);
        Directory.CreateDirectory(Path.Combine(wslRoot, "proc", "4100"));
        Directory.CreateDirectory(Path.Combine(wslRoot, "proc", "4200"));
        Directory.CreateDirectory(Path.Combine(wslRoot, "proc", "4300"));
        File.WriteAllBytes(Path.Combine(wslRoot, "proc", "4100", "cmdline"),
            System.Text.Encoding.UTF8.GetBytes("/home/alice/.antigravity-server/bin/2.40.0/language_server\0--override_ide_name\0antigravity\0"));
        File.WriteAllBytes(Path.Combine(wslRoot, "proc", "4200", "cmdline"),
            System.Text.Encoding.UTF8.GetBytes("/usr/bin/python3\0-m\0http.server\0"));
        File.WriteAllBytes(Path.Combine(wslRoot, "proc", "4300", "cmdline"),
            System.Text.Encoding.UTF8.GetBytes("/home/alice/.local/bin/agy\0--hub\0--csrf_token=x\0"));
        File.WriteAllText(Path.Combine(daemonDir, "hub_46281.json"), """{"pid":4100,"httpsPort":46280,"httpPort":46281,"lsVersion":"2.40.0","csrfToken":"tok-wsl-1"}""");
        File.WriteAllText(Path.Combine(daemonDir, "hub_46299.json"), """{"pid":9999,"httpsPort":46298,"httpPort":46299,"lsVersion":"2.40.0","csrfToken":"tok-stale"}""");
        File.WriteAllText(Path.Combine(daemonDir, "hub_46300.json"), """{"pid":4200,"httpsPort":46301,"httpPort":46300,"lsVersion":"2.40.0","csrfToken":"tok-reused"}""");
        File.WriteAllText(Path.Combine(daemonDir, "hub_46400.json"), """{"pid":4300,"httpsPort":46401,"httpPort":46400,"lsVersion":"2.40.0","csrfToken":"tok-agy-hub"}""");

        var servers = AntigravityUsage.ReadWslLanguageServers(wslRoot);
        bool fsOk = servers.Count == 2
            && servers.Any(s => s is { ProcessId: 4100, HttpsPort: 46280, HttpPort: 46281, Token: "tok-wsl-1" })
            && servers.Any(s => s is { ProcessId: 4300, HttpsPort: 46401, HttpPort: 46400, Token: "tok-agy-hub" })
            && !AntigravityUsage.IsWslLanguageServerCmdline(System.Text.Encoding.UTF8.GetBytes("/home/alice/.local/bin/agy\0-p\0/usage\0"));

        check("Antigravity WSL discovery parses wsl.exe distros, blocks path traversal, validates /proc cmdline, filters running distros, and skips stale/reused PIDs",
            cmdlineParseOk && targetFilterOk && fsOk);

        check("Antigravity WSL: mirrored networking is read from .wslconfig ([wsl2] over [experimental], comments and quotes ignored)",
            !AntigravityUsage.MirroredNetworking(null)
            && !AntigravityUsage.MirroredNetworking("[wsl2]\r\n")
            && AntigravityUsage.MirroredNetworking("[wsl2]\r\nmemory=8GB\r\nnetworkingMode=mirrored\r\n")
            && AntigravityUsage.MirroredNetworking("﻿[WSL2]\nNetworkingMode = \"Mirrored\" # comment\n")
            && !AntigravityUsage.MirroredNetworking("[wsl2]\n# networkingMode=mirrored\n")
            && !AntigravityUsage.MirroredNetworking("[wsl2]\nnetworkingMode=NAT\n")
            && !AntigravityUsage.MirroredNetworking("[boot]\nnetworkingMode=mirrored\n")
            && AntigravityUsage.MirroredNetworking("[experimental]\nnetworkingMode=mirrored\n")
            && !AntigravityUsage.MirroredNetworking("[wsl2]\nnetworkingMode=nat\n[experimental]\nnetworkingMode=mirrored\n"));

        // NAT: only a WSL forwarder, never System (HTTP.sys, SMB) and never a port nobody forwards. Mirrored: no ordinary program.
        (int, string) relay = (7100, "wslrelay.exe"), system = (4, ""), other = (7200, "node.exe");
        check("Antigravity WSL: a port is used only when it leads to WSL (NAT needs wslrelay; mirrored refuses other programs)",
            AntigravityUsage.ReachesWsl([relay], mirrored: false)
            && !AntigravityUsage.ReachesWsl([], mirrored: false)
            && !AntigravityUsage.ReachesWsl([system], mirrored: false)
            && !AntigravityUsage.ReachesWsl([relay, other], mirrored: false)
            && AntigravityUsage.ReachesWsl([], mirrored: true)
            && AntigravityUsage.ReachesWsl([system], mirrored: true)
            && AntigravityUsage.ReachesWsl([relay], mirrored: true)
            && !AntigravityUsage.ReachesWsl([other], mirrored: true)
            && !AntigravityUsage.ReachesWsl([system, other], mirrored: true));

        // A scan runs when due; while nothing is found, every 10 s for 2 minutes after the last change of wsl.exe processes; never otherwise.
        const long changed = 1_000_000;
        check("Antigravity WSL: the scan runs on a change, retries briefly while nothing is found, then stops",
            AntigravityUsage.WslScanDue(due: true, found: true, changed + 600_000, changed, changed + 590_000)
            && AntigravityUsage.WslScanDue(due: false, found: false, changed + 20_000, changed, changed + 10_000)
            && !AntigravityUsage.WslScanDue(due: false, found: false, changed + 15_000, changed, changed + 10_000)
            && !AntigravityUsage.WslScanDue(due: false, found: false, changed + 130_000, changed, changed + 110_000)
            && !AntigravityUsage.WslScanDue(due: false, found: true, changed + 20_000, changed, changed + 10_000));
    }

    private static void PrefixPricing(string root, DateTimeOffset now, Action<string, bool> check)
    {
        var folder = Path.Combine(root, "antigravity-prefix-prices"); Directory.CreateDirectory(folder);
        TokenPrices Price(int n) => new(n * .000001m, n * .000005m, n * .0000001m, null, null);
        var catalog = new (string Id, int N)[]
        {
            ("anthropic/claude-opus-5.5", 5), ("anthropic/claude-opus-5", 21), ("google/gemini-3.8-flash", 2),
            ("google/gemini-3.5-flash", 7), ("google/gemini-3.5-flash-lite", 8), ("google/gemini-3.1-pro-preview", 9), ("google/gemini-3.1-pro-preview-customtools", 10),
            ("openai/gpt-oss-120b", 11), ("openai/gpt-5", 15), ("openai/gpt-5.1-codex-max", 17),
            ("google/gemini-3-carbon", 23), ("google/gemini-4-carbon", 24), ("google/gemini-4-carbon:batch", 25), ("google/gemini-4.5-carbon-preview", 26), ("google/gemini-4-hydrogen", 27)
        };
        File.WriteAllText(Path.Combine(folder, "model-prices.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            updatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            models = catalog.Select(x => new ModelPrice(x.Id, Price(x.N), [])).ToArray()
        }));
        using var pricing = new Pricing(folder);
        var entry = new TokenEntry("ag:prefix", now, "", 1000, 2000, 0, 0, 100);
        decimal Cost(int n) { var p = Price(n); return 1000 * p.Input + 100 * p.Output + 2000 * p.CacheRead!.Value; }
        bool All(int n, params string[] names) => names.All(name => pricing.Estimate(entry with { Model = name }) == Cost(n));
        bool None(params string[] names) => names.All(name => pricing.Estimate(entry with { Model = name }) is null);

        check("Antigravity prefix pricing matches longest prefix, orchestrator family, and manual overrides while guarding tiers, minor versions, and non-Antigravity sources",
            All(5, "anthropic/claude-opus-5.5-thinking", "Claude-Opus-5-5-HIGH") && All(21, "claude-opus-5-high")
            && All(8, "gemini-3.5-flash-lite-low") && All(10, "gemini-3.1-pro-preview-customtools-high") && All(9, "gemini-3.1-pro-low") && All(11, "gpt-oss-120b-max")
            && None("claude-opus-5-7-high", "gemini-3.8-flash-lite-high", "gpt-5-max", "unknown-model-high", "other/gemini-3.8-flash-high")
            && pricing.Estimate(entry with { Key = "claude:prefix", Model = "claude-opus-5-5-high" }) is null
            && pricing.Estimate(entry with { Model = "Orchestrator (Carbon)", PriceModel = "carbon" }) == Cost(24)
            && pricing.Estimate(entry with { Model = "Orchestrator (Neon)", PriceModel = "neon" }) is null
            && pricing.TrySetManual("gemini-3.8-flash-control", Price(20), false, out _) && All(20, "gemini-3.8-flash-control") && All(2, "gemini-3.8-flash-high"));
    }

    private static byte[] Step(DateTimeOffset time, string id, long input, long output, long cacheRead, ulong model = 0) =>
        [.. Message(1, Varint(1, (ulong)time.ToUnixTimeSeconds())),
            .. Message(9, [.. model > 0 ? Varint(1, model) : [], .. Varint(2, (ulong)input), .. Varint(3, (ulong)output), .. Varint(5, (ulong)cacheRead), .. Message(7, Utf8(id))])];
    private static byte[] Generation(string id, string model, string display = "", ulong number = 0) =>
        Message(1, [.. Message(4, [.. number > 0 ? Varint(1, number) : [], .. Message(7, Utf8(id))]), .. Message(19, Utf8(model)),
            .. display.Length > 0 ? Message(21, Utf8(display)) : []]);
    private static byte[] Utf8(string text) => System.Text.Encoding.UTF8.GetBytes(text);
    private static byte[] Varint(int field, ulong value) => [.. Raw((ulong)(field << 3)), .. Raw(value)];
    private static byte[] Message(int field, byte[] data) => [.. Raw((ulong)(field << 3 | 2)), .. Raw((ulong)data.Length), .. data];
    private static byte[] Raw(ulong value) { var b = new List<byte>(); do { var v = (byte)(value & 0x7F); value >>= 7; b.Add(value == 0 ? v : (byte)(v | 0x80)); } while (value != 0); return [.. b]; }

    private sealed class Databases : IDesktopSources
    {
        public Dictionary<string, List<byte[]>> Steps { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<byte[]>> Models { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool FailSteps { get; set; }
        public List<LocalEndpoint> Endpoints { get; set; } = [];
        public string? Report { get; set; }
        public AntigravityCliResult? CliResult { get; set; }
        public int Calls { get; private set; }
        public Func<CancellationToken, Task>? OnCliRead { get; set; }
        public async Task<AntigravityCliResult> ReadAntigravityCliResultAsync(CancellationToken cancellation)
        {
            Calls++;
            if (OnCliRead is not null) await OnCliRead(cancellation);
            if (CliResult is { } explicitResult) return explicitResult;
            return string.IsNullOrWhiteSpace(Report) ? new(AntigravityCliStatus.Failed) : new(AntigravityCliStatus.Ok, Report);
        }
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>(Endpoints);
        public bool ReadBlobs(string database, string sql, Action<ReadOnlySpan<byte>> visit)
        {
            bool steps = sql.Contains("FROM steps");
            foreach (var row in (steps ? Steps : Models).GetValueOrDefault(database) ?? []) visit(row);
            return !steps || !FailSteps;
        }
    }
}
