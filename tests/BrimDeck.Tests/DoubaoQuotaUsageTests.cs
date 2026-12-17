using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class DoubaoQuotaUsageTests
{
    private const string CombinedSummaryJson = """
    {"code":0,"data":{
      "member_info":{"hasActiveSubscription":true,"hasEnterpriseSubscription":true,"enterprise_type":2,"plan_name":"Pro"},
      "window_limit_section":{"window_limit_groups":[{"feature_group":"chat","feature_group_name":"对话与深度思考","window_limits":[
        {"window_type":1,"used_percent":0,"less_than_one_percent":true,"end_time":1796000000},
        {"window_type":2,"used_percent":42.5,"end_time":1796500000}]}]},
      "enterprise_window_limit_section":{"window_limit_groups":[{"feature_group":"ent_pool","feature_group_name":"团队算力池","window_limits":[{"window_type":4,"item_type":1,"used_percent":65.0,"end_time":1798000000}]}]},
      "enterprise_package_entitlement_groups":[{"feature_group":"ent_pool","entitlements":[
        {"display":{"title":"高级推理"},"total_used_percent":24,"used_amount":120,"total_amount":500},
        {"display":{"title":"文档协作"},"total_used_percent":50,"used_amount":50,"total_amount":100}]}],
      "quota_package_section":{"window_limit_groups":[{"feature_group_name":"生图加油包","window_limits":[{"window_type":3,"used_amount":30,"total_amount":100,"end_time":1799000000}]}]},
      "incentive_quota_section":{"window_limit_groups":[{"feature_group_name":"邀请福利","window_limits":[{"window_type":3,"used_percent":15,"end_time":1799500000}]}]}}}
    """;
    private const string ExemptionSummaryJson = """{"code":0,"data":{"member_info":{"hasActiveSubscription":false,"hasEnterpriseSubscription":true,"enterprise_type":1},"enterprise_window_limit_section":{"window_limit_groups":[{"window_limits":[{"window_type":1,"used_percent":10,"exemption":{"active":true,"end_time":1796000000}}]}]}}}""";
    private const string FreeSummaryJson = """{"code":0,"data":{"member_info":{"hasActiveSubscription":false,"hasEnterpriseSubscription":false}}}""";

    public static async Task Run(string root, Action<string, bool> check)
    {
        var previousLanguage = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            // Session security, CRLF injection guard, CSRF header, and Doubao vs Dola endpoint routing.
            var session = new DoubaoQuotaUsage.Session(new() { ["sessionid"] = "sess-secret-123", ["passport_csrf_token_default"] = "csrf-fallback-1", ["bad"] = "line1\r\nEvil: 1" }, "user-42");
            var parsed = DoubaoQuotaUsage.Session.Parse(session.Serialize());
            using var cnReq = DoubaoQuotaUsage.BuildRequest(DoubaoQuotaUsage.China, DoubaoQuotaUsage.SummaryPath, parsed!);
            using var intlReq = DoubaoQuotaUsage.BuildRequest(DoubaoQuotaUsage.International, DoubaoQuotaUsage.International.QuotaPath, parsed!);
            check("Doubao/Dola session redacts secrets, strips CRLF cookies, rejects missing auth, and routes summary vs overview with CSRF",
                !session.ToString().Contains("sess-secret-123", StringComparison.Ordinal)
                && parsed is { Account: "user-42" } && parsed.CookieHeader().Contains("sessionid=sess-secret-123") && !parsed.CookieHeader().Contains("Evil")
                && DoubaoQuotaUsage.Session.Parse("""{"Cookies":{"ttwid":"abc"}}""") is null
                && cnReq.RequestUri!.AbsoluteUri == "https://www.doubao.com/alice/commerce/sale/subscription/quota/summary/"
                && cnReq.Headers.GetValues("x-csrf-token").First() == "csrf-fallback-1"
                && intlReq.RequestUri!.AbsoluteUri == "https://www.dola.com/alice/commerce/sale/subscription/overview/");

            // ParseSummary: combined personal/enterprise/packs, exemption unlimited, free account, and auth error codes.
            DoubaoQuotaUsage.Reading Parse(string json) { using var d = JsonDocument.Parse(json); return DoubaoQuotaUsage.ParseSummary(d.RootElement); }
            bool ThrowsRejected(string json) { try { Parse(json); return false; } catch (DoubaoQuotaUsage.RejectedException) { return true; } }
            var combined = Parse(CombinedSummaryJson);
            var exempt = Parse(ExemptionSummaryJson);
            var free = Parse(FreeSummaryJson);
            check("Doubao ParseSummary parses combined windows/drill-down/packs/rewards, unlimited exemption, free tier, and auth-error codes",
                combined.Metrics[0] is { Percent: 0.5, Window: 300 }
                && combined.Metrics.Any(m => m is { Kind: MetricKind.Count, Used: 120, Total: 500 })
                && combined.Metrics.Any(m => m is { Kind: MetricKind.Count, Used: 30, Total: 100 })
                && combined.Metrics.Any(m => m.Percent == 15)
                && exempt.Metrics.Single() is { Unlimited: true, Percent: 0 }
                && free is { FreeWithoutQuota: true, Metrics.Count: 0 }
                && ThrowsRejected("""{"data":null,"code":710012001,"msg":"Session expired."}""")
                && ThrowsRejected("""{"code":10001,"msg":"not login"}"""));

            // UsageService end-to-end: unsigned, Doubao live, 401 stale retention, and Dola free overview.
            var now = new DateTimeOffset(2026, 11, 21, 18, 0, 0, TimeSpan.FromHours(8));
            var status = HttpStatusCode.OK; var body = CombinedSummaryJson; string lastHost = "", lastPath = "";
            using var http = new HttpClient(new StubHandler(req => { lastHost = req.RequestUri!.Host; lastPath = req.RequestUri.AbsolutePath; return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }; }));
            var desktop = new FakeDesktop();
            using var service = new UsageService(desktop, DataLocations.Resolve(root, root, root, null, null), http, () => now);
            var settings = new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Doubao }, new AppEntry { Id = ProviderId.Dola }] };

            var initial = await service.RefreshAsync(settings);
            bool unsignedZeroNet = lastHost == "" && initial.Where(s => s.Id is ProviderId.Doubao or ProviderId.Dola).Count(s => !s.LiveQuota && s.Metrics.Count == 0) == 2;
            desktop.Sessions[ProviderId.Doubao] = parsed!.Serialize();
            desktop.Sessions[ProviderId.Dola] = parsed!.Serialize();
            var doubaoLive = (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Doubao);
            status = HttpStatusCode.Unauthorized;
            var stale401 = (await service.RefreshAsync(new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Doubao }] })).Single(s => s.Id == ProviderId.Doubao);
            status = HttpStatusCode.OK; body = FreeSummaryJson;
            var freeDola = (await service.RefreshAsync(new DeckSettings { Apps = [new AppEntry { Id = ProviderId.Dola }] })).Single(s => s.Id == ProviderId.Dola);
            check("Doubao and Dola service skips unsigned HTTP, reads live quotas, retains stale on 401, and reports free Dola overview",
                unsignedZeroNet && doubaoLive is { LiveQuota: true, IsStale: false, Metrics.Count: 6 }
                && stale401 is { StatusLabel: "登录已失效", IsStale: true, Metrics.Count: 6 }
                && lastHost == "www.dola.com" && lastPath == DoubaoQuotaUsage.OverviewPath && freeDola.StatusLabel == "无额度");
        }
        finally { Loc.Use(previousLanguage); }
    }

    private sealed class FakeDesktop : IDesktopSources
    {
        public Dictionary<ProviderId, string> Sessions { get; } = [];
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
        public string? ReadDoubaoQuotaSession(ProviderId id) => Sessions.GetValueOrDefault(id);
    }
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
