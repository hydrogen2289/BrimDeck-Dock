using System.Net;
using System.Text.Json;
using BrimDeck.Core;

static class QwenWorkUsageTests
{
    private const string FreeContext = """{"code":"ok","data":{"user":{"id":"user-1","is_biz":false},"plan":{"pid":"subscription-cn-free","name":"个人免费版","is_personal_version":true,"is_subscribed":false},"quota":{"total":null,"used":null,"remaining":400,"exceeded":false}}}""";
    private const string PaidContext = """{"code":"ok","data":{"user":{"id":"user-1","is_biz":false},"plan":{"pid":"qwen-office-basic","name":"个人基础版","is_personal_version":true,"next_refresh_date":"2026-12-18T16:19:54+08:00","is_subscribed":true},"quota":{"total":null,"used":null,"remaining":880.9101,"exceeded":false}}}""";
    private const string PaidWallets = """{"code":"ok","data":{"daily_credits":{"total_balance":0},"expiring_soon":{"count":0,"total_balance":0,"wallets":[]},"longterm_credits":{"total_balance":300},"monthly_credits":{"total_balance":580.9101}}}""";
    private const string InternationalContext = """{"code":"ok","data":{"user":{"id":"user-2","is_biz":false},"plan":{"pid":"subscription-sgp-free","name":"Free","is_personal_version":true,"is_subscribed":false},"quota":{"total":null,"used":null,"remaining":685.8297,"exceeded":false}}}""";
    private const string SignIn = """{"schemaVersion":3,"authRealm":"standard","endpoints":{"apiOrigin":"https://gateway.qwenwork.cn"},"token":"token-1","expiresAt":"2026-11-25T07:24:48Z","user":{"id":"user-1"}}""";
    private const string InternationalSignIn = """{"schemaVersion":3,"authRealm":"standard","endpoints":{"apiOrigin":"https://gateway.qwenwork.ai"},"token":"token-2","expiresAt":"2026-11-25T08:45:02Z","user":{"id":"user-2"}}""";
    private static readonly QwenWorkUsage.Edition China = QwenWorkUsage.China, International = QwenWorkUsage.International;
    private static JsonElement Json(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }

