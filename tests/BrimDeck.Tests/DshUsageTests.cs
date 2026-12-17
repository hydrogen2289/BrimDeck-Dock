using System.Net;
using BrimDeck.Core;

static class DshUsageTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        var home = Path.Combine(root, "dsh-home"); Directory.CreateDirectory(home);
        var locations = DataLocations.Resolve(Path.Combine(root, "home"), root, root, null, null, null, home);
        void Store(string text) => File.WriteAllText(DshUsage.Credentials(home), text);

        bool noCreds = DshUsage.ReadAccount(home) is null;
        Store("""
            version: 1
            refs:
              DEEPSEEK_API_KEY: "sk-fixture-key"
            records:
              deepseek-account-platform/default:
                kind: grant
                payload:
                  version: 1
                  token: fixture+token/A==
                  issuer: https://platform.deepseek.com
            """);
        var fullCreds = DshUsage.ReadAccount(home);
        Store("version: 1\nrecords:\n  'deepseek-account-platform/default':\n    kind: grant\n    payload: { version: 1 }\n  deepseek-account-platform/device:\n    kind: grant\n    payload:\n      id: device\n");
        var flowCreds = DshUsage.ReadAccount(home);
        Store("version: 1\nrecords:\n  deepseek-account-platform/default:\n    kind: grant\n    payload:\n      version: 1\n      token: dev-token\n      issuer: http://localhost:8080\n");
        var foreignCreds = DshUsage.ReadAccount(home);
        var summary = DshUsage.Summary(System.Text.Json.JsonDocument.Parse("""
            {"code":0,"msg":"","data":{"biz_code":0,"biz_msg":"","biz_data":{"normal_wallets":[{"currency":"CNY","balance":"39.7834282000000000"}],"bonus_wallets":[{"currency":"CNY","balance":"5.9919260000000000"}],"total_costs":[{"currency":"CNY","amount":"70.7431410000000000"}]}}}
            """).RootElement);
        check("DSH resolves DSH_HOME, parses .credentials.yaml (filtering foreign issuers/flow mappings), and sums Summary wallets",
            locations.DshHome == home && noCreds && fullCreds == new DshAccount("fixture+token/A==", "sk-fixture-key")
            && flowCreds == new DshAccount("", "") && foreignCreds == new DshAccount("", "")
            && summary is [{ Amount: 45.77m, Currency: "CNY" }, { Amount: 5.99m }, { Kind: MetricKind.Spend, Amount: 70.74m }]
            && DshUsage.Summary(System.Text.Json.JsonDocument.Parse("""{"code":0,"data":{"biz_code":1,"biz_data":null}}""").RootElement) is null);

        await Sessions(root, check);

        using var handler = new Handler(); using var http = new HttpClient(handler);
        var now = DateTimeOffset.Parse("2026-10-05T12:00:00+08:00");
        using var service = new UsageService(new NoDesktop(), locations, http, () => now);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Dsh }] }; settings.Normalize();
        async Task<ProviderSnapshot> Refresh() => (await service.RefreshAsync(settings)).Single(s => s.Id == ProviderId.Dsh);

        Store("version: 1\nrecords:\n  deepseek-account-platform/default:\n    kind: grant\n    payload:\n      version: 1\n      token: fixture-token\n      issuer: https://platform.deepseek.com\n");
        handler.Respond = _ => Reply("""{"code":0,"data":{"biz_code":0,"biz_data":{"normal_wallets":[{"currency":"USD","balance":"2.5"}],"bonus_wallets":[]}}}""");
        var account = await Refresh();
        var acctCall = handler.Calls.Last();
        handler.Respond = _ => Reply("""{"code":40003,"msg":"unauthorized"}""");
        var code40003 = await Refresh();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") };
        var http401 = await Refresh();
        Store("version: 1\nrefs:\n  DEEPSEEK_API_KEY: sk-fixture-key\n");
        handler.Respond = _ => Reply("""{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"45.77","granted_balance":"5.99","topped_up_balance":"39.78"}]}""");
        var keySnap = await Refresh();
        var keyCall = handler.Calls.Last();
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":{"message":"Authentication Fails"}}""") };
        var badKey = await Refresh();
        File.Delete(DshUsage.Credentials(home));
        var noAccount = await Refresh();
        check("DSH service authenticates with platform token or API key fallback and reports expired/invalid/disconnected states",
            account.LiveQuota && account.Metrics[0] is { Currency: "USD", Amount: 2.5m }
            && acctCall == ("https://platform.deepseek.com/api/v0/users/get_user_summary", "fixture-token", null)
            && code40003 is { LiveQuota: false, StatusLabel: "登录已失效" } && http401 is { LiveQuota: false, StatusLabel: "登录已失效" }
            && keySnap.LiveQuota && keySnap.Metrics[0].Amount == 45.77m && keyCall == ("https://api.deepseek.com/user/balance", null, "Bearer sk-fixture-key")
            && badKey is { LiveQuota: false, StatusLabel: "密钥无效" } && noAccount.StatusLabel == "未连接");
    }

    private static async Task Sessions(string root, Action<string, bool> check)
    {
        var home = Path.Combine(root, "dsh-sessions");
        var start = new DateTimeOffset(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Local));
        long At(int hours) => start.AddHours(hours).ToUnixTimeMilliseconds();
        static string Message(string id, long time, int input, int output, int read = 0) =>
            $$$"""{"type":"assistant/message","seq":7,"time":{{{time}}},"data":{"turn":1,"step":1,"message":{"role":"assistant","id":"{{{id}}}","source":{"kind":"model","provider":"deepseek-account","model":"deepseek-flash"}},"usage":{"inputTokens":{{{input}}},"outputTokens":{{{output}}},"cacheReadTokens":{{{read}}},"cacheWriteTokens":0,"totalTokens":{{{input + output + read}}}},"stream":[]}}""";
        const string header = """{"type":"session","version":4,"id":"session-a","createdAt":1,"isSeeded":false,"delegationDepth":0}""";
        static byte[] Frame(params string[] lines) { using var c = new ZstdSharp.Compressor(); return c.Wrap(System.Text.Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")))).ToArray(); }

        var session = Path.Combine(DshSessions.Folder(home), "--C-work--", "session-a"); Directory.CreateDirectory(session);
        var log = Path.Combine(session, "session.v4.jsonl.zstd");
        var second = Frame(Message("m2", At(2), 10, 1));
        File.WriteAllBytes(log, [.. Frame(header, Message("m1", At(1), 5000, 200, 20000)), .. second[..(second.Length - 5)]]);
        File.WriteAllBytes(Path.Combine(session, "session.jsonl.zstd"), Frame(Message("old", At(1), 99, 99)));
        var fork = Path.Combine(DshSessions.Folder(home), "--C-work--", "session-b"); Directory.CreateDirectory(fork);
        File.WriteAllText(Path.Combine(fork, "session.v4.jsonl"), header + "\n" + Message("m1", At(1), 5000, 200, 20000) + "\n" + Message("m3", At(3), 7, 3) + "\n");
        var reader = new DshSessions();
        var s1 = new ProviderSnapshot(ProviderId.Dsh); reader.Read(s1, home, start, start.AddDays(1));
        File.WriteAllBytes(log, [.. Frame(header, Message("m1", At(1), 5000, 200, 20000)), .. second, .. Frame(Message("m4", At(4), 1, 1))]);
        var s2 = new ProviderSnapshot(ProviderId.Dsh); reader.Read(s2, home, start, start.AddDays(1));
        File.WriteAllBytes(log, [1, 2, 3, 4, 5, 6, 7, 8]);
        var s3 = new ProviderSnapshot(ProviderId.Dsh); reader.Read(s3, home, start, start.AddDays(1));
        check("DSH zstd sessions deduplicate forks/old generations, handle partial & appended frames, and flag corrupt files",
            s1.UsageComplete && s1.Entries.Select(e => e.Key).SequenceEqual(["dsh:m1", "dsh:m3"]) && s1.Entries[0] is { Input: 5000, CacheRead: 20000, Output: 200 }
            && s2.Entries.Select(e => e.Key).SequenceEqual(["dsh:m1", "dsh:m2", "dsh:m3", "dsh:m4"])
            && !s3.UsageComplete && s3.Entries.Select(e => e.Key).SequenceEqual(["dsh:m1", "dsh:m3"]));

        // Binary-search batch skip before start date & earlier start reread.
        var longHome = Path.Combine(root, "dsh-long");
        var longSession = Path.Combine(DshSessions.Folder(longHome), "--C-work--", "session-c"); Directory.CreateDirectory(longSession);
        long Day(int days) => start.AddDays(days).ToUnixTimeMilliseconds();
        File.WriteAllBytes(Path.Combine(longSession, "session.v4.jsonl.zstd"),
            [.. Frame(header), .. Frame($$$"""{"type":"assistant/message","time":{{{Day(-40)}}},"usage":"""), .. Frame(Message("early", Day(-35), 1, 1)), .. Frame(Message("before", Day(-1), 2, 2)), .. Frame(Message("inside", Day(1), 3, 3))]);
        var longReader = new DshSessions();
        var l1 = new ProviderSnapshot(ProviderId.Dsh); longReader.Read(l1, longHome, start, start.AddDays(2));
        var l2 = new ProviderSnapshot(ProviderId.Dsh); longReader.Read(l2, longHome, start.AddDays(-36), start.AddDays(2));
        check("DSH skips pre-start zstd batches on first read and reads them when start date moves earlier",
            l1.UsageComplete && l1.Entries.Select(e => e.Key).SequenceEqual(["dsh:inside"])
            && l2.Entries.Select(e => e.Key).SequenceEqual(["dsh:early", "dsh:before", "dsh:inside"]));

        // Oversized-line regressions (non-usage quiet, usage incomplete, split-write, "usage" across boundary, long first-line batch).
        var bigHome = Path.Combine(root, "dsh-long-lines"); var bigSession = Path.Combine(DshSessions.Folder(bigHome), "--C-work--", "session-d"); Directory.CreateDirectory(bigSession);
        var bigLog = Path.Combine(bigSession, "session.v4.jsonl");
        string tool = $$$"""{"type":"tool/result","time":{{{At(1)}}},"data":"{{{new string('x', 5000)}}}"}""";
        string hugeUsage = Message("huge", At(2), 1, 1).Replace("\"stream\":[]", "\"stream\":[\"" + new string('y', 5000) + "\"]", StringComparison.Ordinal);
        File.WriteAllText(bigLog, header + "\n" + Message("a", At(1), 1, 1) + "\n" + tool + "\n" + Message("b", At(2), 2, 2) + "\n");
        var limited = new DshSessions(maxLine: 1024);
        var b1 = new ProviderSnapshot(ProviderId.Dsh); limited.Read(b1, bigHome, start, start.AddDays(1));
        File.AppendAllText(bigLog, hugeUsage[..3000]);
        var bHalf = new ProviderSnapshot(ProviderId.Dsh); limited.Read(bHalf, bigHome, start, start.AddDays(1));
        File.AppendAllText(bigLog, hugeUsage[3000..] + "\n" + Message("c", At(3), 3, 3) + "\n");
        var b2 = new ProviderSnapshot(ProviderId.Dsh); limited.Read(b2, bigHome, start, start.AddDays(1));

        var splitHome = Path.Combine(root, "dsh-split-usage"); var splitSession = Path.Combine(DshSessions.Folder(splitHome), "--C-work--", "session-f"); Directory.CreateDirectory(splitSession);
        string splitHead = "{\"type\":\"assistant/message\",\"data\":\"";
        string split = splitHead + new string('z', 1024 - 3 - splitHead.Length - 2) + "\",\"usage\":{\"totalTokens\":1}}";
        File.WriteAllText(Path.Combine(splitSession, "session.v4.jsonl"), split + "\n" + Message("e", At(5), 5, 5) + "\n");
        var sp = new ProviderSnapshot(ProviderId.Dsh); new DshSessions(maxLine: 1024).Read(sp, splitHome, start, start.AddDays(1));

        var firstHome = Path.Combine(root, "dsh-long-first"); var firstSession = Path.Combine(DshSessions.Folder(firstHome), "--C-work--", "session-g"); Directory.CreateDirectory(firstSession);
        File.WriteAllBytes(Path.Combine(firstSession, "session.v4.jsonl.zstd"),
            [.. Frame(header), .. Frame(Message("before", Day(-1), 2, 2)), .. Frame(tool, Message("x1", At(1), 1, 1)), .. Frame(tool, Message("x2", At(2), 1, 1))]);
        var fl = new ProviderSnapshot(ProviderId.Dsh); new DshSessions(maxLine: 1024).Read(fl, firstHome, start, start.AddDays(1));
        var missing = new ProviderSnapshot(ProviderId.Dsh); new DshSessions().Read(missing, Path.Combine(root, "dsh-missing"), start, start.AddDays(1));
        check("DSH oversized lines drop non-usage quietly, flag split/partial usage lines, don't break batch search, and mark missing unavailable",
            b1.UsageComplete && b1.Entries.Select(e => e.Key).SequenceEqual(["dsh:a", "dsh:b"]) && bHalf.UsageComplete
            && !b2.UsageComplete && b2.Entries.Select(e => e.Key).SequenceEqual(["dsh:a", "dsh:b", "dsh:c"])
            && !sp.UsageComplete && sp.Entries.Select(e => e.Key).SequenceEqual(["dsh:e"])
            && fl.UsageComplete && fl.Entries.Select(e => e.Key).SequenceEqual(["dsh:x1", "dsh:x2"])
            && !missing.UsageAvailable);
        await Task.CompletedTask;
    }

    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    private sealed class NoDesktop : IDesktopSources
    {
        public string? ReadCursorToken(string database) => null;
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<LocalEndpoint>>([]);
    }
    private sealed class Handler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Reply("{}");
        public List<(string Uri, string? Token, string? Authorization)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host is not ("platform.deepseek.com" or "api.deepseek.com")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") });
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
            lock (Calls) Calls.Add((request.RequestUri.AbsoluteUri, Header("x-dsh-auth-token"), Header("Authorization")));
            return Task.FromResult(Respond(request));
        }
    }
}
