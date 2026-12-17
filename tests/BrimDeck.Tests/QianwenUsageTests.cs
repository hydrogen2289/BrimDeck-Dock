using System.Net;
using System.Text.Json;
using System.Web;
using BrimDeck.Core;

static class QianwenUsageTests
{
    private static JsonElement Json(string json) { using var doc = JsonDocument.Parse(json); return doc.RootElement.Clone(); }

    public static async Task Run(string root, Action<string, bool> check)
    {
        CheckParsing(check);
        await CheckChinaAsync(check);
        await CheckInternationalAsync(check);
    }

    private static void CheckParsing(Action<string, bool> check)
    {
        check("Qianwen and QwenCloud pin edition login URLs over HTTPS and keep session keys apart",
            QianwenUsage.China.SessionKey != QianwenUsage.International.SessionKey
            && QianwenUsage.LoginUrlMatches(QianwenUsage.China, "https://account.qianwenai.com/sso/OIDCAuth?auth_token=x")
            && !QianwenUsage.LoginUrlMatches(QianwenUsage.China, "http://account.qianwenai.com/sso")
            && !QianwenUsage.LoginUrlMatches(QianwenUsage.China, "https://account.qwencloud.com/sso")
            && QianwenUsage.LoginUrlMatches(QianwenUsage.International, "https://account.qwencloud.com/sso"));

        var reset = DateTimeOffset.FromUnixTimeMilliseconds(1796832000000);
        var cycle = QianwenUsage.Cycle(Json("""{"per1MonthPercentage":0.1874060507,"per1MonthResetTime":1796832000000}"""));
        var weekly = QianwenUsage.Cycle(Json("""{"per1WeekPercentage":0.5,"per1WeekResetTime":1796832000000}"""));
        bool ratioRejected; try { QianwenUsage.Cycle(Json("""{"per1MonthPercentage":1.5}""")); ratioRejected = false; } catch (InvalidDataException) { ratioRejected = true; }
        var solo = QianwenUsage.Solo(Json("""{"status":"VALID","specCode":"lite","endTime":1799424000000}"""), Json("""{"lite":{"monthly":20000}}"""), Json("""{"per1MonthPercentage":0.25,"per1MonthResetTime":1796832000000}"""));
        var seats = QianwenUsage.Seats(Json("""{"Data":{"PeriodEnd":1799424000000,"SubscriptionGroupList":[{"SpecType":"standard","EquityList":[{"TotalValue":"50000","SurplusValue":"30000.5"}],"NextCycleFlushTime":1796832000000},{"SpecType":"pro","TotalValue":"100000","SurplusValue":"100000"}]}}"""));
        var endingSeats = QianwenUsage.Seats(Json("""{"PeriodEnd":1796000000000,"SubscriptionGroupList":[{"SpecType":"max","TotalValue":"250000","SurplusValue":"0","NextCycleFlushTime":1796832000000}]}"""));
        check("Qianwen parses Cycle, Solo, and Team Seats (with reset vs PeriodEnd guard) and rejects ratios > 1",
            Math.Abs(cycle.Ratio - 0.1874060507) < 1e-9 && cycle.Reset == reset && weekly.Ratio == 0.5 && QianwenUsage.Cycle(default).Ratio == 0 && ratioRejected
            && solo is { Name: "Lite", Metric: { Kind: MetricKind.Count, Total: 20000, Used: 5000 } }
            && QianwenUsage.Solo(Json("""{"status":"VALID","specCode":"essential"}"""), default, Json("""{"per1MonthPercentage":0.4}""")) is { Metric: { Kind: MetricKind.Percent, Percent: 40 } }
            && QianwenUsage.Solo(Json("""{"status":"EXPIRED","specCode":"lite"}"""), default, default) is null
            && seats is { Metric: { Total: 150000, Used: 19999.5m } } && seats.Metric.ResetAt == reset
            && endingSeats is { Metric: { ResetAt: null, Used: 250000 } } && QianwenUsage.Seats(Json("""{"Data":{"SubscriptionGroupList":[]}}""")) is null);

        var legacy = QianwenUsage.Instances(Json("""{"Data":[{"Status":"expired","InitCapacityBaseValue":"10","CurrCapacityBaseValue":"0"},{"Status":{"Code":"valid"},"TemplateName":"Token Plan 个人版 Lite","InitCapacityBaseValue":"20000","CurrCapacityBaseValue":"15000"}]}"""), "个人版");
        var monthly = QianwenUsage.Instances(Json("""{"Data":[{"Status":"valid","CommodityName":"Team","CapacityTypeCode":"periodMonthlyShift","InitCapacityBaseValue":100,"CurrCapacityBaseValue":90,"periodCapacityBaseValue":40}]}"""), "团队版");
        var addon = QianwenUsage.AddonPacks(Json("""{"Data":[{"Status":"valid","InitCapacityBaseValue":"625000","CurrCapacityBaseValue":"600000","EndTime":1799424000000},{"Status":"valid","InitCapacityBaseValue":"625000","CurrCapacityBaseValue":"625000","EndTime":1798000000000},{"Status":"invalid","InitCapacityBaseValue":"9","CurrCapacityBaseValue":"9"}]}"""));
        var now = new DateTimeOffset(2026, 11, 18, 3, 0, 0, TimeSpan.Zero);
        var session = QianwenUsage.ParseCredentials(Json("""{"AccessToken":"at","ExpireTime":"2026-11-25T10:00:00Z","User":{"Id":1357924680123456,"Email":"a@b.c"}}"""));
        check("Qianwen parses legacy instances, addon packs, balances, cost/consume totals, and session credentials",
            legacy is { Metric: { Total: 20000, Used: 5000 } } && monthly is { Metric: { Used: 60 } }
            && addon is { Total: 1250000, Used: 25000 } && addon.ExpiresAt == DateTimeOffset.FromUnixTimeMilliseconds(1798000000000)
            && QianwenUsage.Balance(Json("""{"AvailableAmount":"12.34","Currency":"cny"}"""), "CNY") is { Amount: 12.34m, Currency: "CNY" }
            && ProviderCatalog.HasAccountBalance(ProviderId.Qianwen) && !ProviderCatalog.HasAccountBalance(ProviderId.QwenCloud)
            && QianwenUsage.CostAnalysisTotal(Json("""{"GroupByTotal":[{"Key":"qwen","Amount":"1.5"},{"Key":"glm","Amount":2.25}],"CostTotals":{"Amount":"9"}}""")) == 3.75m
            && QianwenUsage.ConsumeTotal(Json("""{"Data":[{"LineItemCategory":"Usage","RequireAmount":"1.25"},{"LineItemCategory":"Refund","RequireAmount":"-5"},{"LineItemCategory":"Free Tier","Amount":"3"},{"LineItemCategory":"Usage","Amount":0.75}]}""")) == 2m
            && QianwenUsage.MonthCharge(2m, "USD", now).ResetAt == new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
            && session is { AccessToken: "at", Account: "a@b.c" } && !session.Expired(now) && session.Expired(now.AddDays(8))
            && QianwenUsage.Session.Parse(session.Serialize()) == session && QianwenUsage.Session.Parse("{}") is null);
    }