    public static async Task Run(string root, Action<string, bool> check)
    {
        // Sign-in parsing & edition host pinning.
        var signIn = QwenWorkUsage.ParseSignIn(SignIn, China)!;
        check("QwenWork parses sign-in expiry/enterprise realm, redacts ToString, and pins HTTPS edition hosts",
            signIn is { Token: "token-1", Api: "https://gateway.qwenwork.cn", Enterprise: false }
            && !signIn.Expired(DateTimeOffset.Parse("2026-11-24T00:00:00Z")) && signIn.Expired(DateTimeOffset.Parse("2026-11-25T07:24:00Z")) && signIn.ToString() == "SignIn"
            && QwenWorkUsage.ParseSignIn(InternationalSignIn, International)!.Api == "https://gateway.qwenwork.ai"
            && QwenWorkUsage.Api("https://evil.example.com", China) == China.DefaultApi
            && QwenWorkUsage.Api("http://gateway.qwenwork.cn", China) == China.DefaultApi
            && QwenWorkUsage.Api("https://gateway.qwenwork.ai", China) == China.DefaultApi
            && QwenWorkUsage.Api("https://staging-gateway.qwenwork.cn", China) == "https://staging-gateway.qwenwork.cn"
            && QwenWorkUsage.ParseSignIn(SignIn.Replace("\"standard\"", "\"premiumIam\""), China)!.Enterprise
            && QwenWorkUsage.ParseSignIn("{", China) is null);

        // Personal & Team quota parsing.
        var free = QwenWorkUsage.ParsePersonal(Json(FreeContext), default);
        var paid = QwenWorkUsage.ParsePersonal(Json(PaidContext), QwenWorkUsage.Data(Json(PaidWallets)));
        var single = QwenWorkUsage.ParsePersonal(Json(FreeContext), Json("""{"monthly_credits":{"total_balance":400},"longterm_credits":{"total_balance":0}}"""));
        var soon = QwenWorkUsage.ParsePersonal(Json(FreeContext), Json("""{"expiring_soon":{"count":2,"total_balance":50,"wallets":[{"balance":30,"valid_to":"2026-11-30T00:00:00+08:00"},{"balance":20,"valid_to":"2026-11-20T00:00:00+08:00"}]}}"""));
        var counted = QwenWorkUsage.ParsePersonal(Json("""{"code":"ok","data":{"quota":{"total":1000,"used":250,"remaining":750}}}"""), default);
        bool badThrows; try { QwenWorkUsage.ParsePersonal(Json("""{"code":"bad-request"}"""), default); badThrows = false; } catch (InvalidDataException) { badThrows = true; }
        var reset = DateTimeOffset.Parse("2026-12-01T00:00:00+08:00");
        var team = QwenWorkUsage.ParseTeam(Json("""{"user_id":"user-1","user_quota":{"total":2000,"used":500,"remaining":1500},"org":{"remaining":90000}}"""), "企业版", reset);
        check("QwenWork parses free/paid/expiring/counted personal wallets, team quotas, and rejects non-ok responses",
            free.Metrics.Single() is { Kind: MetricKind.Balance, Amount: 400m }
            && paid.Metrics.Select(m => (m.Id, m.Amount)).SequenceEqual([("credits", 880.9101m), ("monthly", 580.9101m), ("longterm", 300m)])
            && paid.Metrics[1].ResetAt == DateTimeOffset.Parse("2026-12-18T16:19:54+08:00")
            && single.Metrics.Count == 1
            && soon.Metrics[^1] is { Id: "expiring", Amount: 50m } && soon.Metrics[^1].ExpiresAt == DateTimeOffset.Parse("2026-11-20T00:00:00+08:00")
            && counted.Metrics.Single() is { Kind: MetricKind.Count, Total: 1000m, Used: 250m } && badThrows
            && QwenWorkUsage.IsTeam(Json("""{"code":"ok","data":{"user":{"is_biz":true}}}""")) && !QwenWorkUsage.IsTeam(Json(PaidContext))
            && team.Team && team.Metrics.Select(m => m.Id).SequenceEqual(["member", "organization"]) && team.Metrics[0].ResetAt == reset);

        // Local engine token DBs for CN and International.
        var home = Path.Combine(root, "qwenwork-home"); var roaming = Path.Combine(root, "qwenwork-roaming");
        var database = Path.Combine(home, ".harness", "flash-cli", "qwenwork", "qwenwork.db");
        Directory.CreateDirectory(Path.GetDirectoryName(database)!); File.WriteAllText(database, "");
        Directory.CreateDirectory(Path.GetDirectoryName(QwenWorkUsage.TextsFile(roaming, China))!);
        File.WriteAllText(QwenWorkUsage.TextsFile(roaming, China), """{"data":{"zh":{"model":{"flash":{"label":"标准"}}},"en":{"model":{"flash":{"label":"Standard"}}}}}""");
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1794989900000); var now = DateTimeOffset.FromUnixTimeMilliseconds(1794992000000);
        var cnSnap = new ProviderSnapshot(ProviderId.QwenWorkCn);
        QwenWorkUsage.ReadTokens(cnSnap, new Desktop { Rows = [["msg_1", "ses_1", "1794989944826", "flash", "40646", "0", "0", "166", "38", "0"], ["msg_2", "ses_2", "1794989974863", "deepseek-flash", "37022", "3840", "0", "29", "30", "0.00560022"], ["msg_3", "ses_3", "1794989979408", "glm-5.3", "0", "0", "0", "0", "0", "0"]] }, home, roaming, China, start, now);
        var abroadSnap = new ProviderSnapshot(ProviderId.QwenWork);
        QwenWorkUsage.ReadTokens(abroadSnap, new Desktop { Rows = [["msg_1", "ses_1", "1794991536751", "qwen3.8-flash", "735", "38912", "0", "95", "97", "0"]] }, home, roaming, International, start, now);
        var unreadable = new ProviderSnapshot(ProviderId.QwenWorkCn); QwenWorkUsage.ReadTokens(unreadable, new Desktop { Rows = null }, home, roaming, China, start, now);
        var missing = new ProviderSnapshot(ProviderId.QwenWorkCn); QwenWorkUsage.ReadTokens(missing, new Desktop(), Path.Combine(root, "none"), roaming, China, start, now);
        check("QwenWork reads .harness token DBs for CN/International, resolves localized level names, and reports unreadable/missing DBs",
            QwenWorkUsage.Databases(home).SequenceEqual([database])
            && cnSnap.UsageComplete && cnSnap.Entries.Count == 2
            && cnSnap.Entries[0] is { Key: "qwenwork-cn:msg_1", Input: 40646, Output: 204, ReportedCostUsd: null } && cnSnap.Entries[0].Model == (Loc.IsEnglish ? "Standard" : "标准")
            && cnSnap.Entries[1] is { Model: "deepseek-flash", CacheRead: 3840, Output: 59, ReportedCostUsd: 0.00560022m }
            && abroadSnap.Entries.Single() is { Key: "qwenwork:msg_1", Model: "qwen3.8-flash", Output: 192 }
            && unreadable.UsageAvailable && !unreadable.UsageComplete && !missing.UsageAvailable);

