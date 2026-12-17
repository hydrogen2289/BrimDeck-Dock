using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BrimDeck.Core;

// The signed-in ZCode account: the region ("bigmodel" or "zai"), its Coding Plan API key, the ZCode token used for
// the MCP and Start Plan allowances, the region's access token, and ZCode's device id. Values are held in memory only.
public sealed record ZCodeAccount(string Family, string ApiKey, string Jwt, string AccessToken, string DeviceMid = "");

// ZCode records one row per model request in cli\db\db.sqlite (table model_usage).
// input_tokens includes the cached part: input_tokens + output_tokens equals computed_total_tokens.
public static class ZCodeUsage
{
    private const string Encrypted = "enc:v1:", EncryptedV2 = "enc:v2:";
    // The name ZCode gives its key in the system's credential store.
    private const string KeyService = "ZCode Credential Encryption";
    public static string Database(string home) => Path.Combine(home, "cli", "db", "db.sqlite");

    // The CLI reads the hook configuration first. storage.sessionDbPath moves just the DB,
    // independently of that config file, the account and the desktop's Electron profile.
    internal static string SessionDatabase(string home, string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                using var doc = SharedFile.ReadJson(Path.Combine(home, "cli", "config.json"));
                configured = doc?.RootElement.Get("storage").Get("sessionDbPath").Text();
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        }
        if (configured?.StartsWith("~/", StringComparison.Ordinal) == true && Path.GetDirectoryName(home) is { } profile)
            configured = Path.Combine(profile, configured[2..]);
        return DataLocations.AbsolutePath(configured) ?? Database(home);
    }
    public static string Credentials(string home) => Path.Combine(home, "v2", "credentials.json");

    // ZCode stores each credential encrypted (base64url, AES-256-GCM), in one of two forms; a file can hold both.
    // enc:v1:<iv>.<tag>.<ciphertext>: the key is SHA-256("zcode-credential-fallback:<platform>:<home directory>:<user name>"),
    // or SHA-256(ZCODE_CREDENTIAL_SECRET) when that is set.
    // enc:v2:<source>:<first 24 hex digits of SHA-256(key)>:<iv>.<tag>.<ciphertext> (written by ZCode 3.18.2): for the source "os"
    // the key is 32 random bytes kept as base64url text in the system's credential store, named
    // "<SHA-256 of the credentials file's full path>.ZCode Credential Encryption"; for "env" it is the SHA-256 of
    // ZCODE_CREDENTIAL_SECRET, or of the file ZCODE_CREDENTIAL_SECRET_FILE names, or of credential-secret beside the credentials.
    // systemKey reads the text stored under a name in the system's credential store (null: there is none).
    public static ZCodeAccount? ReadAccount(string home, string? secret = null, Func<string, string?>? systemKey = null)
    {
        var path = Credentials(home);
        if (!File.Exists(path)) return null;
        using var doc = SharedFile.Parse(path);
        var profile = Environment.GetEnvironmentVariable("USERPROFILE") is { Length: > 0 } userProfile ? userProfile : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var managed = secret ?? (Environment.GetEnvironmentVariable("ZCODE_CREDENTIAL_SECRET") is { Length: > 0 } custom ? custom : null);
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(managed ?? $"zcode-credential-fallback:win32:{profile}:{Environment.UserName}"));
        var keys = new Dictionary<string, byte[]?>();
        byte[]? KeyV2(string source)
        {
            if (keys.TryGetValue(source, out var known)) return known;
            byte[]? found = null;
            try
            {
                if (source == "os")
                {
                    var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path)))) + "." + KeyService;
                    if ((systemKey ?? WindowsCredential.Read)(name) is { Length: 43 } text && Base64Url(text) is { Length: 32 } bytes) found = bytes;
                }
                else if (managed is not null) found = SHA256.HashData(Encoding.UTF8.GetBytes(managed));
                else
                {
                    var file = Environment.GetEnvironmentVariable("ZCODE_CREDENTIAL_SECRET_FILE") is { Length: > 0 } named ? named : Path.Combine(Path.GetDirectoryName(path)!, "credential-secret");
                    if (File.Exists(file)) found = SHA256.HashData(File.ReadAllBytes(file));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            return keys[source] = found;
        }
        string Value(string name) => doc.RootElement.Get(name).Text() is { Length: > 0 } text ? Decrypt(text, key, KeyV2) : "";
        // ZCode signs in to one region at a time: signing in to bigmodel clears the zai session and vice versa.
        // Plan keys are stored separately and a key from the previous region can remain, so only the active region's key is used.
        var family = Value("oauth:active_provider").Trim();
        var names = doc.RootElement.EnumerateObject().Select(p => p.Name)
            .Where(n => n.StartsWith("account-provider:coding-plan:account:", StringComparison.Ordinal) && n.EndsWith(":api-key", StringComparison.Ordinal)).ToList();
        string? KeyFor(string region) => names.FirstOrDefault(n => n.Contains($":{region}-individual-coding-plan:", StringComparison.Ordinal));
        if (family is not ("bigmodel" or "zai")) family = KeyFor("bigmodel") is null && KeyFor("zai") is not null ? "zai" : "bigmodel";
        var apiKeyName = KeyFor(family);
        return new(family, apiKeyName is null ? "" : Value(apiKeyName).Trim(), Value("zcodejwttoken").Trim(), Value($"oauth:{family}:access_token").Trim(), DeviceMid(home));
    }

    // The Start Plan balance requires ZCode's device id, which ZCode keeps in v2\telemetry-state.json.
    private static readonly object DeviceMidGate = new();
    private static string _deviceMidPath = "";
    private static SqliteUsageCache.FileStamp? _deviceMidStamp;
    private static string _deviceMidValue = "";

    private static string DeviceMid(string home)
    {
        try
        {
            var path = Path.Combine(home, "v2", "telemetry-state.json");
            var stamp = SqliteUsageCache.ReadFileStamp(path);
            if (stamp is null) return "";
            lock (DeviceMidGate)
                if (_deviceMidPath.Equals(path, StringComparison.OrdinalIgnoreCase) && _deviceMidStamp == stamp)
                    return _deviceMidValue;
            using var doc = SharedFile.Parse(path);
            var id = Guid.TryParse(doc.RootElement.Get("deviceMid").Text(), out var parsed) ? parsed.ToString() : "";
            lock (DeviceMidGate) { _deviceMidPath = path; _deviceMidStamp = stamp; _deviceMidValue = id; }
            return id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return ""; }
    }

    // key opens the enc:v1 form; keyV2 gives the key of an enc:v2 source ("os" or "env"), or null when it is not available.
    // A value in any other encrypted form is refused: its text is never returned as if it were the credential.
    public static string Decrypt(string value, byte[] key, Func<string, byte[]?>? keyV2 = null)
    {
        if (value.StartsWith(EncryptedV2, StringComparison.Ordinal))
        {
            var fields = value[EncryptedV2.Length..].Split(':');
            if (fields.Length != 3 || fields[0] is not ("os" or "env")) throw Unrecognized();
            // The fingerprint tells a key that belongs to these credentials from another one, before anything is decrypted.
            if (keyV2?.Invoke(fields[0]) is not { Length: 32 } stored || Convert.ToHexStringLower(SHA256.HashData(stored))[..24] != fields[1])
                throw new InvalidDataException(Loc.T("未能取得 ZCode 凭据的密钥。", "The key of the ZCode credentials is not available."));
            return Open(fields[2], stored);
        }
        if (value.StartsWith(Encrypted, StringComparison.Ordinal)) return Open(value[Encrypted.Length..], key);
        if (value.StartsWith("enc:", StringComparison.Ordinal)) throw Unrecognized();
        return value;
    }

    private static InvalidDataException Unrecognized() => new(Loc.T("ZCode 凭据格式无法识别。", "The ZCode credential format is not recognized."));

    private static string Open(string text, byte[] key)
    {
        var parts = text.Split('.');
        if (parts.Length != 3) throw Unrecognized();
        byte[] iv = Base64Url(parts[0]), tag = Base64Url(parts[1]), data = Base64Url(parts[2]), plain = new byte[data.Length];
        if (iv.Length != 12 || tag.Length != 16) throw Unrecognized();
        using var aes = new AesGcm(key, tag.Length);
        try { aes.Decrypt(iv, data, tag, plain); }
        catch (CryptographicException) { throw new InvalidDataException(Loc.T("ZCode 凭据无法解密。", "The ZCode credentials cannot be decrypted.")); }
        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] Base64Url(string text)
    {
        text = text.Replace('-', '+').Replace('_', '/');
        try { return Convert.FromBase64String(text + new string('=', (4 - text.Length % 4) % 4)); }
        catch (FormatException) { throw Unrecognized(); }
    }

    // ZCode Start Plan (event allowances): data.plans[] name the plans; data.balances[] hold one allowance per entitlement,
    // usually a one-time token grant for a model that ends with the plan. Only active, unexpired plans are shown.
    public static (List<UsageMetric> Metrics, string Plan) StartPlan(JsonElement root, DateTimeOffset now)
    {
        var metrics = new List<UsageMetric>();
        if (root.Get("code").Number() != 0) return (metrics, "");
        var data = root.Get("data");
        var plans = data.Get("plans").Items()
            .Where(p => p.Get("status").Text().Equals("active", StringComparison.OrdinalIgnoreCase) && (p.Get("ends_at").Date() is not { } end || end > now))
            .ToList();
        var periods = plans.SelectMany(p => p.Get("entitlements").Items())
            .GroupBy(e => e.Get("entitlement_id").Text()).ToDictionary(g => g.Key, g => g.First().Get("period").Text());
        var active = plans.Select(p => p.Get("user_plan_id").Text()).ToHashSet();
        foreach (var balance in data.Get("balances").Items())
        {
            if (!active.Contains(balance.Get("user_plan_id").Text()) || balance.Get("total_units").Number() is not { } total || total <= 0) continue;
            var expires = balance.Get("expires_at").Date() ?? balance.Get("period_end").Date();
            if (expires <= now) continue;
            var used = balance.Get("used_units").Number() ?? total - (balance.Get("remaining_units").Number() ?? total);
            var entitlement = balance.Get("entitlement_id").Text();
            var periodEnd = balance.Get("period_end").Date();
            var type = balance.Get("unit_type").Text();
            metrics.Add(new(MetricKind.Count, balance.Get("show_name").Text() is { Length: > 0 } name ? name : entitlement)
            {
                Id = "start-plan:" + entitlement, Used = (decimal)Math.Clamp(used, 0, total), Total = (decimal)total,
                Unit = type == "token" ? "令牌" : type, ExpiresAt = expires,
                // A recurring allowance resets at the end of its period; a one-time grant only expires.
                ResetAt = periods.GetValueOrDefault(entitlement, "") is { Length: > 0 } period && period != "one_time" && periodEnd < expires ? periodEnd : null
            });
        }
        return (metrics, plans.Select(p => p.Get("name").Text()).FirstOrDefault(n => n.Length > 0) ?? "");
    }

    // ZCode's own MCP allowance: {code:0, data:{next_refresh_at (seconds), total_usage:{used, limit}}}. It resets daily.
    public static UsageMetric? McpMetric(JsonElement root)
    {
        if (root.Get("code").Number() != 0) return null;
        var data = root.Get("data"); var usage = data.Get("total_usage");
        if (usage.Get("limit").Number() is not > 0 || usage.Get("used").Number() is not { } used) return null;
        return new(MetricKind.Count, "ZCode MCP")
        { Id = "zcode-mcp", Used = (decimal)Math.Max(0, used), Total = (decimal)usage.Get("limit").Number()!.Value, Unit = "次", ResetAt = data.Get("next_refresh_at").Date() };
    }

    private sealed record CachedZCode(List<TokenEntry> Entries, DateTimeOffset? NextFuture);

    public static void Read(ProviderSnapshot snapshot, IDesktopSources desktop, string home, DateTimeOffset start, DateTimeOffset now)
        => Read(snapshot, desktop, home, start, now, null);

    internal static void Read(ProviderSnapshot snapshot, IDesktopSources desktop, string home, DateTimeOffset start, DateTimeOffset now, SqliteUsageCache? cache, string? configured = null)
    {
        var database = SessionDatabase(home, configured);
        snapshot.UsageAvailable = File.Exists(database);
        if (!snapshot.UsageAvailable) { snapshot.UsageNote = Loc.T("未找到本机 ZCode 记录。", "No local ZCode records were found."); return; }
        var stamp = cache is not null ? SqliteUsageCache.ReadDbStamp(database) : null;
        var slot = "zcode:tokens:" + database;
        if (cache is not null && stamp is { } s && cache.TryGet(slot, (s, start), out CachedZCode cached)
            && (cached.NextFuture is null || now < cached.NextFuture))
        {
            snapshot.Entries = cached.Entries;
            snapshot.UsageNote = Loc.T($"本机 ZCode {start.LocalDateTime:yyyy-MM-dd} 起 · {cached.Entries.Count} 次模型请求", $"Local ZCode since {start.LocalDateTime:yyyy-MM-dd} · " + Loc.Count(cached.Entries.Count, "model request", "model requests"));
            return;
        }
        var rows = desktop.QueryDatabase(database,
            "SELECT id, model_id, COALESCE(completed_at, started_at), input_tokens, output_tokens, cache_read_input_tokens, cache_creation_input_tokens " +
            "FROM model_usage WHERE status <> 'running' AND started_at >= " + start.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
        if (rows is null) { snapshot.UsageComplete = false; snapshot.UsageNote = Loc.T("ZCode 记录暂时无法读取。", "The ZCode records cannot be read right now."); return; }
        var entries = new List<TokenEntry>();
        DateTimeOffset? nextFuture = null;
        foreach (var e in Parse(rows))
        {
            if (e.Total <= 0) continue;
            if (e.Time > now) { if (nextFuture is null || e.Time < nextFuture) nextFuture = e.Time; continue; }
            if (e.Time >= start) entries.Add(e);
        }
        entries.Sort((a, b) => a.Time.CompareTo(b.Time));
        if (cache is not null && stamp is { } st) cache.Set(ProviderId.ZCode, slot, (st, start), new CachedZCode(entries, nextFuture));
        snapshot.Entries = entries;
        snapshot.UsageNote = Loc.T($"本机 ZCode {start.LocalDateTime:yyyy-MM-dd} 起 · {entries.Count} 次模型请求", $"Local ZCode since {start.LocalDateTime:yyyy-MM-dd} · " + Loc.Count(entries.Count, "model request", "model requests"));
    }

    public static IEnumerable<TokenEntry> Parse(IEnumerable<string?[]> rows)
    {
        foreach (var row in rows)
        {
            if (row.Length < 7 || string.IsNullOrEmpty(row[0]) || !long.TryParse(row[2], out var millis)) continue;
            long Count(int i) => long.TryParse(row[i], out var value) ? Math.Max(0, value) : 0;
            long input = Count(3), read = Math.Min(input, Count(5)), write = Math.Min(input - read, Count(6));
            DateTimeOffset time;
            try { time = DateTimeOffset.FromUnixTimeMilliseconds(millis).ToLocalTime(); }
            catch (ArgumentOutOfRangeException) { continue; }
            yield return new TokenEntry("zcode:" + row[0], time, row[1] ?? "", input - read - write, read, write, 0, Count(4));
        }
    }
}

