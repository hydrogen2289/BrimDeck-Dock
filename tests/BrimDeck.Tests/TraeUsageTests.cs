using System.Net;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

internal static class TraeUsageTests
{
    private const string GlobalAuthJson = """{"token":"jwt-global-1","expiredAt":"2026-12-05T09:26:01Z","host":"https://growsg-normal.trae.ai","userId":"u-global-1","account":{"scope":"marscode","storeRegion":"SG"}}""";
    private const string CnAuthJson = """{"token":"jwt-cn-1","expiredAt":"2026-12-05T09:29:13Z","host":"https://api.trae.cn","userId":"u-cn-1","account":{"scope":"marscode","storeRegion":"CN"}}""";
    private const string SaasAuthJson = """{"token":"jwt-saas-1","expiredAt":"2026-12-05T09:29:13Z","host":"https://api.trae.cn","userId":"u-saas-1","account":{"scope":"saas"}}""";

    private const string GlobalDollarResponse = """
    {"billing_version":3,"is_dollar_usage_billing":true,"user_entitlement_pack_list":[
      {"display_desc":"Pro plan","entitlement_base_info":{"product_type":1,"end_time":1796083199,"quota":{"basic_usage_limit":20,"bonus_usage_limit":5,"no_bonus_quota":false}},"usage":{"basic_usage_amount":4.25,"bonus_usage_amount":1.5}},
      {"display_desc":"Extra pack","entitlement_base_info":{"product_type":2,"end_time":1797931749,"quota":{"basic_usage_limit":10}},"expire_time":1797931749,"usage":{"basic_usage_amount":2.0}},
      {"display_desc":"On-Demand","entitlement_base_info":{"product_type":7,"quota":{}},"usage":{"pay_go_amount":3.75}},
      {"display_desc":"Promo","entitlement_base_info":{"product_type":3,"quota":{"basic_usage_limit":99}},"usage":{"basic_usage_amount":0}}]}
    """;
    private const string CnCreditsResponse = """
    {"is_credits_billing":true,"is_dollar_usage_billing":false,"total_balance":2094.37,"usage_summary":{"consumed_amount":5.63,"total_amount":2100},"user_entitlement_pack_list":[
      {"display_desc":"免费","entitlement_base_info":{"product_type":0,"end_time":1796054399,"quota":{}},"usage":{}},
      {"display_desc":"新用户福利","group_name":"用户福利","entitlement_base_info":{"product_type":2,"end_time":1797931749,"quota":{"credits_limit":1500}},"expire_time":1797931749,"usage":{}},
      {"display_desc":"每月登录赠送","group_name":"每月登录积分","entitlement_base_info":{"product_type":2,"end_time":1796054399,"quota":{"credits_limit":500}},"usage":{"credits_amount":5.6288}},
      {"display_desc":"签到奖励","group_name":"每日签到","entitlement_base_info":{"product_type":2,"end_time":1797931816,"quota":{"credits_limit":100}},"usage":{}}]}
    """;
    private const string CnSinglePackResponse = """{"is_credits_billing":true,"user_entitlement_pack_list":[{"display_desc":"Pro","entitlement_base_info":{"product_type":1,"end_time":1796054399,"quota":{"credits_limit":4000}},"usage":{"credits_amount":120.5}}]}""";

