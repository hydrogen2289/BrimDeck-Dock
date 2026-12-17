using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Jint;

namespace BrimDeck.Core;

public interface IProviderSecrets
{
    string Read(Guid instanceId);
    void Write(Guid instanceId, string secret);
    void Delete(Guid instanceId);
}

// 和风 API Key 与其它提供方密钥共用 DPAPI 存储：固定的 Guid 区别于每个配置行的随机实例 ID。
// 密钥不随 settings.json 或配置档案流转；「是否已配置」也由这里回答（HasKey），设置里不再另存一份布尔值。
public static class WeatherSecrets
{
    public static readonly Guid KeyId = new("6f1c9b0e-8a2d-4f57-b3a6-0d5e4a71cf92");
    private static IProviderSecrets? _store;
    // 密钥是 DPAPI 密文，每次读都要解密；「有没有 Key」会被反复问到（每个取数域一次、每次保存设置一次），
    // 这里缓存一次结果，Write 时立即作废，因此设置页里改动永远是最新的。
    private static bool? _present;
    public static void Use(IProviderSecrets store) { _store = store; _present = null; }
    public static string Key => _store?.Read(KeyId) ?? "";
    public static bool HasKey
    {
        get
        {
            if (_present is { } known) return known;
            bool present;
            // 读不出来（文件损坏、DPAPI 换了账户）时不缓存，交给调用方按「不知道」处理。
            try { present = Key.Length > 0; } catch { return false; }
            _present = present;
            return present;
        }
    }
    public static void Write(string key) { _store?.Write(KeyId, key.Trim()); _present = null; }
}

public sealed record ProviderTestResult(ProviderSnapshot Snapshot, double Seconds, IReadOnlyList<string> Logs);

// secrets gives the sign-ins kept for all rows, which the Volcengine Ark and BytePlus ModelArk rows also read with.
internal sealed class ScriptSession(HttpClient http, AppEntry entry, string secret, DateTimeOffset now, CancellationToken cancellation, string? memory = null, IProviderSecrets? secrets = null, Func<DateTimeOffset>? clock = null)
{
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly ConcurrentQueue<int> _statuses = new();
    private readonly SemaphoreSlim _requests = new(4);
    private int _requestCount;
    public (DateTimeOffset Read, DateTimeOffset Until)? RetryAt { get; private set; }
    public IReadOnlyList<string> Logs => _logs.ToArray();
    public int? FailureStatus => _statuses.FirstOrDefault(code => code >= 400) is > 0 and var value ? value : null;
    // Whether a request was answered with success: a failure after that lies in what the answer says, not in reaching the service.
    public bool Answered => _statuses.Any(code => code is >= 200 and < 300);
    public string Redact(string text)
    {
        var hidden = Loc.T("[密钥已隐藏]", "[key hidden]");
        if (secret.Length > 0)
        {
            text = text.Replace(secret, hidden, StringComparison.Ordinal).Replace(Uri.EscapeDataString(secret), hidden, StringComparison.Ordinal);
            if (ProviderCatalog.NeedsAkSk(entry.QuotaSource) && VolcengineArkUsage.ParseStaticSecret(secret) is { } creds)
            {
                text = text.Replace(creds.AccessKeyId, hidden, StringComparison.Ordinal).Replace(Uri.EscapeDataString(creds.AccessKeyId), hidden, StringComparison.Ordinal)
                    .Replace(creds.SecretAccessKey, hidden, StringComparison.Ordinal).Replace(Uri.EscapeDataString(creds.SecretAccessKey), hidden, StringComparison.Ordinal);
            }
        }
        return text.Length > 500 ? text[..500] : text;
    }
    public async Task<ProviderResult> RunAsync()
    {
        if (entry.QuotaSource == ProviderId.KimiApi) return await RunKimiAsync();
        if (entry.QuotaSource == ProviderId.KimiPlatform) return await RunKimiPlatformAsync();
        if (entry.QuotaSource == ProviderId.OpenCodeGo) return await RunOpenCodeGoAsync();
        if (entry.QuotaSource == ProviderId.CommandCodeApi) return await RunCommandCodeAsync();
        if (entry.QuotaSource is ProviderId.MiMoApi or ProviderId.MiMoTokenPlan) return await RunMiMoAsync();
        if (ProviderCatalog.NeedsAkSk(entry.QuotaSource)) return await RunVolcengineArkAsync();
        using var engine = new Engine(options =>
        {
            options.ExperimentalFeatures = ExperimentalFeature.TaskInterop;
            options.LimitMemory(32 * 1024 * 1024).MaxStatements(2_000_000).LimitRecursion(200)
                .TimeoutInterval(TimeSpan.FromSeconds(10)).CancellationToken(cancellation);
            options.Constraints.PromiseTimeout = TimeSpan.FromSeconds(10);
            options.Interop.AllowGetType = false; options.Interop.AllowSystemReflection = false; options.Interop.AllowWrite = false;
            options.Host.StringCompilationAllowed = false;
        });
        engine.SetValue("__request", new Func<string, string, Task<string>>(SendAsync));
        engine.SetValue("__log", new Action<string>(value => { if (_logs.Count < 30) _logs.Enqueue(Redact(value)); }));
        // Only primitives and native JS objects cross the boundary, never HTTP responses or other CLR objects.
        using var remembered = memory is null ? null : JsonDocument.Parse(memory);
        var context = JsonSerializer.Serialize(new { site = entry.Site, secrets = new { key = secret }, now = now.ToString("O"), language = Loc.Language, memory = remembered?.RootElement });
        var script = entry.QuotaSource == ProviderId.Custom ? entry.Script : ProviderScripts.For(entry.QuotaSource);
        if (string.IsNullOrWhiteSpace(script)) throw new InvalidDataException(Loc.T("请填写 fetchUsage(ctx) 函数。", "Write a fetchUsage(ctx) function."));
        if (script.Length > 128_000) throw new InvalidDataException(Loc.T("脚本最多为 128,000 个字符。", "A script can have at most 128,000 characters."));
        var missingFunction = Loc.T("脚本必须定义 fetchUsage(ctx)。", "The script must define fetchUsage(ctx).");
        var source = $$$"""
            (async function(send, logger) {
              delete globalThis.__request; delete globalThis.__log;
              const ctx = {{{context}}};
              async function request(method, url, options) {
                const response = JSON.parse(await send(method, JSON.stringify({url, options: options || {}})));
                if (response.error) throw new Error(response.error);
                return {status: response.status, headers: response.headers,
                  text: () => response.body, json: () => JSON.parse(response.body)};
              }
              ctx.http = Object.freeze({get: (url, options) => request("GET", url, options), post: (url, options) => request("POST", url, options)});
              ctx.log = text => logger(String(text));
              Object.freeze(ctx.secrets); Object.freeze(ctx);
              const fetcher = (function() {
                {{{script}}}
                if (typeof fetchUsage !== "function") throw new Error("{{{missingFunction}}}");
                return fetchUsage;
              })();
              return JSON.stringify(await fetcher(ctx));
            })(__request, __log)
            """;
        var result = await engine.EvaluateAsync(source, cancellationToken: cancellation);
        if (!result.IsString()) throw new InvalidDataException(Loc.T("fetchUsage 必须返回数组，每一项是一条配额。", "fetchUsage must return an array in which each item is one quota."));
        var json = result.AsString();
        if (json.Length > 1_000_000) throw new InvalidDataException(Loc.T("返回内容超过 1 MB。", "The returned content exceeds 1 MB."));
        using var doc = JsonDocument.Parse(json);
        var parsed = MetricParser.Parse(doc.RootElement);
        var next = doc.RootElement.Get("memory") is { ValueKind: JsonValueKind.Object } kept ? kept.GetRawText() : null;
        if (next?.Length > 16_000) { parsed.Warnings.Add(Loc.T("memory 超过 16 KB，未保留。", "memory exceeds 16 KB and was not kept.")); next = null; }
        return parsed with { Plan = Redact(parsed.Plan), Details = parsed.Details.ToDictionary(p => Redact(p.Key), p => Redact(p.Value)),
            Metrics = parsed.Metrics.Select(m => m with { Label = Redact(m.Label), Currency = Redact(m.Currency), Unit = Redact(m.Unit), Id = Redact(m.Id),
                Value = Redact(m.Value), Suffix = Redact(m.Suffix), Note = Redact(m.Note), ResetText = Redact(m.ResetText) }).ToList(),
            Warnings = parsed.Warnings.Select(Redact).ToList(), Memory = next };
    }

