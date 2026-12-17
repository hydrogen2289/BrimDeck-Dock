using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

static class QoderUsageTests
{
    private const string TeamsUsage = """
        {"displayMode":"qoder","qoderUsage":{"userId":"user-2","userType":"teams","usageType":"credits","totalUsagePercentage":0.8,"isQuotaExceeded":false,
         "expiresAt":1795332718000,"userQuota":{"total":3000,"used":2409,"remaining":591,"percentage":0.8,"unit":"credits"},
         "orgResourcePackage":{"used":0,"remaining":8054,"percentage":0,"unit":"credits","cap":-1,"available":true}}}
        """;
    private const string TeamsPlan = """{"user_type":"teams","plan_tier_name":"Teams","is_personal_version":false,"is_paid_plan":true}""";
    private const string DaemonUsage = """
        {"userId":"user-1","userType":"personal_professional_trial","expiresAt":1796180759888,"isQuotaExceeded":false,"usageType":"credits",
         "userQuota":{"total":300,"used":30,"remaining":270,"percentage":10,"unit":"credits"},
         "addOnQuota":{"total":100,"used":0,"remaining":100,"percentage":0,"unit":"credits"},
         "dedicatedResourcePackages":[
          {"id":"pkg-sota","name":"sota","total":2000,"used":16,"remaining":1984,"expiresAt":1795230424931,"available":true,
           "displayLabels":[{"dimension":"title","valueI18n":{"en-US":"SOTA Exclusive Credits","zh-CN":"SOTA 专属积分"}}]},
          {"id":"pkg-gone","name":"gone","total":100,"used":0,"remaining":100,"available":false}]}
        """;
    private static JsonElement Json(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }

    public static async Task Run(string root, Action<string, bool> check)
    {
        // Parsing, LSP framing, desktop sign-in & host pinning.
        var reading = QoderUsage.Parse(Json(DaemonUsage), "Pro Trial");
        var ide = QoderUsage.Parse(Json("""{"userQuota":{"total":300,"used":300,"remaining":0},"orgResourcePackage":{"cap":1000,"used":250,"remaining":750},"isQuotaExceeded":true}"""), "");
        var teams = QoderUsage.ParsePresentation(Json(TeamsUsage), QoderUsage.PlanName(Json(TeamsPlan)));
        bool badThrows; try { QoderUsage.ParsePresentation(Json("""{"displayMode":"qoder"}"""), ""); badThrows = false; } catch (InvalidDataException) { badThrows = true; }
        check("Qoder parses personal/IDE/Teams credits, skips unavailable packages, handles enterprise/invalid, and frames LSP",
            reading.Metrics.Select(m => m.Id).SequenceEqual(["plan", "addon", "package:pkg-sota"])
            && reading.Metrics[0] is { Kind: MetricKind.Count, Total: 300m, Used: 30m } && reading.Metrics[2].Label == "SOTA 专属积分"
            && ide.Exceeded && ide.Metrics.Select(m => (m.Id, m.UsedPercent)).SequenceEqual([("plan", 100.0), ("organization", 25.0)])
            && teams is { Plan: "Teams" } && teams.Metrics[1] is { Total: 8054m, Used: 0m }
            && QoderUsage.ParsePresentation(Json("""{"displayMode":"enterprise","enterpriseUsage":{}}"""), "") is null && badThrows
            && QoderUsage.Unframe(QoderUsage.Frame("{\"id\":1}")) == "{\"id\":1}" && QoderUsage.Unframe("Content-Length: 0\r\n\r\n") is null);

        var signIn = QoderUsage.ParseDesktopSignIn("""{"authenticationContext":"[\"https://qoder.com\",\"https://openapi.qoder.sh\",\"m\",\"prod\"]","token":"dt-fixture","expiresAt":"2026-12-18T03:06:40Z"}""", QoderUsage.Global);
        var info = Path.Combine(root, "qoder-info.json");
        File.WriteAllText(info, """{"websocketPort":56510,"pid":54440}""");
        check("Qoder parses desktop sign-in (string/array context), pins HTTPS edition APIs, redacts token, and reads IDE port",
            signIn is { Token: "dt-fixture", Api: "https://openapi.qoder.sh" } && !signIn.ToString().Contains("dt-fixture")
            && QoderUsage.ParseDesktopSignIn("""{"authenticationContext":["https://qoder.cn","https://openapi.qoder.com.cn"],"token":"t"}""", QoderUsage.China)?.Api == "https://openapi.qoder.com.cn"
            && QoderUsage.ParseDesktopSignIn("""{"authenticationContext":"[\"https://openapi.example.com\",\"http://openapi.qoder.sh\"]","token":"t"}""", QoderUsage.Global)?.Api == "https://openapi.qoder.sh"
            && QoderUsage.Api("https://openapi.qoder.com.cn", QoderUsage.Global) is null && QoderUsage.Api("https://evilqoder.sh", QoderUsage.Global) is null
            && QoderUsage.Api("https://center.qoder.sh/", QoderUsage.Global) == "https://center.qoder.sh" && QoderUsage.ParseDesktopSignIn("not json", QoderUsage.Global) is null
            && QoderUsage.ReadIdePort(info) == 56510 && QoderUsage.ReadIdePort(Path.Combine(root, "none.json")) is null);

        Tokens(root, check);
        await Daemon(check);
        await Service(root, check);
    }