// The text one generic entry of the Windows Credential Manager holds (UTF-16), or null when there is no such entry.
// Only the entry asked for by its full name is read; nothing is listed or written.
internal static class WindowsCredential
{
    // CREDENTIALW; LastWritten is a FILETIME.
    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type; public IntPtr TargetName, Comment; public uint LastWrittenLow, LastWrittenHigh;
        public uint BlobSize; public IntPtr Blob; public uint Persist, AttributeCount; public IntPtr Attributes, TargetAlias, UserName;
    }
    private const uint Generic = 1;
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);

    public static string? Read(string target)
    {
        if (!OperatingSystem.IsWindows() || !CredReadW(target, Generic, 0, out var pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return credential.Blob == IntPtr.Zero || credential.BlobSize < 2 ? null : Marshal.PtrToStringUni(credential.Blob, (int)credential.BlobSize / 2);
        }
        finally { CredFree(pointer); }
    }
}

// ZCode's own service can take tens of seconds to answer. A refresh waits only while nothing has been read yet;
// otherwise it uses the last good response at once and the new one loads in the background. A failed, slow or
// unrecognised response never replaces the last good one, so an allowance does not disappear between refreshes.
// Only a different account discards it.
public sealed class LatestResponse
{
    private readonly object _sync = new();
    private Task? _pending;
    private string _account = "";
    private JsonElement? _last;
    private Exception? _error;