    private async Task<string> SendAsync(string method, string argument)
    {
        if (Interlocked.Increment(ref _requestCount) > 16) return Error(Loc.T("一次刷新最多请求 16 次。", "A refresh can make at most 16 requests."));
        try
        {
            await _requests.WaitAsync(cancellation);
            try
            {
                using var input = JsonDocument.Parse(argument);
                var root = input.RootElement; var options = root.Get("options");
                var uri = ProviderCatalog.ValidateUrl(root.Get("url").Text(), entry.AllowHttp);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(options.Get("timeout").Number() ?? 8000, 100, 10000)));
                using var request = new HttpRequestMessage(method == "POST" ? HttpMethod.Post : HttpMethod.Get, uri);
                if (method == "POST" && options.Get("body").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    var body = options.Get("body");
                    var text = body.ValueKind == JsonValueKind.String ? body.GetString()! : body.GetRawText();
                    if (Encoding.UTF8.GetByteCount(text) > 1_000_000) return Error(Loc.T("请求正文超过 1 MB。", "The request body exceeds 1 MB."));
                    request.Content = new StringContent(text, Encoding.UTF8, body.ValueKind == JsonValueKind.String ? "text/plain" : "application/json");
                }
                if (options.Get("headers").ValueKind == JsonValueKind.Object)
                    foreach (var header in options.Get("headers").EnumerateObject())
                    {
                        if (header.Value.ValueKind != JsonValueKind.String || header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) return Error(Loc.T("请求头无效。", "A request header is not valid."));
                        var value = header.Value.GetString()!;
                        if (value.Contains('\r') || value.Contains('\n')) return Error(Loc.T("请求头不能包含换行。", "Request headers cannot contain line breaks."));
                        if (!request.Headers.TryAddWithoutValidation(header.Name, value) && request.Content is not null)
                        { request.Content.Headers.Remove(header.Name); request.Content.Headers.TryAddWithoutValidation(header.Name, value); }
                    }
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                _statuses.Enqueue((int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    // A date is the site's own time, so it is measured against the Date the site sent with it: a local clock that
                    // differs from the site's does not make the wait longer or shorter. As in RateLimitBackoff, a wait longer than
                    // MaxPlausibleRetryAfter is taken for a mistake (a date far in the future) and the usual minute is waited instead.
                    var readAt = clock?.Invoke() ?? now;
                    var retry = response.Headers.RetryAfter;
                    var wait = retry?.Delta ?? (retry?.Date is { } until ? until - (response.Headers.Date ?? readAt) : null);
                    if (wait is not { } told || told > RateLimitBackoff.MaxPlausibleRetryAfter) wait = TimeSpan.FromSeconds(60);
                    RetryAt = (readAt, readAt + (wait < TimeSpan.Zero ? TimeSpan.Zero : wait.Value));
                }
                if ((int)response.StatusCode is >= 300 and < 400)
                    return Error(response.Headers.Location is { IsAbsoluteUri: true } moved
                        ? Loc.T($"地址跳转到了 {moved.GetLeftPart(UriPartial.Authority)}，请填写这个地址。", $"The address redirects to {moved.GetLeftPart(UriPartial.Authority)}. Enter that address instead.")
                        : Loc.T("站点发生重定向，请填写最终站点地址。", "The site redirects. Enter the final site address."));
                // A picked response is reduced here, so the script only ever holds the requested fields.
                var pick = options.Get("pick");
                int limit = pick.ValueKind == JsonValueKind.Object ? 8_000_000 : 1_000_000;
                if (response.Content.Headers.ContentLength > limit) return Error(Loc.T($"响应超过 {limit / 1_000_000} MB。", $"The response exceeds {limit / 1_000_000} MB."));
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var buffer = new MemoryStream(); var bytes = new byte[8192];
                int length;
                while ((length = await stream.ReadAsync(bytes, timeout.Token)) > 0)
                {
                    if (buffer.Length + length > limit) return Error(Loc.T($"响应超过 {limit / 1_000_000} MB。", $"The response exceeds {limit / 1_000_000} MB."));
                    buffer.Write(bytes, 0, length);
                }
                var headers = response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(", ", h.Value));
                var content = pick.ValueKind == JsonValueKind.Object ? Pick(buffer.ToArray(), pick) : Encoding.UTF8.GetString(buffer.ToArray());
                return JsonSerializer.Serialize(new { status = (int)response.StatusCode, headers, body = content });
            }
            finally { _requests.Release(); }
        }
        catch (OperationCanceledException) { return Error(Loc.T("读取超时或已取消。", "Reading timed out or was canceled.")); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException)
        { return Error(ex is InvalidDataException ? ex.Message : ex is HttpRequestException ? Loc.T("无法连接到站点。", "Cannot connect to the site.")
            : Loc.T("无法读取接口，请检查地址、网络和凭据。", "The API cannot be read. Check the address, the network and the credentials.")); }
    }
    // A Kimi Code API key (sk-kimi-…) reads the same GET {base}/usages and {base}/me as the Kimi Code sign-in, and the replies
    // are read by KimiUsage as for that source. kimi.com is asked first; a key it rejects is tried on kimi.ai. The region
    // shown follows /me, otherwise the service that answered; extra usage without a currency takes the region's.
    private async Task<ProviderResult> RunKimiAsync()
    {
        string t(string zh, string en) => Loc.T(zh, en);
        async Task<(int Status, string Body)> Get(string url)
        {
            var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret, ["Accept"] = "application/json" };
            using var reply = JsonDocument.Parse(await SendAsync("GET", JsonSerializer.Serialize(new { url, options = new { headers } })));
            if (reply.RootElement.Get("error").Text() is { Length: > 0 } error) throw new InvalidDataException(error);
            return ((int)(reply.RootElement.Get("status").Number() ?? 0), reply.RootElement.Get("body").Text());
        }
        static JsonElement Json(string body) { try { using var doc = JsonDocument.Parse(body); return doc.RootElement.Clone(); } catch (JsonException) { return default; } }
        var baseUrl = KimiUsage.DefaultBaseUrl;
        var usages = await Get(baseUrl + "/usages");
        if (usages.Status == 401)
        {
            baseUrl = KimiUsage.GlobalBaseUrl;
            usages = await Get(baseUrl + "/usages");
            // Only the second answer describes the key; the first is just the other region's.
            if (usages.Status != 401) _statuses.Clear();
        }
        if (usages.Status == 401) throw new InvalidDataException(t("Kimi Code 拒绝了这个 API 密钥，请确认它是在 Kimi Code 控制台创建的密钥（sk-kimi-…），且未被删除。",
            "Kimi Code rejected this API key. Check that it was created in the Kimi Code console (sk-kimi-…) and has not been deleted."));
        if (usages.Status != 200) throw new HttpRequestException("HTTP " + usages.Status);
        var root = Json(usages.Body);
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException(t("Kimi Code 返回的额度无法识别。", "The quota Kimi Code returned is not recognized."));
        // The membership only adds the plan name and region; the quota still shows without it.
        JsonElement me = default;
        try { if (await Get(baseUrl + "/me") is { Status: 200 } reply) me = Json(reply.Body); }
        catch (InvalidDataException) { }
        bool global = KimiUsage.GlobalRegion(me) ?? baseUrl == KimiUsage.GlobalBaseUrl;
        var metrics = KimiUsage.Usages(root, global ? "USD" : "CNY");
        if (metrics.Count == 0) throw new InvalidDataException(t("这个密钥所属的账户没有 Kimi Code 会员套餐额度。", "The account of this key has no Kimi Code plan quota."));
        return new(metrics, KimiUsage.Plan(me), "plan", [], []) { Source = KimiUsage.Source(ProviderCatalog.Name(ProviderId.KimiApi), global) };
    }
    // A Kimi Open Platform key reads the account balance (KimiUsage.PlatformBalance). api.moonshot.cn is asked first; a key it
    // rejects is tried on api.moonshot.ai. The currency follows the host that answered. The key is sent only to these two hosts.
    private async Task<ProviderResult> RunKimiPlatformAsync()
    {
        string t(string zh, string en) => Loc.T(zh, en);
        async Task<(int Status, string Body)> Get(string host)
        {
            var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret, ["Accept"] = "application/json" };
            using var reply = JsonDocument.Parse(await SendAsync("GET", JsonSerializer.Serialize(new { url = host + "/v1/users/me/balance", options = new { headers } })));
            if (reply.RootElement.Get("error").Text() is { Length: > 0 } error) throw new InvalidDataException(error);
            return ((int)(reply.RootElement.Get("status").Number() ?? 0), reply.RootElement.Get("body").Text());
        }
        bool global = false;
        var balance = await Get(KimiUsage.PlatformChina);
        if (balance.Status == 401)
        {
            global = true;
            balance = await Get(KimiUsage.PlatformGlobal);
            // Only the second answer describes the key; the first is just the other region's.
            if (balance.Status != 401) _statuses.Clear();
        }
        if (balance.Status == 401) throw new InvalidDataException(t("Kimi 开放平台拒绝了这个 API 密钥，请确认它是在 Kimi 开放平台（platform.kimi.com 或 platform.kimi.ai）创建的密钥，且未被删除。Kimi Code 控制台的密钥（sk-kimi-…）请选择 Kimi Code API。",
            "The Kimi Open Platform rejected this API key. Check that it was created on the Kimi Open Platform (platform.kimi.com or platform.kimi.ai) and has not been deleted. For a Kimi Code console key (sk-kimi-…), choose Kimi Code API."));
        if (balance.Status != 200) throw new HttpRequestException("HTTP " + balance.Status);
        List<UsageMetric> metrics; bool available;
        try { using var doc = JsonDocument.Parse(balance.Body); metrics = KimiUsage.PlatformBalance(doc.RootElement, global ? "USD" : "CNY", out available); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        { throw new InvalidDataException(t("Kimi 开放平台返回的余额无法识别。", "The balance the Kimi Open Platform returned is not recognized.")); }
        List<string> warnings = available ? [] : [t("余额不足，Kimi 开放平台暂时无法调用。", "The balance is insufficient, so the Kimi Open Platform cannot be called for now.")];
        return new(metrics, "", "account", [], warnings) { Source = KimiUsage.Source(ProviderCatalog.Name(ProviderId.KimiPlatform), global) };
    }
    // An OpenCode Console API key (oc_sk_…) reads the same Go allowance as OpenCode's own sign-in, read by OpenCodeUsage. A key
    // belongs to one workspace, so none is named. opencode.ai sits behind Cloudflare, which refuses requests without a user agent
    // it accepts; its refusals are told apart from OpenCode's own 403, which means the workspace has no Go plan.
    private async Task<ProviderResult> RunOpenCodeGoAsync()
    {
        string t(string zh, string en) => Loc.T(zh, en);
        var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret, ["Accept"] = "application/json", ["User-Agent"] = "BrimDeck/0.1" };
        var url = OpenCodeUsage.UsageAddress(OpenCodeUsage.DefaultServer)!.AbsoluteUri;
        using var reply = JsonDocument.Parse(await SendAsync("GET", JsonSerializer.Serialize(new { url, options = new { headers } })));
        if (reply.RootElement.Get("error").Text() is { Length: > 0 } error) throw new InvalidDataException(error);
        int status = (int)(reply.RootElement.Get("status").Number() ?? 0);
        var body = reply.RootElement.Get("body").Text();
        if (status == 401) throw new InvalidDataException(t("OpenCode 拒绝了这个 API 密钥，请确认它是在 OpenCode Console 创建的密钥（oc_sk_…），且未被撤销或过期。",
            "OpenCode rejected this API key. Check that it was created in OpenCode Console (oc_sk_…) and has not been revoked or expired."));
        if (status == 403 && !body.Contains("\"cloudflare_error\"", StringComparison.Ordinal))
            throw new InvalidDataException(t("这个密钥所属的工作区没有订阅 OpenCode Go，或密钥没有读取用量的权限。", "The workspace of this key has no OpenCode Go plan, or the key may not read usage."));
        if (status != 200) throw new HttpRequestException("HTTP " + status);
        JsonElement root;
        try { using var doc = JsonDocument.Parse(body); root = doc.RootElement.Clone(); }
        catch (JsonException) { root = default; }
        var quotas = OpenCodeUsage.Allowance(root, out bool limited);
        if (quotas.Count == 0) throw new InvalidDataException(t("OpenCode 返回的 Go 用量无法识别。", "The Go usage OpenCode returned is not recognized."));
        List<string> warnings = limited ? [t("已达到 OpenCode Go 的用量上限，重置前请求会被拒绝", "The OpenCode Go limit is reached; requests are refused until it resets.")] : [];
        return new(quotas.Select(UsageMetric.FromQuota).ToList(), "", "plan", [], warnings) { Source = "OpenCode Go" };
    }
    // A Command Code API key (created in Command Code Studio) reads the same plan quota as Command Code's own sign-in, read by
    // CommandCodeUsage. The key is sent only to api.commandcode.ai.
    private async Task<ProviderResult> RunCommandCodeAsync()
    {
        async Task<(int Status, string Body)> Get(string path)
        {
            var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret, ["Accept"] = "application/json", ["User-Agent"] = "BrimDeck/0.1" };
            using var reply = JsonDocument.Parse(await SendAsync("GET", JsonSerializer.Serialize(new { url = CommandCodeUsage.Api + path, options = new { headers } })));
            if (reply.RootElement.Get("error").Text() is { Length: > 0 } error) throw new InvalidDataException(error);
            return ((int)(reply.RootElement.Get("status").Number() ?? 0), reply.RootElement.Get("body").Text());
        }
        CommandCodeUsage.Reading reading;
        try { reading = await CommandCodeUsage.ReadAsync(Get); }
        catch (CommandCodeUsage.RejectedException)
        {
            throw new InvalidDataException(Loc.T("Command Code 拒绝了这个 API 密钥，请确认它是在 Command Code Studio 中创建的密钥，且未被删除。",
                "Command Code rejected this API key. Check that it was created in Command Code Studio and has not been deleted."));
        }
        return new(reading.Metrics, reading.Plan, "account", [], reading.Warnings) { Source = ProviderCatalog.Name(ProviderId.CommandCodeApi) };
    }
    // A Xiaomi MiMo Open Platform key (MiMoUsage). Xiaomi MiMo API reads the balances and this month's charges of a pay-as-you-go key;
    // Xiaomi MiMo Token Plan the plan quota of a Token Plan key at the token-plan host of its cluster, asked in turn until one does
    // not refuse it. A key of the other kind is pointed to its own source. The key is sent only to Xiaomi's own hosts.
    private async Task<ProviderResult> RunMiMoAsync()
    {
        string t(string zh, string en) => Loc.T(zh, en);
        async Task<(int Status, JsonElement Body)> Get(string url)
        {
            var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + secret, ["Accept"] = "application/json" };
            using var reply = JsonDocument.Parse(await SendAsync("GET", JsonSerializer.Serialize(new { url, options = new { headers } })));
            if (reply.RootElement.Get("error").Text() is { Length: > 0 } error) throw new InvalidDataException(error);
            int status = (int)(reply.RootElement.Get("status").Number() ?? 0);
            JsonElement body;
            try { using var doc = JsonDocument.Parse(reply.RootElement.Get("body").Text()); body = doc.RootElement.Clone(); }
            catch (JsonException) { body = default; }
            return (status, body);
        }
        var rejected = t("小米 MiMo 开放平台拒绝了这个 API 密钥，请确认密钥正确，且未被删除。",
            "The Xiaomi MiMo Open Platform rejected this API key. Check that it is correct and has not been deleted.");
        bool planKey = MiMoUsage.IsTokenPlanKey(secret);
        if (entry.QuotaSource == ProviderId.MiMoTokenPlan)
        {
            if (!planKey) throw new InvalidDataException(t("这不是 Token Plan 密钥（tp-…），按量计费密钥请选择 Xiaomi MiMo API。", "This is not a Token Plan key (tp-…). Choose Xiaomi MiMo API for a pay-as-you-go key."));
            foreach (var host in MiMoUsage.TokenPlanHosts)
            {
                var (status, body) = await Get(host + "/v1/platform/token_plan");
                if (status is 401 or 403) continue;
                if (status != 200) throw new HttpRequestException("HTTP " + status);
                var (plan, quota) = MiMoUsage.TokenPlan(body) ?? throw new InvalidDataException(t("这个密钥所属的账户没有生效中的 Token Plan。", "The account of this key has no Token Plan in force."));
                return new([quota], plan, "plan", [], []) { Source = ProviderCatalog.Name(ProviderId.MiMoTokenPlan) };
            }
            throw new InvalidDataException(rejected);
        }
        if (planKey) throw new InvalidDataException(t("这是 Token Plan 密钥，请选择 Xiaomi MiMo Token Plan。", "This is a Token Plan key. Choose Xiaomi MiMo Token Plan."));
        var (balanceStatus, balanceBody) = await Get(MiMoUsage.PlatformApi + "/v1/platform/balance");
        if (balanceStatus is 401 or 403) throw new InvalidDataException(rejected);
        if (balanceStatus != 200) throw new HttpRequestException("HTTP " + balanceStatus);
        var metrics = MiMoUsage.Balance(balanceBody, out bool available);
        List<string> warnings = available ? [] : [t("余额不足，小米 MiMo 开放平台暂时无法调用。", "The balance is insufficient, so the Xiaomi MiMo Open Platform cannot be called for now.")];
        var (usageStatus, usageBody) = await Get(MiMoUsage.PlatformApi + "/v1/platform/usage/daily?" + MiMoUsage.UsageQuery(now));
        if (usageStatus == 200) metrics.Add(MiMoUsage.MonthSpend(usageBody, metrics[0].Currency, now));
        else warnings.Add(t("本月扣费暂时无法读取", "This month's charges cannot be read right now"));
        return new(metrics, "", "account", [], warnings) { Source = ProviderCatalog.Name(ProviderId.MiMoApi) };
    }
    // Volcengine Ark / BytePlus ModelArk static AccessKey ID + Secret Access Key (VolcengineArkUsage). Probes personal Coding Plan,
    // personal Agent Plan, team/enterprise seats, and account balance with Volcengine / BytePlus V4 HMAC-SHA256 signing.
    private async Task<ProviderResult> RunVolcengineArkAsync()
    {
        var edition = VolcengineArkUsage.For(entry.QuotaSource);
        var name = ProviderCatalog.Name(entry.QuotaSource);
        // The AccessKey of the row is tried first; the sign-in from settings is used without one, or when the AccessKey is refused.
        var keys = VolcengineArkUsage.ParseStaticSecret(secret);
        VolcengineArkUsage.Session? signIn = null;
        try { signIn = VolcengineArkUsage.Session.Parse(secrets?.Read(edition.SessionKey)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException or FormatException) { }
        if (keys is null && signIn is null)
            throw new InvalidDataException(Loc.T($"请在设置中填写 AccessKey ID 和 Secret Access Key，或登录 {name}。",
                $"Enter the AccessKey ID and Secret Access Key, or sign in to {name}, in settings."));
        VolcengineArkUsage.Reading? reading = null;
        bool refused = false;
        if (keys is not null)
        {
            try { reading = await VolcengineArkUsage.ReadAsync(http, edition, keys, now, cancellation); }
            catch (VolcengineArkUsage.RejectedException) { refused = true; }
        }
        if (reading is null && signIn is not null)
            reading = await VolcengineArkUsage.ReadSignedInAsync(http, edition, signIn, renewed => secrets?.Write(edition.SessionKey, renewed.Serialize()), now, cancellation);
        if (reading is null)
        {
            _statuses.Enqueue(401);
            string keyRefused = Loc.T($"{name} 拒绝了这组 AccessKey，请核对 AccessKey ID 与 Secret Access Key 是否正确且未被禁用。",
                $"{name} rejected this AccessKey pair. Check that both AccessKey ID and Secret Access Key are correct and active.");
            string expired = Loc.T($"{name} 登录已失效，请在设置中重新登录。", $"The {name} sign-in has expired. Sign in again in settings.");
            throw new InvalidDataException(refused && signIn is not null ? keyRefused + " " + expired : refused ? keyRefused : expired);
        }
        if (reading.Metrics.Count == 0)
        {
            if (reading.Warnings.Count > 0) throw new InvalidDataException(string.Join(Loc.T("；", "; "), reading.Warnings));
            throw new InvalidDataException(Loc.T($"这个 {name} 账户没有生效中的 Coding Plan / Agent Plan，也没有可读取的余额。",
                $"This {name} account has no active Coding Plan / Agent Plan and no readable balance."));
        }
        return new(reading.Metrics, reading.Plan, "account", [], reading.Warnings) { Source = name };
    }
    private static string Error(string error) => JsonSerializer.Serialize(new { error });
    // pick: { path: "data", fields: ["a", "b"] } keeps only those fields of each object in the array at path; anything else becomes null.
    private static string Pick(byte[] body, JsonElement pick)
    {
        var path = pick.Get("path").Text(); var fields = pick.Get("fields");
        if (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() is 0 or > 20 || fields.EnumerateArray().Any(f => f.ValueKind != JsonValueKind.String))
            throw new InvalidDataException(Loc.T("pick.fields 必须是 1 到 20 个字段名。", "pick.fields must be 1 to 20 field names."));
        var names = fields.EnumerateArray().Select(f => f.GetString()!).ToArray();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var node = doc.RootElement;
            foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries).Take(5)) node = node.Get(segment);
            if (node.ValueKind != JsonValueKind.Array) return "null";
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartArray();
                foreach (var item in node.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
                {
                    writer.WriteStartObject();
                    foreach (var name in names)
                        if (item.TryGetProperty(name, out var value)) { writer.WritePropertyName(name); value.WriteTo(writer); }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }
        catch (JsonException) { return "null"; }
    }
}