    private static async Task CheckChinaAsync(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 11, 18, 3, 0, 0, TimeSpan.Zero);
        var calls = new List<string>();
        int polls = 0, consoleTokens = 0; bool consoleRefused = true, signInRefused = false;
        string? csAuthorization = null, region = null, challenge = null, failing = null;
        string account = "full";
        var site = new Site(request =>
        {
            var url = request.RequestUri!; var query = HttpUtility.ParseQueryString(url.Query);
            if (url.AbsolutePath == "/cli/device/code") { challenge = query["code_challenge"]; return (HttpStatusCode.OK, """{"Success":true,"Data":{"Token":"device","VerificationUrl":"https://account.qianwenai.com/sso/OIDCAuth?auth_token=device","ExpiresIn":300,"Interval":1}}"""); }
            if (url.AbsolutePath == "/cli/device/token")
                return ++polls < 2 ? (HttpStatusCode.OK, """{"Success":true,"Data":{"Status":"authorization_pending"}}""")
                    : (HttpStatusCode.OK, """{"Success":true,"Data":{"Status":"complete","Credentials":{"AccessToken":"access","ExpireTime":"2026-11-25T10:00:00Z","User":{"Id":1,"Email":"me@example.com"}}}}""");
            var body = request.Content!.ReadAsStringAsync().Result;
            if (url.Host == "cs-data.qianwenai.com")
            {
                csAuthorization = request.Headers.Authorization?.ToString();
                var api = query["api"]!; calls.Add("cs:" + api[(api.LastIndexOf('/') + 1)..]);
                if (consoleRefused) { consoleRefused = false; return (HttpStatusCode.OK, """{"code":"200","successResponse":true,"data":{"success":false,"errorCode":"BailianGateway.Login.NotLogined"}}"""); }
                string Wrap(string data) => """{"code":"200","successResponse":true,"data":{"success":true,"DataV2":{"ret":["SUCCESS::ok"],"data":{"code":"SUCCESS","success":true,"data":""" + data + "}}}}";
                if (account is "new" or "older" && api.EndsWith("subscription")) return (HttpStatusCode.OK, """{"code":"200","successResponse":true,"data":{"success":true,"DataV2":{"ret":["SUCCESS::ok"],"data":{"code":"SUCCESS","success":true}}}}""");
                return (HttpStatusCode.OK, Wrap(api.EndsWith("subscription") ? """{"status":"VALID","specCode":"lite","endTime":1799424000000}""" : api.EndsWith("quota-config") ? """{"lite":{"monthly":20000}}""" : """{"per1MonthPercentage":0.1,"per1MonthResetTime":1796832000000}"""));
            }
            using var doc = JsonDocument.Parse(body);
            var action = doc.RootElement.Get("action").Text(); region = doc.RootElement.Get("region").Text(); calls.Add(action);
            if (signInRefused) return (HttpStatusCode.OK, """{"code":"ConsoleNeedLogin","message":"You need to log in.","successResponse":false}""");
            if (request.Headers.Authorization?.ToString() != "Bearer access") return (HttpStatusCode.Unauthorized, "{}");
            string Ok(string data) => $$"""{"code":"200","successResponse":true,"data":{{data}}}""";
            var parameters = doc.RootElement.Get("params");
            if (failing is not null && action != "GenerateCLIAccessToken" && (failing == "*" || failing == action)) return (HttpStatusCode.OK, """{"code":"InternalError","successResponse":false}""");
            return action switch
            {
                "GenerateCLIAccessToken" => (HttpStatusCode.OK, Ok($$"""{"cliAccessToken":"console{{++consoleTokens}}"}""")),
                "GetSeatSubscriptionSummary" when account == "older" => (HttpStatusCode.OK, """{"code":"InternalError","successResponse":false}"""),
                "GetSeatSubscriptionSummary" when account == "new" => (HttpStatusCode.OK, Ok("""{"Data":{"SubscriptionGroupList":[]}}""")),
                "DescribeFrInstances" when account is "older" or "both" && parameters.Get("CommodityCode").Text() == "sfm_tokenplanpersonal_dp_cn" => (HttpStatusCode.OK, Ok("""{"Data":[{"Status":"valid","TemplateName":"个人版 Pro","InitCapacityBaseValue":"200000","CurrCapacityBaseValue":"180000"}]}""")),
                "DescribeFrInstances" when account == "older" && parameters.Get("CommodityCode").Text() == "sfm_tokenplanteams_dp_cn" => (HttpStatusCode.OK, Ok("""{"Data":[{"Status":"valid","TemplateName":"团队版","InitCapacityBaseValue":"100000","CurrCapacityBaseValue":"40000"}]}""")),
                "GetSeatSubscriptionSummary" => (HttpStatusCode.OK, Ok("""{"Data":{"SubscriptionGroupList":[{"SpecType":"standard","TotalValue":"25000","SurplusValue":"20000","NextCycleFlushTime":1796832000000}]}}""")),
                "DescribeFrInstances" => (HttpStatusCode.OK, Ok("""{"Data":[]}""")),
                "GetFundAccountAvailableAmount" => (HttpStatusCode.OK, Ok("""{"AvailableAmount":"88.80","Currency":"CNY"}""")),
                "MaasDescribeCostAnalysis" => (HttpStatusCode.OK, Ok("""{"GroupByTotal":[{"Amount":"1.20"}]}""")),
                _ => (HttpStatusCode.OK, """{"code":"NotFound"}""")
            };
        });
        using var http = new HttpClient(site);
        var secrets = new Secrets();
        using var service = new UsageService(new Desktop(), new DataLocations("", "", "", "", ""), http, () => now, secrets);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Qianwen }] }; settings.Normalize();

        var before = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        string? opened = null;
        bool connected = await service.ConnectQianwenAsync(ProviderId.Qianwen, url => { opened = url; return true; }, CancellationToken.None);
        var full = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        check("Qianwen signs in via OIDC device flow, retries refused cs-data console token, and reads personal/team/balance/month",
            !before.LiveQuota && connected && opened == "https://account.qianwenai.com/sso/OIDCAuth?auth_token=device" && challenge is { Length: 43 }
            && service.QianwenConnected(ProviderId.Qianwen) && !service.QianwenConnected(ProviderId.QwenCloud)
            && full.LiveQuota && full.Metrics.Select(m => m.Label).SequenceEqual(["个人版 · 每月额度", "团队版 · 每月额度", "账户余额", "本月扣费"])
            && region == "cn-beijing" && consoleTokens == 2 && csAuthorization == "Bearer console2");

        account = "new"; var fresh = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        account = "older"; var older = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        account = "both"; var both = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        account = "full"; await service.RefreshAsync(settings);
        failing = "GetFundAccountAvailableAmount"; var part = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        failing = "*"; var allFail = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        failing = null; signInRefused = true; calls.Clear();
        var expired = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Qianwen);
        service.DisconnectQianwen(ProviderId.Qianwen);
        check("Qianwen handles new/legacy/combined accounts, retains last reading per failing part or whole, and expires/disconnects cleanly",
            fresh.Metrics.Select(m => m.Label).SequenceEqual(["账户余额", "本月扣费"])
            && older.Metrics.Select(m => m.Label).SequenceEqual(["个人版 · 套餐额度", "团队版 · 套餐额度", "账户余额", "本月扣费"])
            && both.Metrics.Select(m => m.Label).Take(3).SequenceEqual(["个人版 · 每月额度", "个人版 · 套餐额度", "团队版 · 每月额度"])
            && part is { LiveQuota: true, IsStale: false } && part.Metrics[2].Amount == 88.80m
            && allFail is { LiveQuota: true, IsStale: true, StatusLabel: "稍后重试" } && allFail.Metrics.Count == 4
            && expired.StatusLabel == "登录已失效" && calls.Count == 1 && !service.QianwenConnected(ProviderId.Qianwen));
    }

    private static async Task CheckInternationalAsync(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 11, 18, 3, 0, 0, TimeSpan.Zero);
        var actions = new List<string>(); var hosts = new HashSet<string>(); string? region = null;
        bool seatAccount = false, seatsFail = false;
        var site = new Site(request =>
        {
            hosts.Add(request.RequestUri!.Host);
            using var doc = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
            var action = doc.RootElement.Get("action").Text(); region = doc.RootElement.Get("region").Text(); actions.Add(action);
            string Ok(string data) => $$"""{"code":"200","successResponse":true,"data":{{data}}}""";
            var page = doc.RootElement.Get("params").Get("CurrentPage").Text();
            return action switch
            {
                "QuerySubscriptionGray" => (HttpStatusCode.OK, Ok(seatAccount ? """{"IsGray":true}""" : """{"IsGray":false}""")),
                "GetSeatSubscriptionSummary" when seatsFail => (HttpStatusCode.OK, """{"code":"InternalError","successResponse":false}"""),
                "GetSeatSubscriptionSummary" => (HttpStatusCode.OK, Ok("""{"Data":{"SubscriptionGroupList":[{"SpecType":"standard","TotalValue":"25000","SurplusValue":"25000"}]}}""")),
                "DescribeFrInstances" when doc.RootElement.Get("params").Get("CommodityCode").Text() == "sfm_tokenplanpersonal_dp_intl" => (HttpStatusCode.OK, Ok("""{"Data":[{"Status":"valid","TemplateName":"Token Plan Personal Pro","InitCapacityBaseValue":"200000","CurrCapacityBaseValue":"150000"}]}""")),
                "DescribeFrInstances" => (HttpStatusCode.OK, Ok("""{"Data":[]}""")),
                "MaasListConsumeSummary" => (HttpStatusCode.OK, Ok(page == "1" ? "{\"Data\":[" + string.Join(",", Enumerable.Repeat("""{"LineItemCategory":"Usage","RequireAmount":"0.01"}""", 100)) + "]}" : """{"Data":[{"LineItemCategory":"Usage","RequireAmount":"0.5"}]}""")),
                _ => (HttpStatusCode.OK, """{"code":"NotFound"}""")
            };
        });
        using var http = new HttpClient(site);
        var secrets = new Secrets();
        secrets.Write(QianwenUsage.International.SessionKey, new QianwenUsage.Session("access", null, "").Serialize());
        using var service = new UsageService(new Desktop(), new DataLocations("", "", "", "", ""), http, () => now, secrets);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.QwenCloud }] }; settings.Normalize();

        var snap = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.QwenCloud);
        bool nonSeatOk = snap.LiveQuota && snap.Metrics[0] is { Total: 200000, Used: 50000 } && snap.Metrics[1] is { Amount: 1.5m, Currency: "USD" }
            && hosts.SetEquals(["cli.qwencloud.com"]) && region == "ap-southeast-1" && !actions.Contains("GetSeatSubscriptionSummary") && actions.Count(a => a == "MaasListConsumeSummary") == 2;
        seatAccount = true; var seats = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.QwenCloud);
        seatsFail = true; var seatErr = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.QwenCloud);
        secrets.Write(QianwenUsage.International.SessionKey, new QianwenUsage.Session("access", now.AddMinutes(-1), "").Serialize());
        actions.Clear(); var expired = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.QwenCloud);
        check("QwenCloud paginates USD consumption in ap-southeast-1, gates seats by gray flag, handles seat errors, and skips HTTP when expired",
            nonSeatOk && seats.Metrics.Any(m => m.Label == "团队版 · 每月额度" && m.Total == 25000)
            && seatErr.LiveQuota && seatErr.Metrics.Any(m => m.Label == "本月扣费")
            && expired.StatusLabel == "登录已失效" && actions.Count == 0);
    }

    private sealed class Site(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }
    private sealed class Secrets : IProviderSecrets
    {
        private readonly Dictionary<Guid, string> _values = [];
        public string Read(Guid instanceId) => _values.TryGetValue(instanceId, out var value) ? value : "";
        public void Write(Guid instanceId, string secret) => _values[instanceId] = secret;
        public void Delete(Guid instanceId) => _values.Remove(instanceId);
    }
    private sealed class Desktop : IDesktopSources
    {
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
    }
}
