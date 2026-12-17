using System.Net;
using System.Text.Json;
using BrimDeck.Core;

static class CodeAgentUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var home = Path.Combine(root, "codeagent-home");
        var project = Path.Combine(home, "projects", "D--work");
        var session = Path.Combine(project, "session-1");
        Directory.CreateDirectory(Path.Combine(session, "observability"));
        Directory.CreateDirectory(Path.Combine(session, "model-io"));
        Directory.CreateDirectory(Path.Combine(session, "subagents"));
        var now = DateTimeOffset.Now; var time = now.AddMinutes(-1).ToString("O");
        string Assistant(string id, long input, long output, long read = 0) => JsonSerializer.Serialize(new
        {
            type = "assistant", timestamp = time, _cac_modelId = "maas-test-codeagent",
            message = new { id, type = "message", role = "assistant", model = "maas-test", usage = new { input_tokens = input, cache_read_input_tokens = read, cache_creation_input_tokens = 0, output_tokens = output } }
        });
        File.WriteAllText(Path.Combine(project, "session-1.jsonl"),
            Assistant("msg_1", 0, 0) + "\n" + Assistant("msg_1", 100, 20, 50) + "\n" + Assistant("msg_3", 0, 0) + "\n");
        File.WriteAllText(Path.Combine(session, "subagents", "agent-a.jsonl"), Assistant("msg_2", 10, 5) + "\n");
        string Metrics(string id, long input, long output) => JsonSerializer.Serialize(new
        { type = "query-metrics", timestamp = time, message_id = id, model = "maas-test", usage = new { input_tokens = input, output_tokens = output, cache_read_input_tokens = id == "msg_1" ? 50 : 0, cache_creation_input_tokens = 0 } });
        File.WriteAllText(Path.Combine(session, "observability", "obs.jsonl"),
            Metrics("msg_1", 100, 20) + "\n" + JsonSerializer.Serialize(new { type = "tool-metrics", timestamp = time, usage = new { input_tokens = 9 } }) + "\n" + Metrics("msg_3", 300, 30) + "\n" + Metrics("msg_4", 40, 4) + "\n");
        File.WriteAllText(Path.Combine(session, "model-io", "model-io-0.jsonl"),
            JsonSerializer.Serialize(new { type = "model-io", timestamp = time, model = "maas-test", usage = new { input_tokens = 100, output_tokens = 20 } }) + "\n");

        var reader = new LogReader();
        var data = reader.Read(ProviderId.CodeAgent, home, now);
        var userHome = Path.Combine(root, "codeagent-user");
        check("CodeAgent deduplicates streamed/subagent/observability records, ignores model-io/tool-metrics, and honors absolute config override",
            data.Entries.Count == 4 && data.Entries.Sum(e => e.Total) == 559 && data.Entries.All(e => e.Model == "maas-test")
            && !reader.Read(ProviderId.CodeAgent, Path.Combine(root, "no-codeagent"), now).UsageAvailable
            && DataLocations.Resolve(userHome, root, root, null, null, codeAgentOverride: home).CodeAgentHome == home
            && DataLocations.Resolve(userHome, root, root, null, null, codeAgentOverride: "relative").CodeAgentHome == Path.Combine(userHome, ".cac"));

        // CreditHours & Quotas parsing.
        var hours = CreditHours.Parse(JsonDocument.Parse(HoursJson).RootElement)!;
        var china = TimeSpan.FromHours(8);
        DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 11, day, hour, minute, 0, china);
        var metrics = CodeAgentUsage.Quotas(JsonDocument.Parse(QuotaJson).RootElement, hours);
        check("CodeAgent CreditHours resolves China-time busy/idle periods, transitions, rates, and attaches to daily quotas only",
            hours.At(At(13, 10)) == CreditPeriod.Busy && hours.At(At(13, 12)) == CreditPeriod.Idle && hours.At(At(14, 11)) == CreditPeriod.Idle
            && hours.At(new DateTimeOffset(2026, 11, 13, 3, 0, 0, TimeSpan.Zero)) == CreditPeriod.Busy
            && hours.Rates[CreditPeriod.Busy] == 3 && hours.Rates[CreditPeriod.Idle] == 0.2
            && hours.Next(CreditPeriod.Idle, At(13, 9, 20)) == (At(13, 10), true) && hours.Next(CreditPeriod.Busy, At(13, 19)) == (At(16, 10), false)
            && CreditHours.Parse(JsonDocument.Parse("{}").RootElement) is null
            && metrics.Select(m => m.Label).SequenceEqual(["每月额度", "忙时每日额度", "闲时每日额度", "外部模型 · 每月额度"])
            && metrics[0] is { Kind: MetricKind.Count, Used: 542.03m, Total: 400000m, Period: null }
            && metrics[1] is { Period: CreditPeriod.Busy, Hours: not null, Window: 1440 }
            && metrics[1].ResetAt == new DateTimeOffset(2026, 11, 14, 0, 0, 0, china));

        // Service: unsigned, live decrypted token + hours, expired/401 renewal, failed renewal + 10-min throttle, CLI discovery.
        void Credential(string token, DateTimeOffset expires) => File.WriteAllText(CodeAgentUsage.CredentialFile(home), JsonSerializer.Serialize(new
        { idaasOAuth = new { xAuthToken = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("sealed:" + token)), xAuthExpires = expires.ToUnixTimeMilliseconds(), mtoken = "x" } }));
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.CodeAgent, UsageSource = ProviderId.CodeAgent }] }; settings.Normalize();
        async Task<(ProviderSnapshot Snapshot, Answer Handler, Desktop Desktop)> Refresh(bool renewWorks, params string[] valid)
        {
            var handler = new Answer(valid, QuotaJson);
            var desktop = new Desktop(renewWorks ? () => Credential("renewed-token", now.AddDays(3)) : null);
            using var http = new HttpClient(handler);
            using var service = new UsageService(desktop, new DataLocations("", "", "", "", "") { CodeAgentHome = home }, http, () => now);
            return ((await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.CodeAgent), handler, desktop);
        }

        File.Delete(CodeAgentUsage.CredentialFile(home));
        var (unsigned, h0, d0) = await Refresh(true, "secret-token");
        Credential("secret-token", now.AddDays(2));
        var (live, h1, d1) = await Refresh(true, "secret-token");
        Credential("secret-token", now.AddMinutes(-1));
        var (renewExp, h2, d2) = await Refresh(true, "renewed-token");
        Credential("secret-token", now.AddDays(2));
        var (renew401, h3, d3) = await Refresh(true, "renewed-token");
        Credential("secret-token", now.AddMinutes(-1));
        var (failExp, h4, d4) = await Refresh(false, "renewed-token");
        var throttled = new Desktop(null);
        using (var http = new HttpClient(new Answer(["renewed-token"], QuotaJson)))
        using (var service = new UsageService(throttled, new DataLocations("", "", "", "", "") { CodeAgentHome = home }, http, () => now))
        { await service.RefreshAsync(settings); await service.RefreshAsync(settings); }
        var install = Path.Combine(root, "codeagent-install"); Directory.CreateDirectory(Path.Combine(install, "bin"));
        File.WriteAllText(Path.Combine(install, "codeagent.bat"), ""); File.WriteAllText(Path.Combine(install, "bin", "codeagentcli.exe"), "");
        check("CodeAgent service decrypts token, fetches quota/hours, renews expired or 401 tokens, throttles failed renewals, and finds CLI on PATH",
            h0.Calls == 0 && d0.Renewals == 0 && unsigned.Entries.Count == 4
            && h1.Calls == 1 && h1.HoursCalls == 1 && h1.Tokens.Single() == "secret-token" && live.LiveQuota && live.Metrics.Count == 4
            && d2.Renewals == 1 && h2.Tokens.SequenceEqual(["renewed-token"]) && renewExp.LiveQuota
            && d3.Renewals == 1 && h3.Tokens.SequenceEqual(["secret-token", "renewed-token"]) && renew401.LiveQuota
            && d4.Renewals == 1 && h4.Calls == 0 && failExp.StatusLabel == Loc.T("登录已过期", "Sign-in expired")
            && throttled.Renewals == 1
            && CodeAgentUsage.FindCli(Path.Combine(root, "no-pf"), string.Join(Path.PathSeparator, Path.Combine(root, "else"), install)) == Path.Combine(install, "bin", "codeagentcli.exe")
            && CodeAgentUsage.FindCli(Path.Combine(root, "no-pf"), Path.Combine(root, "else")) is null);
    }

    private const string QuotaJson = """
        {"quotas":[{"type":"CPD_Peak","used_quota":5,"total_quota":20000,"usage_ratio":0.0003,"reset_at":"2026-11-14 00:00:00"},
                   {"type":"CPM","used_quota":542.03,"total_quota":400000,"usage_ratio":0.0013,"reset_at":"2026-12-01 00:00:00"},
                   {"type":"CPD_Valley","used_quota":0,"total_quota":20000,"usage_ratio":0,"reset_at":"2026-11-14 00:00:00"}],
         "external_quotas":[{"type":"CPM","used_quota":542.03,"total_quota":320000.0,"usage_ratio":0.0016,"reset_at":"2026-12-01 00:00:00"}],
         "internal_quotas":[{"type":"CPM","used_quota":0,"total_quota":0,"usage_ratio":0,"reset_at":"2026-12-01 00:00:00"}]}
        """;
    private const string HoursJson = """
        {"busy_period":{"coefficient":"3x","weekday_coeff":[{"min":10,"max":12,"value":3},{"min":15,"max":18,"value":3}],"weekend_coeff":[]},
         "normal_period":{"coefficient":"1x","weekday_coeff":[],"weekend_coeff":[]},
         "idle_period":{"coefficient":"0.2x","weekday_coeff":[{"min":0,"max":8,"value":0.2},{"min":8,"max":10,"value":0.2},{"min":12,"max":15,"value":0.2},{"min":18,"max":22,"value":0.2},{"min":22,"max":24,"value":0.2}],"weekend_coeff":[]}}
        """;

    sealed class Answer(string[] valid, string body) : HttpMessageHandler
    {
        public int Calls, HoursCalls; public readonly List<string> Tokens = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var token = request.Headers.TryGetValues("X-Auth-Token", out var values) ? values.Single() : "";
            bool hours = request.RequestUri!.ToString() == CodeAgentUsage.HoursUrl;
            if (hours) HoursCalls++; else { Calls++; Tokens.Add(token); }
            return Task.FromResult(new HttpResponseMessage(valid.Contains(token) ? HttpStatusCode.OK : HttpStatusCode.Unauthorized) { Content = new StringContent(hours ? HoursJson : body) });
        }
    }
    sealed class Desktop(Action? renew) : IDesktopSources
    {
        public int Renewals;
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
        public string? UnprotectUserData(string base64) { var t = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64)); return t.StartsWith("sealed:") ? t[7..] : null; }
        public Task<bool> RenewCodeAgentAsync(string home, CancellationToken cancellation) { Renewals++; renew?.Invoke(); return Task.FromResult(renew is not null); }
    }
}