public sealed class ConfiguredProviders : IDisposable
{
    private readonly IProviderSecrets? _secrets;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _parallel = new(4);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<string, ProviderSnapshot> _lastGood = new();
    // When a site's Retry-After was read, and the time it ends. As in RateLimitBackoff, a clock set back since cannot make the wait
    // longer than the site asked for: what is left is cut to that length from the new time.
    private readonly ConcurrentDictionary<string, (DateTimeOffset Read, DateTimeOffset Until)> _retryAt = new();
    private DateTimeOffset? RetryUntil(string requestKey, DateTimeOffset now)
    {
        if (!_retryAt.TryGetValue(requestKey, out var pause)) return null;
        if (now < pause.Read) _retryAt[requestKey] = pause = (now, now + TimeSpan.FromTicks(Math.Max(0, (pause.Until - pause.Read).Ticks)));
        return now < pause.Until ? pause.Until : null;
    }
    private readonly ConcurrentDictionary<string, string> _memory = new();
    public ConfiguredProviders(IProviderSecrets? secrets = null, HttpClient? http = null, Func<DateTimeOffset>? clock = null)
    {
        _secrets = secrets; _ownsHttp = http is null;
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        _clock = clock ?? (() => DateTimeOffset.Now);
    }
    public async Task<List<ProviderSnapshot>> RefreshAsync(IEnumerable<AppEntry> entries, CancellationToken ct)
    {
        var configurations = entries.Where(e => !ProviderCatalog.IsBuiltIn(e.QuotaSource)).Select(e => (Entry: e.Copy(), Secret: ReadSecret(e))).ToList();
        var groups = configurations.GroupBy(p => ProviderCatalog.RequestKey(p.Entry, p.Secret)).ToList();
        // State kept for a site or key that is no longer configured is dropped, so edits do not accumulate it.
        var current = groups.Select(g => g.Key).ToHashSet();
        static void Prune<T>(ConcurrentDictionary<string, T> map, HashSet<string> keep) { foreach (var key in map.Keys) if (!keep.Contains(key)) map.TryRemove(key, out _); }
        Prune(_lastGood, current); Prune(_retryAt, current); Prune(_memory, current);
        var tasks = groups.Select(async group =>
        {
            var first = group.First();
            var test = await FetchAsync(first.Entry, first.Secret, group.Key, ct);
            test.Snapshot.Configurations = group.Select(p => p.Entry.ConfigurationKey).ToHashSet();
            return test.Snapshot;
        });
        return (await Task.WhenAll(tasks)).ToList();
    }
    private bool SignedInToArk(ProviderId id)
    {
        try { return VolcengineArkUsage.Session.Parse(_secrets?.Read(VolcengineArkUsage.For(id).SessionKey)) is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        { return false; }
    }
    private string ReadSecret(AppEntry entry)
    {
        try { return _secrets?.Read(entry.InstanceId) ?? ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        { return ""; }
    }
    public Task<ProviderTestResult> TestAsync(AppEntry entry, CancellationToken ct = default)
    {
        var secret = ReadSecret(entry);
        return FetchAsync(entry.Copy(), secret, ProviderCatalog.RequestKey(entry, secret), ct);
    }
    private async Task<ProviderTestResult> FetchAsync(AppEntry entry, string secret, string requestKey, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(requestKey, _ => new SemaphoreSlim(1));
        await gate.WaitAsync(ct);
        try
        {
            await _parallel.WaitAsync(ct);
            try
            {
                var now = _clock(); var timer = Stopwatch.StartNew();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(10));
                var session = new ScriptSession(_http, entry, secret, now, deadline.Token, _memory.GetValueOrDefault(requestKey), _secrets, _clock);
                ProviderSnapshot snapshot = new(entry.QuotaSource) { Configurations = [entry.ConfigurationKey], Source = ProviderCatalog.Name(entry.QuotaSource) };
                try
                {
                    if (RetryUntil(requestKey, now) is { } retry) throw new ProviderReadException(Loc.T("请求频繁", "Too many requests"), Loc.T($"站点要求在 {retry.LocalDateTime:HH:mm:ss} 后重试。", $"The site asks to retry after {retry.LocalDateTime:HH:mm:ss}."));
                    // A Volcengine Ark row can read with the sign-in from settings alone (ScriptSession.RunVolcengineArkAsync).
                    if (secret.Length == 0 && entry.QuotaSource != ProviderId.Custom && !(ProviderCatalog.NeedsAkSk(entry.QuotaSource) && SignedInToArk(entry.QuotaSource)))
                        throw new ProviderReadException(Loc.T("未配置", "Not configured"), ProviderCatalog.NeedsAkSk(entry.QuotaSource)
                            ? Loc.T($"请在设置中填写 AccessKey ID 和 Secret Access Key，或登录 {ProviderCatalog.Name(entry.QuotaSource)}。",
                                $"Enter the AccessKey ID and Secret Access Key, or sign in to {ProviderCatalog.Name(entry.QuotaSource)}, in settings.")
                            : Loc.T("请在设置中填写此来源的 API 密钥。", "Enter this source's API key in settings."));
                    if (ProviderCatalog.NeedsSite(entry.QuotaSource) && (entry.Site.Length > 0 || entry.QuotaSource != ProviderId.Custom))
                    {
                        // An HTTP address saved by an earlier version, or kept after HTTP was turned off, stops here, before any request.
                        if (Uri.TryCreate(entry.Site, UriKind.Absolute, out var saved) && ProviderCatalog.NeedsHttps(saved, entry.AllowHttp))
                            throw new ProviderReadException(Loc.T("需要 HTTPS", "HTTPS required"), ProviderCatalog.HttpsRequired);
                        var uri = ProviderCatalog.ValidateUrl(entry.Site, entry.AllowHttp); if (uri.Query.Length > 0) throw new InvalidDataException(Loc.T("站点地址只需填写域名或部署子路径，不要包含查询参数。", "Enter only the domain or deployment path in the site address, without query parameters.")); }
                    var result = await Task.Run(session.RunAsync, deadline.Token);
                    snapshot.Metrics = result.Metrics; snapshot.Plan = result.Plan; snapshot.Scope = result.Scope;
                    snapshot.Details = result.Details; snapshot.QuotaTime = now; snapshot.LiveQuota = true;
                    if (result.Source.Length > 0) snapshot.Source = result.Source;
                    // Warnings follow the state after the separator the settings test reads back (SettingsProviders).
                    snapshot.StatusLabel = Loc.T("已连接", "Connected");
                    snapshot.Status = result.Warnings.Count == 0 ? snapshot.StatusLabel : snapshot.StatusLabel + Loc.T("；", "; ") + string.Join(Loc.T("；", "; "), result.Warnings);
                    _lastGood[requestKey] = Clone(snapshot);
                    if (result.Memory is { } kept) _memory[requestKey] = kept; else _memory.TryRemove(requestKey, out _);
                    _retryAt.TryRemove(requestKey, out _);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    if (_lastGood.TryGetValue(requestKey, out var previous)) snapshot = Clone(previous);
                    snapshot.Configurations = [entry.ConfigurationKey]; snapshot.LiveQuota = false; snapshot.IsStale = snapshot.Metrics.Count > 0;
                    var code = session.FailureStatus;
                    snapshot.StatusLabel = ex is ProviderReadException read ? read.Label : code switch
                    { 401 => Loc.T("密钥无效", "Invalid key"), 403 => Loc.T("访问受限", "Access denied"), 429 => Loc.T("请求频繁", "Too many requests"), >= 400 => Loc.T("读取失败", "Read failed"),
                        _ => deadline.IsCancellationRequested ? Loc.T("读取超时", "Timed out") : entry.QuotaSource == ProviderId.Custom && ex is not InvalidDataException ? Loc.T("脚本出错", "Script error") : Loc.T("数据不可用", "Data unavailable") };
                    // A reason the script wrote itself is shown as is; only bare "HTTP nnn" messages are replaced by the generic wording.
                    var message = ScriptMessage(ex);
                    bool explained = ex is ProviderReadException or InvalidDataException || ex is Jint.Runtime.JavaScriptException or Jint.Runtime.PromiseRejectedException && !System.Text.RegularExpressions.Regex.IsMatch(message, @"^HTTP \d+$");
                    snapshot.Status = explained ? session.Redact(message) : code switch
                    { 401 => Loc.T("站点拒绝了这个密钥，请在设置中更新。", "The site rejected this key. Update it in settings."), 403 => Loc.T("站点拒绝访问，请检查密钥权限。", "The site refused access. Check the key's permissions."),
                        429 => Loc.T("请求频繁，稍后自动重试。", "Too many requests. Retrying automatically later."), _ => deadline.IsCancellationRequested ? Loc.T("读取超时，稍后重试。", "Reading timed out. Retrying later.") : session.Redact(message) };
                    if (snapshot.Status.Length > 200) snapshot.Status = snapshot.Status[..200];
                    if (snapshot.IsStale) snapshot.Status += Loc.T($" 显示 {snapshot.QuotaTime?.LocalDateTime:MM-dd HH:mm} 读取的数据。", $" Showing the data read at {snapshot.QuotaTime?.LocalDateTime:MM-dd HH:mm}.");
                }
                if (session.RetryAt is { } next) _retryAt[requestKey] = next;
                return new(snapshot, timer.Elapsed.TotalSeconds, session.Logs);
            }
            finally { _parallel.Release(); }
        }
        finally { gate.Release(); }
    }
    // An error thrown inside the async script arrives as a rejected promise; its own message is what the user should read.
    private static string ScriptMessage(Exception ex)
    {
        var value = ex switch { Jint.Runtime.PromiseRejectedException rejected => rejected.RejectedValue, Jint.Runtime.JavaScriptException thrown => thrown.Error, _ => null };
        if (value is Jint.Native.Object.ObjectInstance error && error.Get("message") is { } text && text.IsString()) return text.AsString();
        return value is null ? ex.Message : value.ToString();
    }
    private static ProviderSnapshot Clone(ProviderSnapshot source) => new(source.Id)
    { Metrics = source.Metrics.ToList(), Plan = source.Plan, Scope = source.Scope, Details = new(source.Details), QuotaTime = source.QuotaTime,
        LiveQuota = source.LiveQuota, Source = source.Source, Status = source.Status, StatusLabel = source.StatusLabel, Configurations = [.. source.Configurations], IsStale = source.IsStale };
    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
    private sealed class ProviderReadException(string label, string message) : Exception(message) { public string Label { get; } = label; }
}
