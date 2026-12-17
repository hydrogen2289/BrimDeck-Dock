using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class VolcengineArkUsageTests
{
    private const string AfpResponse = """{"Result":{"PlanType":"Large","AFPDaily":{"Quota":"500.0","Used":"100.0","ResetTime":1796100000000},"AFPFiveHour":{"Quota":"200.0","Used":"49.0","ResetTime":1796000000000},"AFPWeekly":{"Quota":"1000.0","Used":"512.0","ResetTime":1796500000000},"AFPMonthly":{"Quota":"3000.0","Used":"990.0","ResetTime":1798000000000}}}""";
    private const string CodingPlanResponse = """{"Result":{"QuotaUsage":[{"Level":"session","Percent":18,"ResetTimestamp":1796001000},{"Level":"weekly","Percent":40,"ResetTimestamp":1796501000},{"Level":"monthly","Percent":22,"ResetTimestamp":1798001000}]}}""";
    private const string SeatListCodingResponse = """{"Result":{"Data":[{"SeatID":"seat-c-1","BillingStatus":2,"SeatStatus":"2"},{"SeatID":"seat-c-2","BillingStatus":2,"SeatStatus":"1"},{"SeatID":"seat-old","BillingStatus":3,"SeatStatus":"2"}],"Total":3}}""";
    private const string SeatListAgentResponse = """{"Result":{"Data":[{"SeatID":"seat-a-1","BillingStatus":2,"SeatStatus":"2"}],"Total":1}}""";
    private const string CodingSeatUsagesResponse = """{"Result":{"Data":[{"SeatID":"seat-c-1","ShortTermUsage":"30","WeeklyUsage":"50","MonthlyUsage":"60","MonthlyResetMilestone":1798001500},{"SeatID":"seat-c-2","ShortTermUsage":"10","WeeklyUsage":"20","MonthlyUsage":"40","MonthlyResetMilestone":1798001200}]}}""";
    private const string SingleSeatUsageResponse = """{"Result":{"SeatInfoUsage":{"SeatID":"seat-c-1","ProjectName":"default","MonthlyResetMilestone":1798001500,"ShortTermUsage":"12.5","WeeklyUsage":"35.0","MonthlyUsage":"46.0"}}}""";
    private const string SeatAfpUsageResponse = """{"Result":{"SeatAFPUsages":[{"SeatID":"seat-a-1","PlanType":"Medium","AFPFiveHour":{"Quota":"400.0","Used":"50.0","ResetTime":1796002000000},"AFPMonthly":{"Quota":"5000.0","Used":"2250.0","ResetTime":1798002000000}}]}}""";
    private const string BalanceResponse = """{"Result":{"AvailableBalance":"128.50","CashBalance":"100.00"}}""";

    public static async Task Run(string root, Action<string, bool> check)
    {
        var previousLanguage = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            var now = new DateTimeOffset(2026, 11, 21, 18, 0, 0, TimeSpan.Zero);

            // 1. Static AK/SK packing, host pinning, and V4 HMAC-SHA256 signing & host routing.
            var creds = VolcengineArkUsage.ParseStaticSecret(VolcengineArkUsage.PackStaticSecret("  AKLT12345  ", "  SKSECRET67890  "));
            var stsCreds = new VolcengineArkUsage.Credentials("AK_TEST", "SK_TEST", "STS_TOK_999");
            using var signed = VolcengineArkUsage.SignRequest(VolcengineArkUsage.China, stsCreds, "ark", "2024-01-01", "GetAFPUsage", "{}", now);
            using var staticSigned = VolcengineArkUsage.SignRequest(VolcengineArkUsage.International, creds!, "billing", "2022-01-01", "QueryBalanceAcct", "{}", now);
            using var billingCn = VolcengineArkUsage.SignRequest(VolcengineArkUsage.China, creds!, "billing", "2022-01-01", "Probe", "{}", now);
            using var arkBp = VolcengineArkUsage.SignRequest(VolcengineArkUsage.International, creds!, "ark", "2024-01-01", "Probe", "{}", now);
            var auth = signed.Headers.GetValues("Authorization").First();
            var sigPart = auth.Split("Signature=")[1];
            check("Volcengine/BytePlus parses AK/SK formats, pins OAuth URLs, and signs V4 requests to documented hosts",
                creds is { AccessKeyId: "AKLT12345", SecretAccessKey: "SKSECRET67890" } && !creds.ToString().Contains("SKSECRET67890", StringComparison.Ordinal)
                && VolcengineArkUsage.ParseStaticSecret("AK1:SK1") is { AccessKeyId: "AK1", SecretAccessKey: "SK1" }
                && VolcengineArkUsage.ParseStaticSecret("AK2\nSK2") is { AccessKeyId: "AK2", SecretAccessKey: "SK2" }
                && VolcengineArkUsage.ParseStaticSecret("ONLYONE") is null
                && VolcengineArkUsage.LoginUrlMatches(VolcengineArkUsage.China, "https://signin.volcengine.com/device")
                && !VolcengineArkUsage.LoginUrlMatches(VolcengineArkUsage.China, "http://signin.volcengine.com/device")
                && VolcengineArkUsage.LoginUrlMatches(VolcengineArkUsage.International, "https://signin.byteplus.com/device")
                && !VolcengineArkUsage.LoginUrlMatches(VolcengineArkUsage.International, "https://signin.volcengine.com/device")
                && signed.Headers.GetValues("X-Date").First() == "20261121T180000Z"
                && signed.Headers.GetValues("X-Security-Token").First() == "STS_TOK_999"
                && signed.Headers.GetValues("X-Content-Sha256").First() == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("{}"))).ToLowerInvariant()
                && auth.StartsWith("HMAC-SHA256 Credential=AK_TEST/20261121/cn-beijing/ark/request, SignedHeaders=", StringComparison.Ordinal)
                && sigPart.Length == 64 && sigPart.All(char.IsAsciiHexDigitLower)
                && !staticSigned.Headers.Contains("X-Security-Token")
                && signed.RequestUri!.Host == "ark.cn-beijing.volcengineapi.com" && billingCn.RequestUri!.Host == "open.volcengineapi.com"
                && arkBp.RequestUri!.Host == "ark.ap-southeast-1.byteplusapi.com" && staticSigned.RequestUri!.Host == "billing.byteplusapi.com");

            // 2. Multi-plan ReadAsync, 403 partial skip, single-seat GetSeatInfoUsage, paginated ListSeatInfos, and 401 rejection.
            using (var multiHttp = new HttpClient(new StubHandler(req => req.RequestUri!.Query switch
            {
                var q when q.Contains("Action=GetAFPUsage") => JsonResponse(AfpResponse),
                var q when q.Contains("Action=GetCodingPlanUsage") => JsonResponse(CodingPlanResponse),
                var q when q.Contains("Action=ListSeatInfos") => JsonResponse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("agent_plan_enterprise") ? SeatListAgentResponse : SeatListCodingResponse),
                var q when q.Contains("Action=ListSeatInfoUsages") => JsonResponse(CodingSeatUsagesResponse),
                var q when q.Contains("Action=GetSeatAFPUsage") => JsonResponse(SeatAfpUsageResponse),
                var q when q.Contains("Action=QueryBalanceAcct") => JsonResponse(BalanceResponse),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            })))
            {
                var reading = await VolcengineArkUsage.ReadAsync(multiHttp, VolcengineArkUsage.China, creds!, now, CancellationToken.None);
                using var seatDoc = JsonDocument.Parse(SeatListCodingResponse);
                check("Volcengine extracts running seats and combines AFP, Coding Plan, enterprise seats, and CNY balance",
                    VolcengineArkUsage.ExtractSeatIds(seatDoc.RootElement.Get("Result")).SequenceEqual(["seat-c-1", "seat-c-2"])
                    && reading.Metrics.Any(m => m.Id.StartsWith("afp-personal") && m is { Kind: MetricKind.Count, Window: 300, Used: 49, Total: 200 } && m.ResetAt == DateTimeOffset.FromUnixTimeMilliseconds(1796000000000))
                    && reading.Metrics.Where(m => m.Id.StartsWith("coding-personal")).Select(m => m.Percent).SequenceEqual([18d, 40d, 22d])
                    && reading.Metrics.Any(m => m.Id.StartsWith("coding-seat")) && reading.Metrics.Any(m => m.Id.StartsWith("afp-seat"))
                    && reading.Metrics.Any(m => m is { Kind: MetricKind.Balance, Amount: 128.50m, Currency: "CNY" }));
            }

            string singleBody = ""; var listBodies = new List<string>(); int usageSeats = 0; bool rejected401 = false;
            using (var partialHttp = new HttpClient(new StubHandler(req => req.RequestUri!.Query switch
            {
                var q when q.Contains("Action=GetAFPUsage") => JsonResponse("""{"ResponseMetadata":{"Error":{"Code":"AccessDenied"}}}""", HttpStatusCode.Forbidden),
                var q when q.Contains("Action=GetCodingPlanUsage") => JsonResponse(CodingPlanResponse),
                var q when q.Contains("Action=QueryBalanceAcct") => JsonResponse(BalanceResponse),
                _ => JsonResponse("""{"Result":{"Data":[]}}""")
            })))
            using (var singleHttp = new HttpClient(new StubHandler(req =>
            {
                var b = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (req.RequestUri!.Query.Contains("Action=ListSeatInfos")) return JsonResponse(b.Contains("coding_plan_enterprise") ? """{"Result":{"Data":[{"SeatID":"seat-c-1","BillingStatus":2,"SeatStatus":"2"}],"Total":1}}""" : """{"Result":{"Data":[],"Total":0}}""");
                if (req.RequestUri.Query.Contains("Action=GetSeatInfoUsage")) { singleBody = b; return JsonResponse(SingleSeatUsageResponse); }
                return JsonResponse("""{"Result":{}}""");
            })))
            using (var pagedHttp = new HttpClient(new StubHandler(req =>
            {
                var b = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                if (req.RequestUri!.Query.Contains("Action=ListSeatInfos"))
                {
                    if (!b.Contains("coding_plan_enterprise")) return JsonResponse("""{"Result":{"Data":[],"Total":0}}""");
                    listBodies.Add(b); using var r = JsonDocument.Parse(b); int p = r.RootElement.Get("PageNum").GetInt32();
                    var seats = Enumerable.Range((p - 1) * 100, p == 1 ? 100 : 50).Select(i => $$"""{"SeatID":"seat-{{i}}","BillingStatus":2,"SeatStatus":"2"}""");
                    return JsonResponse($$$"""{"Result":{"Data":[{{{string.Join(",", seats)}}}],"Total":150}}""");
                }
                if (req.RequestUri.Query.Contains("Action=ListSeatInfoUsages")) { using var r = JsonDocument.Parse(b); usageSeats += r.RootElement.Get("SeatIDs").GetArrayLength(); return JsonResponse(CodingSeatUsagesResponse); }
                return JsonResponse("""{"Result":{}}""");
            })))
            using (var badHttp = new HttpClient(new StubHandler(_ => JsonResponse("""{"ResponseMetadata":{"Error":{"Code":"InvalidAccessKey"}}}""", HttpStatusCode.Unauthorized))))
            {
                var partial = await VolcengineArkUsage.ReadAsync(partialHttp, VolcengineArkUsage.China, creds!, now, CancellationToken.None);
                var single = await VolcengineArkUsage.ReadAsync(singleHttp, VolcengineArkUsage.China, creds!, now, CancellationToken.None);
                await VolcengineArkUsage.ReadAsync(pagedHttp, VolcengineArkUsage.China, creds!, now, CancellationToken.None);
                try { await VolcengineArkUsage.ReadAsync(badHttp, VolcengineArkUsage.China, creds!, now, CancellationToken.None); } catch (VolcengineArkUsage.RejectedException) { rejected401 = true; }
                check("Volcengine skips 403 per action, reads single-seat GetSeatInfoUsage, paginates >100 seats, and throws RejectedException on 401",
                    partial.Metrics.Count == 4 && partial.Metrics.Any(m => m.Kind == MetricKind.Balance)
                    && single.Metrics.First(m => m.Id == "coding-seat-5h").Percent == 12.5 && singleBody.Contains("\"SeatID\":\"seat-c-1\"") && !singleBody.Contains("Scene")
                    && listBodies.Count == 2 && listBodies.All(b => b.Contains("\"BillingStatus\":[2]")) && usageSeats == 150
                    && rejected401);
            }

            // 3. OAuth Device Code login, STS auto-refresh, disconnect, manual BytePlus AK/SK, and revoked AK/SK fallback to OAuth.
            int tokenCalls = 0; bool refreshedCalled = false; var secrets = new MemorySecrets();
            using (var oauthHttp = new HttpClient(new StubHandler(req =>
            {
                var uri = req.RequestUri!.AbsoluteUri;
                if (uri.EndsWith(VolcengineArkUsage.DeviceAuthPath)) return JsonResponse("""{"device_code":"dev-1","user_code":"ABCD-1234","verification_uri":"https://signin.volcengine.com/authorize/oauth/device?trace_id=t1","expires_in":300,"interval":1}""");
                if (uri.EndsWith(VolcengineArkUsage.TokenPath))
                {
                    if (req.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("grant_type=refresh_token"))
                    { refreshedCalled = true; return JsonResponse(JsonSerializer.Serialize(new { access_token = JsonSerializer.Serialize(new { access_key_id = "AK_NEW", secret_access_key = "SK_NEW", session_token = "STS_NEW" }), refresh_token = "RT_NEW", expires_in = 3600 })); }
                    if (++tokenCalls == 1) return JsonResponse("""{"error":"authorization_pending"}""", HttpStatusCode.BadRequest);
                    return JsonResponse(JsonSerializer.Serialize(new { access_token = JsonSerializer.Serialize(new { access_key_id = "AK_INIT", secret_access_key = "SK_INIT", session_token = "STS_INIT" }), refresh_token = "RT_INIT", expires_in = 3600 }));
                }
                if (req.RequestUri.Query.Contains("Action=GetCodingPlanUsage")) return JsonResponse(CodingPlanResponse);
                if (req.RequestUri.Query.Contains("Action=QueryBalanceAcct")) return JsonResponse(BalanceResponse);
                return JsonResponse("""{"Result":{"Data":[]}}""");
            })))
            {
                using var service = new UsageService(new FakeDesktop(), DataLocations.Resolve(root, root, root, null, null), oauthHttp, () => now, secrets);
                string openedUrl = "", shownCode = "", codeWhenOpened = "";
                bool connected = await service.ConnectVolcengineAsync(ProviderId.VolcengineArk, url => { openedUrl = url; codeWhenOpened = shownCode; return true; }, c => shownCode = c, CancellationToken.None);
                secrets.Write(VolcengineArkUsage.China.SessionKey, new VolcengineArkUsage.Session("AK_OLD", "SK_OLD", "STS_OLD", "RT_INIT", now.AddSeconds(30)).Serialize());
                using var signedIn = new ConfiguredProviders(secrets, oauthHttp, () => now);
                var snap = (await signedIn.TestAsync(new AppEntry { Id = ProviderId.VolcengineArk })).Snapshot;
                var savedAfter = VolcengineArkUsage.Session.Parse(secrets.Read(VolcengineArkUsage.China.SessionKey));
                service.DisconnectVolcengine(ProviderId.VolcengineArk);
                check("Volcengine OAuth device flow shows code before browser, auto-refreshes expiring STS, and disconnects cleanly",
                    connected && openedUrl.StartsWith("https://signin.volcengine.com/") && codeWhenOpened == "ABCD-1234"
                    && refreshedCalled && snap.LiveQuota && savedAfter is { AccessKeyId: "AK_NEW", RefreshToken: "RT_NEW" }
                    && !service.VolcengineConnected(ProviderId.VolcengineArk));
            }

            var manualSecrets = new MemorySecrets(); var entry = new AppEntry { Id = ProviderId.BytePlusArk };
            ProviderSnapshot missingSnap, okSnap, badSnap, fallbackSnap;
            var keysUsed = new List<string>();
            using (var manualHttp = new HttpClient(new StubHandler(req => req.RequestUri!.Query.Contains("Action=GetCodingPlanUsage") ? JsonResponse(CodingPlanResponse) : req.RequestUri.Query.Contains("Action=QueryBalanceAcct") ? JsonResponse(BalanceResponse) : JsonResponse("""{"Result":{"Data":[]}}"""))))
            using (var configured = new ConfiguredProviders(manualSecrets, manualHttp, () => now))
            {
                missingSnap = (await configured.TestAsync(entry)).Snapshot;
                manualSecrets.Write(entry.InstanceId, VolcengineArkUsage.PackStaticSecret("AK_BP_99", "SK_BP_SECRET_99"));
                okSnap = (await configured.TestAsync(entry)).Snapshot;
            }
            using (var rejectHttp = new HttpClient(new StubHandler(_ => JsonResponse("""{"ResponseMetadata":{"Error":{"Code":"SignatureDoesNotMatch"}}}""", HttpStatusCode.Unauthorized))))
            using (var configured = new ConfiguredProviders(manualSecrets, rejectHttp, () => now))
                badSnap = (await configured.TestAsync(entry)).Snapshot;
            var bothSecrets = new MemorySecrets(); var both = new AppEntry { Id = ProviderId.VolcengineArk };
            bothSecrets.Write(both.InstanceId, VolcengineArkUsage.PackStaticSecret("AK_REVOKED", "SK_REVOKED"));
            bothSecrets.Write(VolcengineArkUsage.China.SessionKey, new VolcengineArkUsage.Session("AK_STS", "SK_STS", "STS_TOKEN", "RT", now.AddHours(1)).Serialize());
            using (var bothHttp = new HttpClient(new StubHandler(req =>
            {
                var h = req.Headers.Authorization?.ToString() ?? string.Join(" ", req.Headers.TryGetValues("Authorization", out var v) ? v : []);
                keysUsed.Add(h.Contains("AK_REVOKED") ? "keys" : h.Contains("AK_STS") ? "sign-in" : "other");
                if (h.Contains("AK_REVOKED")) return JsonResponse("""{"ResponseMetadata":{"Error":{"Code":"InvalidAccessKey"}}}""", HttpStatusCode.Unauthorized);
                return req.RequestUri!.Query.Contains("Action=GetCodingPlanUsage") ? JsonResponse(CodingPlanResponse) : req.RequestUri.Query.Contains("Action=QueryBalanceAcct") ? JsonResponse(BalanceResponse) : JsonResponse("""{"Result":{"Data":[]}}""");
            })))
            using (var configured = new ConfiguredProviders(bothSecrets, bothHttp, () => now))
                fallbackSnap = (await configured.TestAsync(both)).Snapshot;
            check("BytePlus manual AK/SK reads USD balance, redacts 401 secrets, and Volcengine falls back from revoked AK/SK to OAuth sign-in",
                missingSnap.StatusLabel == "未配置"
                && okSnap.LiveQuota && okSnap.Metrics.Any(m => m is { Kind: MetricKind.Balance, Currency: "USD", Amount: 128.50m })
                && badSnap.StatusLabel == "密钥无效" && !badSnap.Status.Contains("SK_BP_SECRET_99") && !badSnap.Status.Contains("AK_BP_99")
                && keysUsed.FirstOrDefault() == "keys" && keysUsed.Contains("sign-in") && fallbackSnap.LiveQuota);
        }
        finally { Loc.Use(previousLanguage); }
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class FakeDesktop : IDesktopSources
    {
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }
    private sealed class MemorySecrets : IProviderSecrets
    {
        private readonly Dictionary<Guid, string> _items = [];
        public string Read(Guid instanceId) => _items.GetValueOrDefault(instanceId, "");
        public void Write(Guid instanceId, string secret) { if (secret.Length == 0) _items.Remove(instanceId); else _items[instanceId] = secret; }
        public void Delete(Guid instanceId) => _items.Remove(instanceId);
    }
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