    private const string ModelList = """{"assistant":[{"name":"auto","displayName":"Auto"},{"name":"gfmodel","displayName":"GLM-5.3-Flash"}]}""";
    private static readonly string?[][] Replies =
    [
        ["m1", "s1", "1794971436710", """{"prompt_tokens":19795,"completion_tokens":8,"cached_tokens":2304}""", """{"model_key":"auto"}"""],
        ["m2", "s1", "1794971542321", """{"prompt_tokens":19459,"completion_tokens":93,"cached_tokens":19200}""", """{"model_key":"gfmodel"}"""],
        ["m3", "s2", "1794971600000", """{"prompt_tokens":100,"completion_tokens":5,"cached_tokens":0}""", """{"model_key":"newmodel"}"""],
        ["m4", "s2", "1794971600001", "not json", """{"model_key":"auto"}"""],
    ];

    private static void Tokens(string root, Action<string, bool> check)
    {
        var names = QoderUsage.ModelNames([[ModelList], [null], ["not json"]]);
        var roaming = Path.Combine(root, "qoder-tokens");
        var home = Path.Combine(root, "qoder-tokens-home", ".qoder");
        var desktop = new Desktop { Rows = Replies, Models = ModelList };
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(8));
        var now = new DateTimeOffset(2026, 11, 18, 18, 0, 0, TimeSpan.FromHours(8));
        ProviderSnapshot Read(bool? switchOn)
        {
            var s = new LogReader().Read(ProviderId.Qoder, home, now, start.LocalDateTime);
            QoderUsage.ReadTokens(s, desktop, roaming, home, QoderUsage.Global, start, now, switchOn);
            return s;
        }
        var empty = Read(true);
        var session = Path.Combine(home, "projects", "C--work"); Directory.CreateDirectory(session);
        File.WriteAllLines(Path.Combine(session, "92b5de98.jsonl"), [
            """{"type":"user","timestamp":"2026-11-18T03:53:39.600Z","message":{"role":"user","content":"hi"},"businessModelKey":"dfmodel","sessionId":"92b5de98"}""",
            """{"type":"assistant","timestamp":"2026-11-18T03:53:46.727Z","message":{"id":"m-1","model":"auto"},"requestTokenAnchor":{"requestId":"req-1"},"sessionId":"92b5de98"}""",
            """{"type":"assistant","timestamp":"2026-11-18T03:53:46.727Z","message":{"id":"m-1","model":"auto","usage":{"input_tokens":3713,"cache_read_input_tokens":2304,"output_tokens":8}},"requestTokenAnchor":{"requestId":"req-1"},"sessionId":"92b5de98"}"""]);
        Directory.CreateDirectory(Path.Combine(home, ".auth"));
        File.WriteAllText(Path.Combine(home, ".auth", "dynamic-texts.json"), """{"locales":{"en":{"modelSelector.item.dfmodel":"DeepSeek-Flash"}}}""");
        var database = QoderUsage.IdeDatabase(roaming, QoderUsage.Global);
        Directory.CreateDirectory(Path.GetDirectoryName(database)!); File.WriteAllText(database, "");
        var combined = Read(true);
        desktop.Rows = null;
        var partial = Read(true);
        check("Qoder combines CLI JSONL and IDE SQLite tokens, resolves model names, handles CN keys, and flags unreadable IDE DB",
            !empty.UsageAvailable && QoderUsage.ParseTokens(Replies, names, QoderUsage.China).First().Key == "qodercn:m1"
            && combined is { UsageAvailable: true, UsageComplete: true, Entries.Count: 4 }
            && combined.Entries.Single(e => e.Key == "qoder:m1") is { Model: "Auto", Input: 17491, CacheRead: 2304, Output: 8 }
            && combined.Entries.Single(e => e.Key == "qoder:92b5de98:req-1") is { Model: "DeepSeek-Flash", Input: 3713, CacheRead: 2304, Output: 8 }
            && partial is { UsageAvailable: true, UsageComplete: false, Entries.Count: 1 }
            && QoderUsage.SwitchOn(" 1 ") && QoderUsage.SwitchOn("True") && !QoderUsage.SwitchOn("0"));
    }

    private static async Task Daemon(Action<string, bool> check)
    {
        async Task<(QoderUsage.Reading? Reading, Exception? Error, List<JsonElement> Sent)> Talk(Func<JsonElement, string?, IEnumerable<string>> answer)
        {
            using var toDaemon = new AnonymousPipeServerStream(PipeDirection.Out);
            using var fromBrimDeck = new AnonymousPipeClientStream(PipeDirection.In, toDaemon.ClientSafePipeHandle);
            using var toBrimDeck = new AnonymousPipeServerStream(PipeDirection.Out);
            using var fromDaemon = new AnonymousPipeClientStream(PipeDirection.In, toBrimDeck.ClientSafePipeHandle);
            var input = new StreamWriter(toDaemon, new UTF8Encoding(false));
            var output = new StreamReader(fromDaemon, Encoding.UTF8);
            var sent = new List<JsonElement>();
            var daemon = Task.Run(async () =>
            {
                using var reader = new StreamReader(fromBrimDeck, Encoding.UTF8);
                using var writer = new StreamWriter(toBrimDeck, new UTF8Encoding(false)) { AutoFlush = true };
                await writer.WriteLineAsync("daemon log line that is not JSON");
                string? line;
                while ((line = await reader.ReadLineAsync()) is not null)
                {
                    var frame = Json(line); sent.Add(frame);
                    foreach (var reply in answer(frame, frame.Get("request").Get("type").Text())) await writer.WriteLineAsync(reply);
                    if (frame.Get("request").Get("type").Text() == "daemon.shutdown") return;
                }
            });
            try { return (await QoderUsage.ConverseAsync(input, output, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token), null, sent); }
            catch (Exception ex) when (ex is QoderUsage.DaemonException or IOException) { return (null, ex, sent); }
            finally { input.Dispose(); await daemon.WaitAsync(TimeSpan.FromSeconds(5)); }
        }
        static string Ok(JsonElement f, string r) => $$$"""{"type":"control_response","response":{"subtype":"success","request_id":"{{{f.Get("request_id").Text()}}}","response":{{{r}}}}}""";
        IEnumerable<string> Cli(JsonElement f, string? m) => m switch
        {
            "daemon.initialize" => [Ok(f, """{"daemon_protocol_version":2,"capabilities":["multi_session_v2"]}""")],
            "daemon.get_usage_info" => [Ok(f, """{"usage":""" + JsonSerializer.Serialize(Json(DaemonUsage)) + """}""")],
            "daemon.account_info" => [Ok(f, """{"account":{"subscriptionType":"Pro Trial"}}""")],
            "daemon.shutdown" => [Ok(f, "{}")], _ => []
        };
        var (r1, e1, s1) = await Talk(Cli);
        var (r2, e2, s2) = await Talk((f, m) => m == "daemon.initialize"
            ? [Ok(f, """{"daemon_protocol_version":2}"""), """{"type":"control_request","request_id":"cb-1","request":{"type":"daemon.auth.fetch_job_token"}}"""]
            : m == "daemon.account_info" ? ["""{"type":"control_response","response":{"subtype":"error","request_id":"brimdeck-3","error":"no account"}}"""] : Cli(f, m));
        var (_, eExp, _) = await Talk((f, m) => m == "daemon.get_usage_info" ? ["""{"type":"control_response","response":{"subtype":"error","request_id":"brimdeck-2","error":"Local login has expired."}}"""] : Cli(f, m));
        var (_, eUnavail, _) = await Talk((f, m) => m == "daemon.get_usage_info" ? [Ok(f, """{"usage":null,"usage_error":"quota endpoint unavailable"}""")] : Cli(f, m));
        var refusal = s2.FirstOrDefault(f => f.Get("type").Text() == "control_response").Get("response");
        check("Qoder daemon JSON-RPC handles normal flow, refuses daemon callbacks, tolerates missing plan, and distinguishes sign-in vs usage errors",
            e1 is null && r1 is { Plan: "Pro Trial", Metrics.Count: 3 }
            && s1.Select(f => f.Get("request").Get("type").Text()).SequenceEqual(["daemon.initialize", "daemon.get_usage_info", "daemon.account_info", "daemon.shutdown"])
            && e2 is null && r2 is { Plan: "", Metrics.Count: 3 } && refusal.Get("request_id").Text() == "cb-1" && refusal.Get("subtype").Text() == "error"
            && eExp is QoderUsage.DaemonException { SignIn: true } && eUnavail is QoderUsage.DaemonException { SignIn: false, Code: "USAGE_UNAVAILABLE" });
    }

    private static async Task Service(string root, Action<string, bool> check)
    {
        var home = Path.Combine(root, "qoder-home", ".qoder");
        var roaming = Path.Combine(root, "qoder-roaming"); Directory.CreateDirectory(roaming);
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.FromHours(8));
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Qoder }] }; settings.Normalize();
        var calls = new List<string>(); Exception? cliFailure = null; Func<Task>? gate = null;
        var desktop = new Desktop(); var api = new Api(asked => { lock (calls) calls.Add(asked); });
        UsageService Svc(TimeSpan? wait = null) => new(desktop, new DataLocations("", "", "", roaming, "") { QoderHome = home }, new HttpClient(api), () => now)
        {
            QoderWait = wait ?? TimeSpan.FromSeconds(3),
            QoderDaemon = async (_, _, _) => { lock (calls) calls.Add("cli"); if (gate is not null) await gate(); if (cliFailure is not null) throw cliFailure; return QoderUsage.Parse(Json(DaemonUsage), "Pro Trial"); },
            QoderIde = (port, _) => { lock (calls) calls.Add("ide:" + port); return Task.FromResult(QoderUsage.Parse(Json("""{"userQuota":{"total":300,"used":45}}"""), "Pro Trial")); }
        };
        async Task<ProviderSnapshot> Refresh(UsageService svc, bool completion = false) => (await svc.RefreshAsync(settings, backgroundCompletion: completion)).Single(s => s.Id == ProviderId.Qoder);
        const string Usage = "https://openapi.qoder.sh/sash/api/v2/me/usage", Plan = "https://openapi.qoder.sh/api/v2/user/plan";

        Directory.CreateDirectory(Path.Combine(home, "bin", "qodercli")); File.WriteAllText(Path.Combine(home, "bin", "qodercli", "qodercli.exe"), "");
        Directory.CreateDirectory(Path.Combine(home, ".auth")); File.WriteAllText(Path.Combine(home, ".auth", "user"), "encrypted");
        desktop.SignIn = """{"authenticationContext":"[\"https://qoder.com\",\"https://openapi.qoder.sh\",\"m\",\"prod\"]","token":"dt-fixture","expiresAt":"2026-12-18T03:06:40Z"}""";
        Directory.CreateDirectory(Path.Combine(roaming, "Qoder", "SharedClientCache"));
        File.WriteAllText(Path.Combine(roaming, "Qoder", "SharedClientCache", ".info.json"), """{"websocketPort":56510,"pid":1}""");
        using (var service = Svc())
        {
            calls.Clear(); var dSnap = await Refresh(service);
            bool desktopFirst = calls.SequenceEqual([Usage, Plan]) && dSnap is { LiveQuota: true, Plan: "Teams", Metrics.Count: 2 };
            now = now.AddSeconds(10); calls.Clear(); var gapSnap = await Refresh(service);
            bool gapSkips = calls.Count == 0 && gapSnap.LiveQuota;
            now = now.AddMinutes(1); api.Status = HttpStatusCode.Unauthorized; calls.Clear(); var cliSnap = await Refresh(service);
            bool fellToCli = calls.SequenceEqual([Usage, "cli"]) && cliSnap is { LiveQuota: true, Source: "Qoder CLI" };
            now = now.AddMinutes(1); cliFailure = new QoderUsage.DaemonException("DAEMON_COMMAND_FAILED", "Local login has expired."); calls.Clear(); var ideSnap = await Refresh(service);
            bool fellToIde = calls.SequenceEqual([Usage, "cli", "ide:56510"]) && ideSnap is { LiveQuota: true, Source: "Qoder IDE" };
            now = now.AddMinutes(1); calls.Clear(); await Refresh(service);
            bool cliThrottled = calls.SequenceEqual([Usage, "ide:56510"]);
            now = now.AddHours(-8); calls.Clear(); await Refresh(service);
            bool clockBackRetries = calls.SequenceEqual([Usage, "cli", "ide:56510"]);
            desktop.SignIn = """{"token":"dt-old","expiresAt":"2026-11-01T00:00:00Z"}"""; File.Delete(Path.Combine(roaming, "Qoder", "SharedClientCache", ".info.json"));
            now = now.AddMinutes(1); calls.Clear(); var staleSnap = await Refresh(service);
            check("Qoder cascades Desktop API -> CLI -> IDE, throttles failed CLI until clock step-back, and keeps stale on total failure",
                desktopFirst && gapSkips && fellToCli && fellToIde && cliThrottled && clockBackRetries && calls.Count == 0 && staleSnap.IsStale && staleSnap.Metrics.Count > 0);
        }

        // Enterprise unsupported.
        cliFailure = null; api.Status = HttpStatusCode.OK; File.Delete(Path.Combine(home, ".auth", "user"));
        desktop.SignIn = """{"token":"dt-fixture","expiresAt":"2026-12-18T03:06:40Z"}"""; api.Usage = """{"displayMode":"enterprise","enterpriseUsage":{}}""";
        using (var service = Svc())
        {
            var ent = await Refresh(service);
            check("Qoder enterprise account reports Not supported", !ent.LiveQuota && ent.StatusLabel == Loc.T("暂不支持", "Not supported"));
        }

        // Slow background CLI: non-blocking, clock step-back completion regression, manual re-sync after unshown background read, and UsageLastSeen restoration.
        api.Usage = TeamsUsage; desktop.SignIn = null; File.WriteAllText(Path.Combine(home, ".auth", "user"), "encrypted");
        var release = new TaskCompletionSource(); gate = () => release.Task;
        bool bgOk, manualAfterBgOk, clockBackBgOk;
        using (var service = Svc(TimeSpan.FromMilliseconds(200)))
        {
            var finished = new TaskCompletionSource<bool>(); service.BackgroundReadFinished += f => finished.TrySetResult(f);
            calls.Clear(); var waiting = await Refresh(service);
            release.SetResult(); await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var beforeBack = now; now = now.AddHours(-8); cliFailure = new QoderUsage.DaemonException("DAEMON_COMMAND_FAILED", "transient");
            calls.Clear(); var shown = await Refresh(service, completion: true);
            clockBackBgOk = !waiting.LiveQuota && calls.Count == 0 && shown is { LiveQuota: true, IsStale: false, Source: "Qoder CLI" };
            cliFailure = null; now = beforeBack;
        }
        release = new TaskCompletionSource();
        using (var service = Svc(TimeSpan.FromMilliseconds(200)))
        {
            var finished = new TaskCompletionSource<bool>(); service.BackgroundReadFinished += f => finished.TrySetResult(f);
            await Refresh(service); release.SetResult(); await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            now = now.AddHours(1); calls.Clear(); var manual = await Refresh(service);
            manualAfterBgOk = calls.SequenceEqual(["cli"]) && manual is { LiveQuota: true, Source: "Qoder CLI" };
        }
        var earlier = now.AddHours(-1);
        var restored = new ProviderSnapshot(ProviderId.Qoder) { Metrics = [new UsageMetric(MetricKind.Count, "积分") { Id = "plan", Unit = "积分", Total = 300, Used = 30 }], Plan = "Pro", QuotaTime = earlier, LastSeenAt = earlier, IsStale = true };
        release = new TaskCompletionSource();
        using (var service = Svc(TimeSpan.FromMilliseconds(200)))
        {
            service.RestoreLastReadings([restored]);
            var finished = new TaskCompletionSource<bool>(); service.BackgroundReadFinished += f => finished.TrySetResult(f);
            var whileSlow = await Refresh(service);
            release.SetResult(); await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            now = now.AddSeconds(5); var replaced = await Refresh(service);
            bgOk = whileSlow is { LiveQuota: true, IsStale: true, Plan: "Pro" } && whileSlow.QuotaTime == earlier && replaced is { LiveQuota: true, IsStale: false };
        }
        check("Qoder slow background CLI completes cleanly (including across clock step-back), allows manual re-sync, and displays restored readings while running",
            clockBackBgOk && manualAfterBgOk && bgOk);
    }

    private sealed class Api(Action<string> asked) : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Usage = TeamsUsage;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!; asked(uri.GetLeftPart(UriPartial.Path));
            bool plan = uri.AbsolutePath == QoderUsage.PlanPath;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(plan ? TeamsPlan : Usage, Encoding.UTF8, "application/json") });
        }
    }
    private sealed class Desktop : IDesktopSources
    {
        public string? SignIn;
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
        public string? ReadQoderDesktopSignIn(string folder) => folder.EndsWith("com.qoder.app.stable", StringComparison.Ordinal) ? SignIn : null;
        public string?[][]? Rows = []; public string? Models;
        public IReadOnlyList<string?[]>? QueryDatabase(string database, string sql) => database.EndsWith("state.vscdb", StringComparison.Ordinal) ? Models is null ? null : [[Models]] : Rows;
    }
}