    public static async Task Run(string root, Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 11, 21, 19, 0, 0, TimeSpan.FromHours(8));
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.FromHours(8));
        static JsonElement Json(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }

        // 1. byteCrypto & SignIn host pinning.
        var encrypted = TraeUsage.EncryptAuth(GlobalAuthJson);
        var tampered = Convert.FromBase64String(encrypted); tampered[^1] ^= 0x55;
        check("TRAE byteCrypto round-trips, rejects tampering, accepts legacy JSON, and pins edition HTTPS hosts",
            TraeUsage.DecryptAuth(encrypted) == GlobalAuthJson && TraeUsage.DecryptAuth(Convert.ToBase64String(tampered)) is null
            && TraeUsage.DecryptAuth(GlobalAuthJson) == GlobalAuthJson
            && TraeUsage.ParseSignIn(GlobalAuthJson, TraeUsage.International) is { Token: "jwt-global-1", Api: "https://growsg-normal.trae.ai", Enterprise: false } gs && !gs.Expired(now)
            && TraeUsage.Api("https://api-sg-central.trae.ai", TraeUsage.International) == "https://api-sg-central.trae.ai"
            && TraeUsage.Api("https://api.trae.cn", TraeUsage.International) == TraeUsage.International.DefaultApi
            && TraeUsage.Api("http://api.trae.ai", TraeUsage.International) == TraeUsage.International.DefaultApi
            && TraeUsage.Api("https://api.trae.cn/extra", TraeUsage.China) == TraeUsage.China.DefaultApi);

        // 2. Quota parsing (international USD, CN multi-pack and single-pack).
        var globalReading = TraeUsage.Parse(Json(GlobalDollarResponse), TraeUsage.International);
        var cnReading = TraeUsage.Parse(Json(CnCreditsResponse), TraeUsage.China);
        var cnSingle = TraeUsage.Parse(Json(CnSinglePackResponse), TraeUsage.China);
        check("TRAE parses international USD (plan/bonus/package/paygo) and CN multi-pack & single-pack credits",
            globalReading.Plan == "Pro" && globalReading.Metrics.Select(m => m.Id).SequenceEqual(["plan", "bonus", "package", "paygo"])
            && globalReading.Metrics[0] is { Total: 20m, Amount: 4.25m, ResetAt: not null } && globalReading.Metrics[3] is { Amount: 3.75m, Unlimited: true }
            && cnReading.Plan == "Free" && cnReading.Metrics.Count == 4 && cnReading.Metrics.Single(m => m.Id == "credits") is { Total: 2100m, Used: 5.63m }
            && cnSingle.Plan == "Pro" && cnSingle.Metrics.Single() is { Id: "credits", Total: 4000m, Used: 120.5m });

        // 3. SQLCipher 4 paged decryption, WAL journal conversion, WAL frame streaming, and HMAC verification.
        var fakeSqlite = new byte[4096 * 2];
        Encoding.ASCII.GetBytes("SQLite format 3\0").CopyTo(fakeSqlite, 0);
        fakeSqlite[16] = 0x10; fakeSqlite[17] = 0x00; fakeSqlite[20] = 80;
        Encoding.UTF8.GetBytes("hello-trae-page-1").CopyTo(fakeSqlite, 100);
        Encoding.UTF8.GetBytes("hello-trae-page-2").CopyTo(fakeSqlite, 4096 + 64);
        var cipherDb = TraeUsage.EncryptBytes(fakeSqlite);
        bool plainOk = TraeUsage.DecryptBytes(cipherDb, null) is { } p && p.SequenceEqual(fakeSqlite);
        var walSqlite = (byte[])fakeSqlite.Clone(); walSqlite[18] = 2; walSqlite[19] = 2;
        var walPlain = TraeUsage.DecryptBytes(TraeUsage.EncryptBytes(walSqlite), null);
        var cipherFile = Path.Combine(root, "trae-cipher", "database.db"); Directory.CreateDirectory(Path.GetDirectoryName(cipherFile)!);
        File.WriteAllBytes(cipherFile, cipherDb);
        bool pagedOk; byte[] version;
        using (var opened = TraeUsage.Database.Open(cipherFile))
        {
            version = opened!.Version;
            var whole = new byte[fakeSqlite.Length]; var across = new byte[200]; var past = new byte[64]; Array.Fill(past, (byte)0xff);
            pagedOk = opened.Length == 4096 * 2 && opened.Read(across, 4000) && across.AsSpan().SequenceEqual(fakeSqlite.AsSpan(4000, 200))
                && opened.Read(whole, 0) && whole.SequenceEqual(fakeSqlite)
                && opened.Read(past, 4096 * 2 - 32) && past.AsSpan(0, 32).SequenceEqual(fakeSqlite.AsSpan(4096 * 2 - 32)) && past.AsSpan(32).IndexOfAnyExcept((byte)0) < 0;
        }
        File.WriteAllBytes(cipherFile, TraeUsage.EncryptBytes(fakeSqlite)); File.SetLastWriteTimeUtc(cipherFile, DateTime.UtcNow.AddMinutes(1));
        bool versionChanged; using (var reopened = TraeUsage.Database.Open(cipherFile)) versionChanged = reopened is not null && !reopened.Version.AsSpan().SequenceEqual(version);
        var newer = (byte[])fakeSqlite.Clone(); Encoding.UTF8.GetBytes("newer-trae-page-2").CopyTo(newer, 4096 + 64);
        var newerCipher = TraeUsage.EncryptBytes(newer); var unfinished = TraeUsage.EncryptBytes(fakeSqlite);
        var walFrames = TraeWal([(1, newerCipher.AsSpan(0, 4096).ToArray(), 0), (2, newerCipher.AsSpan(4096, 4096).ToArray(), 2), (2, unfinished.AsSpan(4096, 4096).ToArray(), 0)]);
        bool walMerged = TraeUsage.DecryptBytes(cipherDb, walFrames) is { } merged && merged.SequenceEqual(newer);
        File.WriteAllBytes(cipherFile, cipherDb); File.WriteAllBytes(cipherFile + "-wal", walFrames);
        bool walFileOk;
        using (var withWal = TraeUsage.Database.Open(cipherFile))
        {
            var whole = new byte[newer.Length];
            bool read = withWal is not null && withWal.Read(whole, 0) && whole.SequenceEqual(newer) && withWal.Unchanged();
            using (var appended = new FileStream(cipherFile + "-wal", FileMode.Append)) appended.Write(new byte[24 + 4096]);
            walFileOk = read && !withWal!.Unchanged();
        }
        File.Delete(cipherFile + "-wal");
        cipherDb[500] ^= 0x01;
        check("TRAE SQLCipher 4 supports paged reads, WAL rollback conversion, committed WAL frames, version/WAL change detection, and HMAC rejection",
            plainOk && walPlain is not null && walPlain[18] == 1 && walPlain[19] == 1
            && pagedOk && versionChanged && walMerged && walFileOk
            && TraeUsage.DecryptBytes(cipherDb, null) is null);

        // 4. Token parsing & UsageService end-to-end.
        var roaming = Path.Combine(root, "trae-roaming");
        var traeDb = Path.Combine(roaming, "Trae", "ModularData", "ai-agent", "database.db");
        var traeCnDb = Path.Combine(roaming, "Trae CN", "ModularData", "ai-agent", "database.db");
        Directory.CreateDirectory(Path.GetDirectoryName(traeDb)!); Directory.CreateDirectory(Path.GetDirectoryName(traeCnDb)!);
        File.WriteAllBytes(traeDb, []); File.WriteAllBytes(traeCnDb, []);
        var tokenDesktop = new Desktop
        {
            Rows =
            [
                ["13", "ses-1", "1795256142", "deepseek-v4.1-flash__dev", "19317", "0", null, "99", "0", null, "0", "0", "16", null, "19416"],
                ["4", "ses-1", "1795253197", "Dola-Seed-2.0-Code__dollar__dev", "18505", "0", null, "51", "0", null, "14136", "0", "31", null, "18556"],
                ["4", "ses-1", "1795253197", "Dola-Seed-2.0-Code__dollar__dev", "18505", "0", null, "51", "0", null, "14136", "0", "31", null, "18556"]
            ]
        };
        var tokenSnap = new ProviderSnapshot(ProviderId.Trae); TraeUsage.ReadTokens(tokenSnap, tokenDesktop, roaming, TraeUsage.International, start, now);
        var unreadable = new ProviderSnapshot(ProviderId.TraeCn); TraeUsage.ReadTokens(unreadable, new Desktop { Rows = null }, roaming, TraeUsage.China, start, now);
        int Col(string field) => TraeUsage.TokenQuery.IndexOf($"model_info.{field}'", StringComparison.Ordinal);
        check("TRAE token reader subtracts cache, strips __dev/__dollar__dev, deduplicates, prioritizes called model_name, and flags unreadable DB",
            tokenSnap.UsageComplete && tokenSnap.Entries.Count == 2
            && tokenSnap.Entries[0] is { Key: "trae:ses-1:4", Model: "Dola-Seed-2.0-Code", Input: 4369, CacheRead: 14136, Output: 51 }
            && tokenSnap.Entries[1] is { Key: "trae:ses-1:13", Model: "deepseek-v4.1-flash", Input: 19317, Output: 99 }
            && Col("model_name") >= 0 && Col("model_name") < Col("config_name") && Col("config_name") < Col("display_model_name")
            && unreadable.UsageAvailable && !unreadable.UsageComplete);

        var requests = new List<(string Url, string? Auth, string Body)>(); bool rejected = false;
        using var http = new HttpClient(new Site(request =>
        {
            var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            requests.Add((request.RequestUri!.ToString(), request.Headers.TryGetValues("Authorization", out var vals) ? vals.FirstOrDefault() : null, body));
            if (rejected) return (HttpStatusCode.Unauthorized, """{"code":401}""");
            return request.RequestUri.Host switch { "growsg-normal.trae.ai" => (HttpStatusCode.OK, GlobalDollarResponse), "api.trae.cn" => (HttpStatusCode.OK, CnCreditsResponse), _ => (HttpStatusCode.NotFound, "{}") };
        }));
        using var service = new UsageService(tokenDesktop, new DataLocations("", "", "", roaming, ""), http, () => now);
        var globalSettings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Trae }] }; globalSettings.Normalize();
        var cnSettings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.TraeCn }] }; cnSettings.Normalize();
        void WriteStorage(string folder, string authJson)
        {
            var path = TraeUsage.StorageFile(Path.Combine(roaming, folder)); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, string> { [TraeUsage.AuthKey] = TraeUsage.EncryptAuth(authJson) }));
        }
        var none = (await service.RefreshAsync(globalSettings)).Single(s => s.Id == ProviderId.Trae);
        bool unsignedZeroNet = none.StatusLabel == Loc.T("未连接", "Not connected") && requests.Count == 0;
        WriteStorage("Trae", GlobalAuthJson); WriteStorage("Trae CN", CnAuthJson);
        var liveGlobal = (await service.RefreshAsync(globalSettings)).Single(s => s.Id == ProviderId.Trae);
        var globalReq = requests.Single(); requests.Clear();
        var liveCn = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        var cnReq = requests.Single(); requests.Clear();
        rejected = true; var refused = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        requests.Clear(); rejected = false; WriteStorage("Trae CN", SaasAuthJson);
        var enterprise = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        check("TRAE service reads Global v1 & CN v2 with Cloud-IDE-JWT, preserves stale on 401, and marks SaaS enterprise unsupported",
            unsignedZeroNet && liveGlobal.LiveQuota && globalReq is { Url: "https://growsg-normal.trae.ai/trae/api/v1/pay/ide_user_ent_usage", Auth: "Cloud-IDE-JWT jwt-global-1" }
            && liveCn.LiveQuota && cnReq is { Url: "https://api.trae.cn/trae/api/v2/pay/ide_user_ent_usage", Auth: "Cloud-IDE-JWT jwt-cn-1" } && cnReq.Body.Contains("\"req_source\":1")
            && refused.StatusLabel == Loc.T("登录已失效", "Sign-in expired") && refused.IsStale && refused.Metrics.Count == 4
            && enterprise.StatusLabel == Loc.T("暂不支持", "Not supported") && requests.Count == 0);

        var moved = Path.Combine(root, "TRAE moved profile");
        var movedDb = Path.Combine(moved, "ModularData", "ai-agent", "database.db");
        Directory.CreateDirectory(Path.GetDirectoryName(movedDb)!);
        File.WriteAllBytes(movedDb, []);
        WriteStorage(moved, CnAuthJson);
        File.SetLastWriteTimeUtc(TraeUsage.StorageFile(Path.Combine(roaming, "Trae CN")), DateTime.UtcNow.AddHours(1));
        tokenDesktop.Active = moved;
        var switched = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        check("TRAE CN uses the running profile for both quota and tokens even over a newer inactive profile",
            switched.LiveQuota && requests.Single().Auth == "Cloud-IDE-JWT jwt-cn-1" && tokenDesktop.LastDatabase == movedDb);
        requests.Clear();
        tokenDesktop.Active = Path.Combine(root, "second profile");
        WriteStorage(tokenDesktop.Active, CnAuthJson);
        rejected = true;
        var denied = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        check("TRAE CN does not show the other profile's cached quota on 401", !denied.LiveQuota && requests.Count == 1);
        tokenDesktop.Active = moved;
        rejected = false;
        requests.Clear();
        File.WriteAllText(TraeUsage.StorageFile(moved), "{}");
        var empty = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        File.WriteAllText(TraeUsage.StorageFile(moved), "{");
        var invalid = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        tokenDesktop.Active = null;
        var restored = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        check("TRAE CN reports missing and invalid sign-ins without borrowing another profile, then redetects on exit",
            !empty.LiveQuota && !invalid.LiveQuota && empty.Status != invalid.Status && requests.Count == 0
            && restored.StatusLabel == Loc.T("暂不支持", "Not supported") && tokenDesktop.LastDatabase == traeCnDb);
        tokenDesktop.Active = Path.Combine(roaming, "Trae CN");
        File.WriteAllText(TraeUsage.StorageFile(tokenDesktop.Active), "{}");
        WriteStorage("TRAE SOLO CN", CnAuthJson);
        var solo = (await service.RefreshAsync(cnSettings)).Single(s => s.Id == ProviderId.TraeCn);
        check("A standard running TRAE CN installation still sees its SOLO CN sign-in", solo.LiveQuota && requests.Count == 1);

        // #538: the sign-in may sit under another provider's key; usertag and device keys are not sign-ins.
        var keys = Path.Combine(root, "TRAE sign-in keys");
        var keysFile = TraeUsage.StorageFile(keys); Directory.CreateDirectory(Path.GetDirectoryName(keysFile)!);
        File.WriteAllText(keysFile, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["iCubeAuthInfo://usertag"] = TraeUsage.EncryptAuth(GlobalAuthJson), ["iCubeAuthInfo://icube-dc:device-1"] = TraeUsage.EncryptAuth(GlobalAuthJson)
        }));
        var onlyOthers = TraeUsage.ReadSignIn([keys], TraeUsage.China, out var othersIssue);
        File.WriteAllText(keysFile, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["iCubeAuthInfo://usertag"] = TraeUsage.EncryptAuth(GlobalAuthJson), ["iCubeAuthInfo://another.provider"] = TraeUsage.EncryptAuth(CnAuthJson)
        }));
        var otherProvider = TraeUsage.ReadSignIn([keys], TraeUsage.China, out _);
        File.WriteAllText(keysFile, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["iCubeAuthInfo://another.provider"] = TraeUsage.EncryptAuth(SaasAuthJson), [TraeUsage.AuthKey] = TraeUsage.EncryptAuth(CnAuthJson)
        }));
        var preferred = TraeUsage.ReadSignIn([keys], TraeUsage.China, out _);
        check("TRAE reads a sign-in under another provider's key, prefers icube.cloudide, and ignores usertag and device keys",
            onlyOthers is null && othersIssue == TraeUsage.SignInIssue.MissingAccount
            && otherProvider is { Token: "jwt-cn-1" } && preferred is { Token: "jwt-cn-1", Enterprise: false });

        // #538: a profile that cannot be opened does not hide that the readable one has no sign-in.
        var locked = Path.Combine(root, "TRAE locked profile");
        var lockedFile = TraeUsage.StorageFile(locked); Directory.CreateDirectory(Path.GetDirectoryName(lockedFile)!);
        File.WriteAllText(lockedFile, "{}");
        File.WriteAllText(keysFile, "{}");
        File.SetLastWriteTimeUtc(keysFile, DateTime.UtcNow.AddHours(1));
        TraeUsage.SignInIssue lockedIssue, lockedFirstIssue, aloneIssue;
        using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            TraeUsage.ReadSignIn([keys, locked], TraeUsage.China, out lockedIssue);
            File.SetLastWriteTimeUtc(keysFile, DateTime.UtcNow.AddHours(-1));
            TraeUsage.ReadSignIn([keys, locked], TraeUsage.China, out lockedFirstIssue);
            TraeUsage.ReadSignIn([locked], TraeUsage.China, out aloneIssue);
        }
        check("TRAE reports a missing sign-in over an unreadable profile in either order, and unreadable only when nothing was read",
            lockedIssue == TraeUsage.SignInIssue.MissingAccount && lockedFirstIssue == TraeUsage.SignInIssue.MissingAccount
            && aloneIssue == TraeUsage.SignInIssue.Unreadable);
    }

    private static byte[] TraeWal((int Page, byte[] Data, int Commit)[] frames)
    {
        static void Put(byte[] bytes, int at, uint value) { bytes[at] = (byte)(value >> 24); bytes[at + 1] = (byte)(value >> 16); bytes[at + 2] = (byte)(value >> 8); bytes[at + 3] = (byte)value; }
        static uint Get(byte[] bytes, int at) => (uint)(bytes[at] << 24 | bytes[at + 1] << 16 | bytes[at + 2] << 8 | bytes[at + 3]);
        static void Sum(byte[] bytes, int at, int length, ref uint s0, ref uint s1) { for (int i = at; i < at + length; i += 8) { s0 = unchecked(s0 + Get(bytes, i) + s1); s1 = unchecked(s1 + Get(bytes, i + 4) + s0); } }
        var wal = new byte[32 + frames.Length * (24 + 4096)];
        Put(wal, 0, 0x377f0683); Put(wal, 4, 3007000); Put(wal, 8, 4096); Put(wal, 16, 0x11111111); Put(wal, 20, 0x22222222);
        uint s0 = 0, s1 = 0; Sum(wal, 0, 24, ref s0, ref s1); Put(wal, 24, s0); Put(wal, 28, s1);
        for (int i = 0; i < frames.Length; i++)
        {
            int at = 32 + i * (24 + 4096);
            Put(wal, at, (uint)frames[i].Page); Put(wal, at + 4, (uint)frames[i].Commit); Put(wal, at + 8, 0x11111111); Put(wal, at + 12, 0x22222222);
            frames[i].Data.CopyTo(wal, at + 24);
            Sum(wal, at, 8, ref s0, ref s1); Sum(wal, at + 24, 4096, ref s0, ref s1); Put(wal, at + 16, s0); Put(wal, at + 20, s1);
        }
        return wal;
    }
    private sealed class Site(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { var (s, b) = answer(request); return Task.FromResult(new HttpResponseMessage(s) { Content = new StringContent(b, Encoding.UTF8, "application/json") }); }
    }
    private sealed class Desktop : IDesktopSources
    {
        public IReadOnlyList<string?[]>? Rows { get; init; } = [];
        public string? ReadCursorToken(string database) => throw new InvalidOperationException("Unexpected credential read");
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new InvalidOperationException("Unexpected service discovery");
        public string? Active, LastDatabase;
        public string? UserDataDirectory(string app) => app == "Trae CN" ? Active : null;
        public IReadOnlyList<string?[]>? QueryTraeDatabase(string database, string sql) { LastDatabase = database; return Rows; }
    }
}