        // Service end-to-end: unsigned, CN live, International live, expired skips HTTP, 401 retains stale.
        var svcNow = DateTimeOffset.Parse("2026-11-18T09:00:00Z");
        var svcRoaming = Path.Combine(root, "qwenwork-service"); Directory.CreateDirectory(QwenWorkUsage.DataFolder(svcRoaming, China));
        var requests = new List<string>(); bool rejected = false;
        using var http = new HttpClient(new Site(req =>
        {
            requests.Add(req.RequestUri!.Host + req.RequestUri.PathAndQuery);
            if (rejected) return (HttpStatusCode.Unauthorized, """{"code":"unauthorized"}""");
            return (req.RequestUri.Host, req.RequestUri.AbsolutePath) switch
            {
                ("gateway.qwenwork.cn", "/api/v1/adapter/user/account-context") => (HttpStatusCode.OK, PaidContext),
                ("gateway.qwenwork.cn", "/api/v1/adapter/user/wallets") => (HttpStatusCode.OK, PaidWallets),
                ("gateway.qwenwork.ai", "/api/v1/adapter/user/account-context") => (HttpStatusCode.OK, InternationalContext),
                _ => (HttpStatusCode.NotFound, "{}")
            };
        }));
        var desktop = new Desktop();
        using var service = new UsageService(desktop, new DataLocations("", "", "", svcRoaming, "") { QwenWorkCnHome = Path.Combine(root, "none"), QwenWorkHome = Path.Combine(root, "none") }, http, () => svcNow);
        var cnSettings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.QwenWorkCn }] }; cnSettings.Normalize();
        var intlSettings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.QwenWork }] }; intlSettings.Normalize();

        var none = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.QwenWorkCn);
        bool unsignedZeroNet = none.StatusLabel == Loc.T("未连接", "Not connected") && requests.Count == 0;
        desktop.SignIns[QwenWorkUsage.DataFolder(svcRoaming, China)] = SignIn;
        var cnLive = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.QwenWorkCn);
        desktop.SignIns[QwenWorkUsage.DataFolder(svcRoaming, International)] = InternationalSignIn;
        var intlLive = (await service.RefreshAsync(intlSettings)).Single(s => s.Id == ProviderId.QwenWork);
        requests.Clear();
        desktop.SignIns[QwenWorkUsage.DataFolder(svcRoaming, China)] = SignIn.Replace("2026-11-25T07:24:48Z", "2026-11-18T08:00:00Z");
        var expired = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.QwenWorkCn);
        bool expiredZeroNet = expired.StatusLabel == Loc.T("登录已失效", "Sign-in expired") && requests.Count == 0;
        desktop.SignIns[QwenWorkUsage.DataFolder(svcRoaming, China)] = SignIn; rejected = true;
        var refused = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.QwenWorkCn);
        check("QwenWork service handles unsigned/live CN & International gateways, skips HTTP when expired, and retains stale quota on 401",
            unsignedZeroNet && cnLive.LiveQuota && cnLive.Metrics.Select(m => m.Id).SequenceEqual(["credits", "monthly", "longterm"])
            && intlLive.LiveQuota && intlLive.Metrics.Single() is { Id: "credits", Amount: 685.8297m }
            && expiredZeroNet && refused.StatusLabel == Loc.T("登录已失效", "Sign-in expired") && refused.IsStale && refused.Metrics.Count == 3);
    }

    private sealed class Site(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }
    private sealed class Desktop : IDesktopSources
    {
        public IReadOnlyList<string?[]>? Rows { get; init; } = [];
        public Dictionary<string, string> SignIns { get; } = [];
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
        public IReadOnlyList<string?[]>? QueryDatabase(string database, string sql) => Rows;
        public string? ReadQwenWorkSignIn(string folder) => SignIns.GetValueOrDefault(folder);
    }
}
