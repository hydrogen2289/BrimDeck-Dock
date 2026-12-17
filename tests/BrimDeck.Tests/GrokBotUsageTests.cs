using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

static class GrokBotUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        JsonElement Json(string value) { using var doc = JsonDocument.Parse(value); return doc.RootElement.Clone(); }
        const string slice = "sand.client.slice.account.auth0%7Cuser_FIXTURE.weekly-usage.cache";
        string Cache(double percent, long readAt) => $$$"""
            {"schemaVersion":2,"value":{"kind":"present","selectedTeamId":null,"reading":{"usage":{"percentUsed":{{{percent.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},"nextResetMs":1792308098721,"isSandTrial":false,"hasNonZeroIncludedLimit":true,"isTeamSeat":false,"onDemand":null,"grokPlanLabel":"Grok Bot Plan"},"readAtMs":{{{readAt}}}},"expiresAtMs":1792308098721}}
            """;

        var cached = GrokBotUsage.Cache(Json(Cache(1.509722, 1791721201139)));
        var status = GrokBotUsage.Status(Json("""{"usagePercent":2.565521,"nextResetTimestampUtc":"2026-10-18T07:21:38.721Z","grokPlanLabel":"Grok Bot Plan","onDemand":{"spendCents":120}}"""));
        var pooled = GrokBotUsage.Status(Json("""{"usagePercent":40,"usesPooledEnterpriseAllowance":true,"grokPlanLabel":"Enterprise"}"""));
        check("Grok Bot parses cached and online weekly usage, hides pooled enterprise percent, and ignores invalid payloads",
            cached is { UsedPercent: 1.509722, Plan: "Grok Bot Plan" } && cached.ResetAt == DateTimeOffset.FromUnixTimeMilliseconds(1792308098721)
            && GrokBotUsage.Cache(Json("""{"schemaVersion":2,"value":{"kind":"absent"}}""")) is null && GrokBotUsage.Cache(Json("[]")) is null
            && status is { UsedPercent: 2.565521, Plan: "Grok Bot Plan" } && status.Quotas.Count == 1
            && pooled is { UsedPercent: null, Plan: "Enterprise" } && pooled.Quotas.Count == 0
            && GrokBotUsage.Status(Json("""{"nextResetTimestampUtc":"2026-10-18T07:21:38.721Z"}""")) is null);

        var roaming = Path.Combine(root, "grok-roaming");
        var folder = GrokBotUsage.Folder(roaming);
        var persistence = Path.Combine(folder, "sand-client-persistence"); Directory.CreateDirectory(persistence);
        var now = DateTimeOffset.Parse("2026-10-11T20:30:00+08:00");
        void Write(string name, string text) => File.WriteAllText(Path.Combine(persistence, Base32(name) + ".blob"), text);
        Write("sand.client.slice.account.auth0%7Cuser_OLD.weekly-usage.cache", Cache(9, now.AddDays(-2).ToUnixTimeMilliseconds()));
        Write(slice, Cache(1.5, now.AddMinutes(-10).ToUnixTimeMilliseconds()));
        Write("sand.client.slice.account.auth0%7Cuser_BROKEN.weekly-usage.cache", "{\"schemaVersion\":2,\"value\":");
        Write("sand.client.slice.account.auth0%7Cuser_FIXTURE.roster.last-roster", Cache(77, now.ToUnixTimeMilliseconds()));
        File.WriteAllText(Path.Combine(persistence, "notbase32!.blob"), Cache(55, now.ToUnixTimeMilliseconds()));
        check("Grok Bot ReadCache selects newest weekly-usage slice and skips corrupt or unrelated blobs",
            GrokBotUsage.ReadCache(folder) is { UsedPercent: 1.5 });

        var locations = DataLocations.Resolve(Path.Combine(root, "grok-home"), roaming, root, null, null);
        var desktop = new Desktop();
        using var handler = new Handler(); using var http = new HttpClient(handler);
        var clock = now;
        using var service = new UsageService(desktop, locations, http, () => clock);
        DeckSettings Rows(params bool[] online) { var s = new DeckSettings { Apps = online.Select(o => new AppEntry { QuotaSource = ProviderId.GrokBot, QuotaOnline = o }).ToList() }; s.Normalize(); return s; }
        async Task<IReadOnlyList<DashboardColumn>> Columns(DeckSettings s) => DashboardUsage.Columns(s, await service.RefreshAsync(s));

        var one = Rows(true);
        var liveCol = (await Columns(one)).Single().Quota;
        handler.Calls.Clear(); await Columns(Rows(true, true));
        bool sharedOnline = handler.Calls.Count == 1;
        handler.Calls.Clear(); clock = now.AddMinutes(1); handler.Status = HttpStatusCode.ServiceUnavailable;
        var stale503 = (await Columns(one)).Single().Quota;
        handler.Status = HttpStatusCode.Unauthorized;
        var fallback401 = (await Columns(one)).Single().Quota;
        handler.Status = HttpStatusCode.OK;
        check("Grok Bot online rows share one request, retain stale online quota on 503, and fall back to desktop cache on 401",
            liveCol is { LiveQuota: true, IsStale: false, Plan: "Grok Bot Plan" } && liveCol.Quotas is [{ UsedPercent: 2.5, Minutes: 10080 }]
            && sharedOnline && stale503.IsStale && stale503.Quotas.Single().UsedPercent == 2.5 && stale503.QuotaTime == now
            && fallback401.IsStale && fallback401.Quotas.Single().UsedPercent == 1.5);

        handler.Calls.Clear(); var reads = desktop.Reads;
        var mixed = await Columns(Rows(true, false));
        bool mixedOk = handler.Calls.Count == 1 && desktop.Reads == reads + 1 && !mixed[0].Quota.IsStale
            && mixed[1].Quota is { IsStale: true, LiveQuota: true } && mixed[1].Quota.Quotas.Single().UsedPercent == 1.5;
        handler.Calls.Clear(); reads = desktop.Reads;
        await Columns(Rows(false, false));
        bool offlineZeroNet = handler.Calls.Count == 0 && desktop.Reads == reads;
        desktop.SignIn = new(true, ""); var signedOut = (await Columns(one)).Single().Quota;
        desktop.SignIn = new(true, "", true); var unreadable = (await Columns(one)).Single().Quota;
        Directory.Delete(folder, true); var noCache = (await Columns(Rows(false))).Single().Quota;
        check("Grok Bot offline rows send no requests, signed-out clears old values, unreadable sign-in uses cache, and missing cache stays empty",
            mixedOk && offlineZeroNet && !signedOut.LiveQuota && signedOut.Quotas.Count == 0
            && unreadable.IsStale && unreadable.Quotas.Single().UsedPercent == 1.5
            && !noCache.LiveQuota && noCache.Quotas.Count == 0);
    }

    private static string Base32(string text)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        var result = new StringBuilder(); int buffer = 0, bits = 0;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { bits -= 5; result.Append(alphabet[(buffer >> bits) & 31]); }
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) result.Append(alphabet[(buffer << (5 - bits)) & 31]);
        return result.ToString();
    }

    private sealed class Desktop : IDesktopSources
    {
        public GrokBotSignIn SignIn { get; set; } = new(true, "fixture-grok");
        public int Reads { get; private set; }
        public GrokBotSignIn ReadGrokBotDesktop(DataLocations locations) { Reads++; return SignIn; }
        public string? ReadCursorToken(string database) => "fixture-cursor";
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<string> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri != GrokBotUsage.StatusUri || request.Method != HttpMethod.Post)
                throw new InvalidOperationException("Unexpected Grok Bot destination");
            lock (Calls) Calls.Add(request.Headers.Authorization?.Parameter ?? "");
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Status == HttpStatusCode.OK
                ? """{"usagePercent":2.5,"nextResetTimestampUtc":"2026-10-18T07:21:38.721Z","grokPlanLabel":"Grok Bot Plan","onDemand":{"spendCents":120}}""" : "") });
        }
    }
}