    // Why the request that finished last gave no result (an unrecognised response is an InvalidDataException); null when it gave
    // one, or when none has finished for this account.
    public Exception? Error { get { lock (_sync) return _error; } }

    public async Task<JsonElement?> GetAsync(string account, Func<CancellationToken, Task<JsonElement>> load, Func<JsonElement, bool> accept, CancellationToken wait)
    {
        Task pending;
        lock (_sync)
        {
            if (_account != account) { _account = account; _last = null; _pending = null; _error = null; }
            if (_pending is null || _pending.IsCompleted) _pending = Load(account, load, accept);
            pending = _pending;
            if (_last is { } kept && !pending.IsCompleted) return kept;
        }
        try { await pending.WaitAsync(wait); }
        catch (OperationCanceledException) { }
        lock (_sync) return _last;
    }

    private async Task Load(string account, Func<CancellationToken, Task<JsonElement>> load, Func<JsonElement, bool> accept)
    {
        JsonElement? result = null; Exception? error = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var root = await load(timeout.Token);
            if (accept(root)) result = root; else error = new InvalidDataException();
        }
        // Every failure is kept here: a caller that took the last result does not wait for this task, so nothing else would see it.
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex; }
        lock (_sync)
        {
            if (account != _account) return;
            if (result is not null) _last = result;
            _error = error;
        }
    }
}
