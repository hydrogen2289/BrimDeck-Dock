using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrimDeck.Core;

// Prices are USD per token, as the remote catalog returns them and as the built-in prices are kept (BuiltIn).
public sealed record TokenPrices(decimal Input, decimal Output, decimal? CacheRead, decimal? CacheWrite, decimal? CacheWriteHour);
public sealed record PriceTier(long MinimumPromptTokens, TokenPrices Prices);
public sealed record ModelPrice(string Model, TokenPrices Prices, IReadOnlyList<PriceTier> Tiers)
{
    // DeepSeek's own prices depend on the hour of the request (Pricing.IsPeak); this is the price outside peak hours.
    public TokenPrices? OffPeakPrices { get; init; }
}
public enum RecoveryStatus { Recovered, TooFewRecords, Undetermined, Inconsistent }
// Records is the number of records with an API amount; Needed is how many the fit requires.
public sealed record PriceRecovery(RecoveryStatus Status, TokenPrices? Prices, int Records, int Needed);
// Fitted counts the records priced from a merged Cursor plan's weekly amount (TokenEntry.FittedCost).
public sealed record CostSummary(decimal Amount, int Reported, int Estimated, int Unpriced, int Fitted = 0)
{
    public bool HasValue => Reported + Estimated + Fitted > 0;
    public bool IsEstimate => Estimated > 0;
}

public sealed partial class Pricing : IDisposable
{
    [GeneratedRegex(@"^(mx)?(fp|int|bf)\d+$|^unknown$")] private static partial Regex QuantTagRegex();
    [GeneratedRegex(@"(?<=\d)\.(?=\d)")] private static partial Regex ClaudeDotRegex();
    [GeneratedRegex(@"^([a-z0-9-]+/)?seed-\d", RegexOptions.CultureInvariant)] private static partial Regex SeedNameRegex();
    [GeneratedRegex(@"^(doubao|dola)-(?=seed-)")] private static partial Regex SeedPrefixRegex();
    [GeneratedRegex(@"^((?:[a-z0-9-]+/)?seed-\d+)-(\d+)(?=-|$)")] private static partial Regex SeedVersionRegex();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/+\-]{0,199}$")] private static partial Regex ValidModelIdRegex();
    [GeneratedRegex(@"-\d{8}$")] private static partial Regex Dated8Regex();
    [GeneratedRegex(@"-(0[1-9]|1[0-2])(0[1-9]|[12]\d|3[01])$")] private static partial Regex Dated4Regex();
    [GeneratedRegex(@"^(google/)?gemini-\d[\d.]*-pro$")] private static partial Regex GeminiProRegex();
    [GeneratedRegex("^[a-z]+$")] private static partial Regex LowerLettersRegex();
    [GeneratedRegex(@"^(?<base>[a-z0-9.\-]+?)-auto\(.*\)$")] private static partial Regex MaasAutoRegex();
    [GeneratedRegex(@"(-ga)?-(\d{4}|\d{6}|\d{8})$")] private static partial Regex MaasReleaseRegex();
    [GeneratedRegex(@"(?<=[a-z]?\d{1,2})-(?=\d{1,2}(-[a-z]|$))")] private static partial Regex MaasVersionDashRegex();
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private sealed record MatchedPrice(ModelPrice? Model, bool IsManual, TokenPrices? EffectiveBase);
    public const string Source = "https://openrouter.ai/api/v1/models";
    // DeepSeek's own list prices in US dollars, from api-docs.deepseek.com/quick_start/pricing (read 2026-11-17). The page lists
    // dollar prices of their own, not yuan converted at a rate; the off-peak price is half the peak one in every category. The
    // catalog has no deepseek-flash, and its deepseek/deepseek-v4-pro has no off-peak price, so these take the bare IDs that
    // DeepSeek's own clients and MaaS gateways (MaasName) write. deepseek-flash is served by DeepSeek-V4.1-Flash, so that name takes
    // the Flash price too, as does the retired deepseek-v4-flash. DeepSeek charges no cache write: a token written to the cache is
    // a cache miss, at the input price.
    private static readonly ModelPrice[] BuiltIn =
    [
        DeepSeek("deepseek-flash", .30m, 1.20m, .006m),
        DeepSeek("deepseek-v4.1-flash", .30m, 1.20m, .006m),
        DeepSeek("deepseek-v4-flash", .30m, 1.20m, .006m),
        DeepSeek("deepseek-v4-pro", 1.32m, 3.96m, .044m),
        // Seed 2.1 Pro has no dollar price: neither the catalog nor BytePlus ModelArk (docs.byteplus.com/en/docs/ModelArk/1544106,
        // updated 2026-11-19) lists it; Volcengine Ark lists it in yuan only. Ark's yuan prices for Seed 2.1 Pro (6, 1.2 and 30 per
        // million input, cache-hit and output tokens) are twice those of Seed 2.1 Turbo (3, 0.6 and 15), whose dollar prices BytePlus
        // lists (0.5, 0.1 and 2.5); the Pro takes twice those. Neither table has a cache write price, so a written token costs the input price.
        Flat("seed-2.1-pro", 1.00m, 5.00m, .20m),
        // Seed 2.0 Code, which TRAE calls as Dola-Seed-2.0-Code and Doubao-Seed-2.0-Code, is not in the catalog; BytePlus ModelArk lists
        // it as seed-2-0-code-preview-260328 (same page): 0.5, 0.1 and 3 USD up to 128K input tokens, 1, 0.2 and 6 above.
        Flat("seed-2.0-code", .50m, 3.00m, .10m) with { Tiers = [new(128_000, PerMillion(1.00m, 6.00m, .20m))] },
    ];
    private static TokenPrices PerMillion(decimal input, decimal output, decimal cacheRead) =>
        new(input / 1_000_000m, output / 1_000_000m, cacheRead / 1_000_000m, input / 1_000_000m, input / 1_000_000m);
    private static ModelPrice Flat(string model, decimal input, decimal output, decimal cacheRead) => new(model, PerMillion(input, output, cacheRead), []);
    // Peak prices per million tokens; the off-peak prices are half.
    private static ModelPrice DeepSeek(string model, decimal input, decimal output, decimal cacheRead)
    {
        static TokenPrices Prices(decimal input, decimal output, decimal cacheRead)
            => new(input / 1_000_000m, output / 1_000_000m, cacheRead / 1_000_000m, input / 1_000_000m, input / 1_000_000m);
        return new(model, Prices(input, output, cacheRead), []) { OffPeakPrices = Prices(input / 2, output / 2, cacheRead / 2) };
    }
    internal static IReadOnlyList<ModelPrice> BuiltInModels => BuiltIn;
    public static string PeakHours => Loc.T("高峰时段：北京时间工作日 9:00–12:00、14:00–18:00", "Peak: 9:00–12:00 and 14:00–18:00 Beijing time on weekdays");
    // The catalog is asked for once per RefreshInterval; a last attempt later than now (the clock set back since) does not hold it back.
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(1);
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cacheFile;
    private readonly string _manualFile;
    private readonly string _officialFile;
    private readonly object _sync = new();
    private readonly Dictionary<string, ModelPrice> _remote = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ModelPrice> _manual = new(StringComparer.OrdinalIgnoreCase);
    // Models priced at their maker's own endpoint, by catalog ID (see the official prices below).
    private readonly Dictionary<string, ModelPrice> _official = new(StringComparer.OrdinalIgnoreCase);
    // Catalog entries for Kimi K3 and K3.1 Pro that still carry the catalog's own price, which Kimi Code records do not use.
    private HashSet<ModelPrice> _unofficial = new(ReferenceEqualityComparer.Instance);
    // Catalog IDs that records were priced with, and when the endpoints of each were last asked for.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _wanted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _officialAsked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _now;
    // Counts the changes of the price table, so a refresh can tell whether it changed anything.
    private int _version;
    private readonly SemaphoreSlim _gate = new(1);
    private DateTimeOffset? _lastAttempt;
    private Dictionary<string, ModelPrice> _lookup = new(StringComparer.OrdinalIgnoreCase);
    // Per model family ("gemini", "claude-opus", "gpt-oss"), the words that follow the version in catalog IDs, such as "lite" in
    // "gemini-3.5-flash-lite". They name distinct priced models, so the Antigravity fallback never drops them.
    private Dictionary<string, HashSet<string>> _tiers = new(StringComparer.Ordinal);
    // Each refresh prices thousands of records that share a few model names; results are kept until the catalog changes.
    private System.Collections.Concurrent.ConcurrentDictionary<string, ModelPrice?> _found = new(StringComparer.Ordinal);
    // FindMaas answers by name, kept until the table changes as _found is.
    private System.Collections.Concurrent.ConcurrentDictionary<string, ModelPrice?> _maas = new(StringComparer.Ordinal);
    // Full Match results keyed by (Model, PriceModel, EntryPrefixKind) so hot pricing loops avoid repeated Normalize/regex/fallback work.
    private System.Collections.Concurrent.ConcurrentDictionary<(string Model, string? PriceModel, byte Kind), MatchedPrice> _matched = new();
    public int ModelCount { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }
    public string? LastError { get; private set; }
    public string? ManualLoadWarning { get; private set; }
    public event Action? Changed;
    public IReadOnlyList<ModelPrice> Models
    {
        get { lock (_sync) return MergedModels().Values.OrderBy(x => x.Model, StringComparer.OrdinalIgnoreCase).ToArray(); }
    }
    public bool IsManual(string model) { lock (_sync) return _manual.ContainsKey(Normalize(model)); }
    // The prices added by hand, for a settings backup (ConfigBackup).
    public IReadOnlyList<ModelPrice> ManualModels { get { lock (_sync) return [.. _manual.Values.OrderBy(m => m.Model, StringComparer.OrdinalIgnoreCase)]; } }
    // A time later than now (the clock set back since) does not tell how old the prices are: they count as old until read again.
    public bool IsStale => UpdatedAt is not { } at || _now() is var now && (at > now || now - at >= RefreshInterval);

    public Pricing(string directory, HttpClient? http = null, Func<DateTimeOffset>? now = null)
    {
        _cacheFile = Path.Combine(directory, "model-prices.json");
        _manualFile = Path.Combine(directory, "manual-model-prices.json");
        _officialFile = Path.Combine(directory, OfficialFile);
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        _ownsHttp = http is null; _now = now ?? (() => DateTimeOffset.UtcNow);
        bool stamped = false;
        try
        {
            if (File.Exists(_cacheFile))
            {
                using var cache = JsonDocument.Parse(File.ReadAllText(_cacheFile));
                var timestamp = cache.RootElement.Get("updatedAt").Date();
                stamped = cache.RootElement.Get("stamp").Text() == CacheStamp;
                // A cache saved later than now is kept: the clock was set back since. It is asked for again at once (below).
                if (timestamp is null) throw new InvalidDataException();
                var stored = cache.RootElement.Get("models");
                var models = stored.ValueKind == JsonValueKind.Array
                    ? stored.Deserialize<List<ModelPrice>>()?.Where(ValidModel).ToArray() ?? []
                    : Parse(cache.RootElement.Get("catalog"));
                if (models.Count == 0) throw new InvalidDataException();
                SetCatalog(models, timestamp.Value, rebuild: false);
                // A catalog saved less than a refresh interval ago is current: the first refresh of this process sends no request for it.
                // A file written by another version of the program (or before the stamp existed) is used but not trusted as current.
                if (stamped && timestamp <= _now()) _lastAttempt = timestamp;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        { LastError = Loc.T("价格缓存不可用", "The price cache is unavailable"); }
        try
        {
            if (File.Exists(_manualFile))
            {
                var models = JsonSerializer.Deserialize<List<ModelPrice>>(File.ReadAllText(_manualFile));
                if (models is null || models.Any(m => !ValidModel(m)) || models.Select(m => Normalize(m.Model)).Distinct().Count() != models.Count)
                    throw new InvalidDataException();
                _manual = models.ToDictionary(m => Normalize(m.Model), StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        { ManualLoadWarning = Loc.T("无法读取手动模型价格，原文件已保留。", "The prices added by hand could not be read; the original file is kept. "); }
        try
        {
            // Before every model had official prices, only Kimi K3 and K3.1 Pro were kept, in moonshot-prices.json.
            var saved = File.Exists(_officialFile) ? _officialFile : Path.Combine(directory, LegacyOfficialFile);
            if (File.Exists(saved))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(saved));
                // A corrupt entry (null, no model name) is ignored; what is used and what is marked as asked come from the same list.
                var models = (doc.RootElement.Get("models").Deserialize<List<ModelPrice?>>() ?? [])
                    .Where(m => m is not null && ValidModel(m) && m.Model.Contains('/')).Select(m => m!).ToList();
                var savedAt = doc.RootElement.Get("updatedAt").Date();
                lock (_sync)
                {
                    foreach (var model in models) _official[Normalize(model.Model)] = model;
                    // The models whose own prices are in the file, read in the last interval, are not asked for again at launch;
                    // one the file holds no price for (a failed read) is asked for again.
                    if (savedAt is { } asked && asked <= _now())
                        foreach (var model in models.Select(m => m.Model).SelectMany(m => new[] { m, OfficialBase(m) })) _officialAsked[model] = asked;
                }
            }
        }
        // Without saved prices, those models stay unpriced until the next update.
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { }
        // Build lookup table once after catalog, manual, official, and built-in prices are all loaded.
        lock (_sync) RebuildLookup();
    }

    // The first call in each process fetches online only when the disk cache is a refresh interval old or missing. The official
    // prices of models that records were priced with since are asked for on later calls, each model once a day.
    // Returns whether the table of prices changed.
    public async Task<bool> RefreshAsync(bool force = false, CancellationToken cancellation = default)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var before = Volatile.Read(ref _version);
            var now = _now();
            if (force || _lastAttempt is not { } previous || now - previous >= RefreshInterval || now < previous) await RefreshCatalogAsync(now, cancellation).ConfigureAwait(false);
            await RefreshOfficialAsync(force, cancellation).ConfigureAwait(false);
            return Volatile.Read(ref _version) != before;
        }
        finally { _gate.Release(); }
    }

    private async Task RefreshCatalogAsync(DateTimeOffset now, CancellationToken cancellation)
    {
        _lastAttempt = now;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Source);
            request.Headers.UserAgent.ParseAdd("BrimDeck/0.1.0");
            using var response = await _http.SendAsync(request, cancellation).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            using var catalog = JsonDocument.Parse(json);
            var models = Parse(catalog.RootElement);
            var updated = _now();
            SetCatalog(models, updated); LastError = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
                var temporary = _cacheFile + ".tmp";
                string payload;
                lock (_sync) payload = JsonSerializer.Serialize(new { updatedAt = updated, stamp = CacheStamp, models = _remote.Values.ToArray() });
                await File.WriteAllTextAsync(temporary, payload, cancellation).ConfigureAwait(false);
                File.Move(temporary, _cacheFile, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LastError = Loc.T("价格已更新，缓存保存失败", "Prices were updated, but the cache could not be saved"); }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidDataException)
        { LastError = ModelCount > 0 ? Loc.T("更新失败，使用缓存价格", "Update failed; cached prices are used") : Loc.T("价格暂不可用", "Prices are not available yet"); }
    }

    // A catalog entry carries the price of whichever provider is cheapest, often a quantized third-party host, rather than the
    // maker's list price (Z.ai's GLM-5.3: 0.07 and 1.4 USD per million input and output tokens in the catalog, 1.4 and 4.4 at
    // Z.AI). So a model that records were priced with takes the price of its maker's own endpoint from
    // https://openrouter.ai/api/v1/models/{id}/endpoints, asked for once a day per model. The maker's endpoint is the one whose
    // tag starts with the maker's slug in the catalog ID ("z-ai/fp8" for "z-ai/glm-5.3"), or with the slug the maker's
    // endpoints use where it differs (OfficialSlugs). Of those, one whose tag names nothing but a quantization prices the model;
    // one tagged "highspeed" prices "<model>-highspeed" (Kimi K3.1 Pro Highspeed); other tags (flex, priority, batch, a region,
    // zero data retention) are left out, and the first left wins. These prices replace the catalog entry, are added when the
    // catalog has no entry, and are kept on disk. A model without such an endpoint keeps the catalog price; a failed or empty
    // answer keeps the official price saved before. Prices added by hand still win.
    // Kimi Code bills its models at Moonshot AI's list prices, so Kimi K3 and K3.1 Pro are always asked for, and Kimi Code
    // records of these models stay unpriced rather than taking the catalog price until Moonshot AI's has been read.
    // The version of the program that wrote the catalog: after an update the saved catalog is read, but fetched again at launch.
    // The application's version, prerelease label included, so one alpha or beta to the next counts as an update too.
    private static readonly string CacheStamp = ApplicationVersion.Current;
    public const string OfficialFile = "official-prices.json", LegacyOfficialFile = "moonshot-prices.json";
    public static readonly IReadOnlyList<string> OfficialModels = ["moonshotai/kimi-k3", "moonshotai/kimi-k3.1-pro"];
    private static readonly HashSet<string> OfficialIds = OfficialModels.SelectMany(m => new[] { m, m + "-highspeed" }).ToHashSet(StringComparer.OrdinalIgnoreCase);
    // Makers whose endpoints are tagged with another slug than their catalog IDs (checked on OpenRouter, 2026-10-26).
    private static readonly Dictionary<string, string[]> OfficialSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["google"] = ["google-ai-studio", "google-vertex"], ["x-ai"] = ["xai"], ["qwen"] = ["alibaba"], ["mistralai"] = ["mistral"],
        ["amazon"] = ["amazon-bedrock"], ["bytedance-seed"] = ["seed"]
    };
    // Each refresh asks for at most this many models, four at a time, so a first refresh with many new models stays short.
    private const int OfficialBatch = 16;
    public static string EndpointsSource(string model) => $"https://openrouter.ai/api/v1/models/{model}/endpoints";

    private async Task RefreshOfficialAsync(bool force, CancellationToken cancellation)
    {
        var now = _now();
        string[] due;
        lock (_sync)
            due = OfficialModels.Concat(_wanted.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(model => force || !_officialAsked.TryGetValue(model, out var asked) || now - asked >= RefreshInterval || now < asked)
                .Take(OfficialBatch).ToArray();
        if (due.Length == 0) return;
        lock (_sync) foreach (var model in due) _officialAsked[model] = now;
        var found = new System.Collections.Concurrent.ConcurrentBag<ModelPrice>();
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation }, async (model, ct) =>
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, EndpointsSource(model));
                request.Headers.UserAgent.ParseAdd("BrimDeck/0.1.0");
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                foreach (var price in ParseOfficial(doc.RootElement, model)) found.Add(price);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException) { }
        }).ConfigureAwait(false);
        if (found.IsEmpty) return;
        string payload;
        lock (_sync)
        {
            // A model whose answer named no endpoint of its maker keeps its earlier price.
            foreach (var group in found.GroupBy(m => OfficialBase(m.Model)))
            {
                foreach (var key in _official.Keys.Where(k => OfficialBase(k) == group.Key).ToList()) _official.Remove(key);
                foreach (var model in group) _official[Normalize(model.Model)] = model;
            }
            RebuildLookup();
            payload = JsonSerializer.Serialize(new { updatedAt = _now(), models = _official.Values.ToArray() });
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_officialFile)!);
            var temporary = _officialFile + ".tmp";
            await File.WriteAllTextAsync(temporary, payload, cancellation).ConfigureAwait(false);
            File.Move(temporary, _officialFile, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    private static string OfficialBase(string model)
    {
        var key = Normalize(model);
        return key.EndsWith("-highspeed", StringComparison.Ordinal) ? key[..^"-highspeed".Length] : key;
    }

    // The endpoints of one model run by its maker (see the official prices above).
    public static IReadOnlyList<ModelPrice> ParseOfficial(JsonElement root, string model)
    {
        var prices = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        var maker = model.TrimStart('~');
        maker = maker.Contains('/') ? maker[..maker.IndexOf('/')] : "";
        if (maker.Length == 0) return [];
        string[] slugs = OfficialSlugs.TryGetValue(maker, out var others) ? others : [maker];
        foreach (var endpoint in root.Get("data").Get("endpoints").Items())
        {
            var tag = endpoint.Get("tag").Text().Trim().ToLowerInvariant();
            if (!slugs.Contains(tag.Contains('/') ? tag[..tag.IndexOf('/')] : tag, StringComparer.OrdinalIgnoreCase)) continue;
            var words = tag.Contains('/') ? tag[(tag.IndexOf('/') + 1)..].Split('/', StringSplitOptions.RemoveEmptyEntries) : [];
            string? id = words.Contains("highspeed") ? model + "-highspeed"
                : words.All(word => QuantTagRegex().IsMatch(word)) ? model : null;
            if (id is null || prices.ContainsKey(id) || ReadModel(id, endpoint.Get("pricing")) is not { } price) continue;
            prices[id] = price;
        }
        return prices.Values.ToArray();
    }

    public static IReadOnlyList<ModelPrice> Parse(JsonElement catalog)
    {
        var models = new List<ModelPrice>();
        foreach (var item in catalog.Get("data").Items())
        {
            var id = item.Get("id").Text();
            if (string.IsNullOrWhiteSpace(id) || !id.Contains('/') || ReadModel(id, item.Get("pricing")) is not { } model) continue;
            models.Add(model);
        }
        if (models.Count == 0) throw new InvalidDataException("No usable model prices.");
        return models;
    }
    private static ModelPrice? ReadModel(string id, JsonElement pricing)
    {
        if (ReadPrice(pricing, "prompt") is not { } input || ReadPrice(pricing, "completion") is not { } output) return null;
        var prices = new TokenPrices(input, output, ReadPrice(pricing, "input_cache_read"), ReadPrice(pricing, "input_cache_write"), ReadPrice(pricing, "input_cache_write_1h"));
        var tiers = new List<PriceTier>();
        foreach (var tier in pricing.Get("overrides").Items())
        {
            if (tier.Get("min_prompt_tokens").Number() is not { } threshold || threshold < 0 || threshold > 1e15) continue;
            tiers.Add(new((long)threshold, new(ReadPrice(tier, "prompt") ?? input, ReadPrice(tier, "completion") ?? output,
                ReadPrice(tier, "input_cache_read") ?? prices.CacheRead, ReadPrice(tier, "input_cache_write") ?? prices.CacheWrite,
                ReadPrice(tier, "input_cache_write_1h") ?? prices.CacheWriteHour)));
        }
        return new(id, prices, tiers.OrderBy(x => x.MinimumPromptTokens).ToArray());
    }
    private static decimal? ReadPrice(JsonElement pricing, string name)
    {
        var field = pricing.Get(name);
        string? value = field.ValueKind == JsonValueKind.Number ? field.GetRawText() : field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var price) && price is >= 0 and <= 1_000 ? price : null;
    }
    private static string Normalize(string model)
    {
        var value = model.Trim().ToLowerInvariant();
        return value.StartsWith("claude-", StringComparison.Ordinal) || value.StartsWith("anthropic/claude-", StringComparison.Ordinal)
            ? ClaudeDotRegex().Replace(value, "-") : value;
    }
    // ByteDance Seed versions are written both ways: the catalog has "bytedance-seed/seed-2-1-turbo" beside "seed-2.0-lite", and
    // TRAE writes "Seed-2.1-Turbo". The price table takes the dotted form for all of them, as MaasName writes versions. Only the
    // table does: the catalog IDs that official prices are asked for (OfficialBase) keep the catalog's own form. The models TRAE
    // calls carry the name of the app that serves them ("Doubao-Seed-2.1-Pro", "Dola-Seed-2.0-Code"), which goes.
    private static string LookupKey(string model)
    {
        var key = SeedPrefixRegex().Replace(Normalize(model), "");
        return SeedNameRegex().IsMatch(key) ? SeedVersionRegex().Replace(key, "$1.$2") : key;
    }
    private void SetCatalog(IReadOnlyList<ModelPrice> models, DateTimeOffset updated, bool rebuild = true)
    {
        lock (_sync)
        {
            // Remote updates are incremental; manually edited entries live separately and always win.
            foreach (var model in models) _remote[Normalize(model.Model)] = model;
            UpdatedAt = updated;
            if (rebuild) RebuildLookup();
        }
    }
    private void RebuildLookup()
    {
        var merged = MergedModels();
        var models = merged.Values.ToArray();
        var lookup = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in models) lookup[LookupKey(model.Model)] = model;
        foreach (var alias in models.GroupBy(x => LookupKey(x.Model[(x.Model.IndexOf('/') + 1)..])))
            if (alias.Count() == 1) lookup.TryAdd(alias.Key, alias.Single());
        foreach (var remote in _remote.Values)
            if (_manual.TryGetValue(Normalize(remote.Model[(remote.Model.IndexOf('/') + 1)..]), out var manual))
                lookup.TryAdd(LookupKey(remote.Model), manual);
        var tiers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var model in models)
        {
            var id = Normalize(model.Model); id = id[(id.IndexOf('/') + 1)..];
            if (id.IndexOf(':') is var colon and >= 0) id = id[..colon];
            var segments = id.Split('-');
            if (Shape(segments) is not { } shape) continue;
            if (!tiers.TryGetValue(shape.Family, out var words)) tiers[shape.Family] = words = new(StringComparer.Ordinal);
            foreach (var word in segments[(shape.Version + 1)..]) if (word.Length > 0 && !char.IsDigit(word[0])) words.Add(word);
        }
        // The table is replaced before the cache, so a concurrent Find never stores an old answer in the new cache.
        var unofficial = new HashSet<ModelPrice>(ReferenceEqualityComparer.Instance);
        foreach (var model in models)
            if (OfficialIds.Contains(Normalize(model.Model)) && _remote.TryGetValue(Normalize(model.Model), out var remote) && ReferenceEquals(remote, model)) unofficial.Add(model);
        _unofficial = unofficial;
        Interlocked.Increment(ref _version);
        _lookup = lookup; _tiers = tiers; _found = new(StringComparer.Ordinal); _maas = new(StringComparer.Ordinal); _matched = new(); ModelCount = models.Length;
        Changed?.Invoke();
    }
    private Dictionary<string, ModelPrice> MergedModels()
    {
        var merged = new Dictionary<string, ModelPrice>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in _remote)
        {
            var bare = Normalize(model.Value.Model[(model.Value.Model.IndexOf('/') + 1)..]);
            // A manually added bare model ID also protects the same model when it later arrives online.
            if (!_manual.ContainsKey(model.Key) && !_manual.ContainsKey(bare)) merged[model.Key] = model.Value;
        }
        foreach (var model in _official)
            if (!_manual.ContainsKey(model.Key) && !_manual.ContainsKey(Normalize(model.Value.Model[(model.Value.Model.IndexOf('/') + 1)..]))) merged[model.Key] = model.Value;
        // DeepSeek's own prices take the bare IDs, beside a catalog entry such as deepseek/deepseek-v4-pro, which keeps the records
        // that name it. A price added by hand for the same model, with or without its vendor, wins.
        var manualNames = _manual.Values.Select(m => Normalize(m.Model[(m.Model.IndexOf('/') + 1)..])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var model in BuiltIn)
            if (!manualNames.Contains(Normalize(model.Model))) merged[Normalize(model.Model)] = model;
        foreach (var model in _manual) merged[model.Key] = model.Value;
        return merged;
    }
    private static bool ValidPrices(TokenPrices? prices) => prices is not null &&
        prices.Input is >= 0 and <= 1000 && prices.Output is >= 0 and <= 1000 &&
        (prices.CacheRead is null or >= 0 and <= 1000) && (prices.CacheWrite is null or >= 0 and <= 1000) &&
        (prices.CacheWriteHour is null or >= 0 and <= 1000);
    private static bool ValidModel(ModelPrice? model) => model is not null && !string.IsNullOrWhiteSpace(model.Model) &&
        ValidPrices(model.Prices) && model.Tiers is not null && model.Tiers.All(t => t is not null && t.MinimumPromptTokens >= 0 && ValidPrices(t.Prices)) &&
        (model.OffPeakPrices is null || ValidPrices(model.OffPeakPrices));

    // Prices remain per-token internally; conversion from per-million happens only at the settings boundary.
    public bool TrySetManual(string model, TokenPrices prices, bool replaceExisting, out string? error)
    {
        error = null; model = model.Trim();
        if (!ValidModelIdRegex().IsMatch(model))
        { error = Loc.T("请输入有效的模型 ID（仅限字母、数字及 . _ : / + -）。", "Enter a valid model ID (letters, digits and . _ : / + - only)."); return false; }
        if (!ValidPrices(prices)) { error = Loc.T("单价必须为零或正数，且不能超出支持范围。", "Prices must be zero or positive and within the supported range."); return false; }
        lock (_sync)
        {
            if (ManualLoadWarning is not null) { error = ManualLoadWarning + Loc.T("请先修复该文件。", "Repair that file first."); return false; }
            var key = Normalize(model);
            var match = Find(model) ?? _manual.GetValueOrDefault(Normalize(model[(model.IndexOf('/') + 1)..]));
            if (!replaceExisting && match is not null) { error = Loc.T("该模型已存在，请编辑现有模型。", "This model already exists. Edit the existing model instead."); return false; }
            if (replaceExisting && (match is null || Normalize(match.Model) != key))
            { error = Loc.T("模型已发生变化，请重新打开编辑窗口。", "The model has changed. Open the editor again."); return false; }
            // A manual price is a flat price and is not silently superseded by remote context tiers.
            var next = new Dictionary<string, ModelPrice>(_manual, StringComparer.OrdinalIgnoreCase)
            { [key] = new(model, prices, []) };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_manualFile)!);
                var temporary = _manualFile + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(next.Values.ToArray(), IndentedJson));
                File.Move(temporary, _manualFile, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { error = Loc.T("无法写入手动价格，请检查设置目录权限。", "The prices added by hand could not be written. Check the permissions of the settings folder."); return false; }
            _manual = next; RebuildLookup(); return true;
        }
    }
    // Adds the prices of a settings backup to those added by hand: a model already here takes the backup's prices, the others stay.
    // An invalid price in the backup is left out. Returns how many were added or replaced, or -1 when the file cannot be written or
    // the file of prices added by hand could not be read (it is kept as it is, ManualLoadWarning).
    public int MergeManual(IEnumerable<ModelPrice> models)
    {
        int merged = 0;
        lock (_sync)
        {
            if (ManualLoadWarning is not null) return -1;
            var next = new Dictionary<string, ModelPrice>(_manual, StringComparer.OrdinalIgnoreCase);
            foreach (var model in models)
            {
                if (!ValidModel(model) || !ValidModelIdRegex().IsMatch(model.Model.Trim())) continue;
                next[Normalize(model.Model)] = new(model.Model.Trim(), model.Prices, []);
                merged++;
            }
            if (merged == 0) return 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_manualFile)!);
                var temporary = _manualFile + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(next.Values.ToArray(), IndentedJson));
                File.Move(temporary, _manualFile, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
            _manual = next; RebuildLookup();
        }
        Changed?.Invoke();
        return merged;
    }
    public ModelPrice? Find(string model)
    {
        var found = _found; var lookup = _lookup;
        if (found.TryGetValue(model, out var known)) return known;
        string key = LookupKey(model);
        // Only a dated snapshot can fall back to its exact base model. Variants remain distinct. Seed names carry a month and
        // day instead ("Seed-2.1-Pro-0915" in TRAE).
        string undated = Dated8Regex().Replace(key, "");
        if (undated == key && SeedNameRegex().IsMatch(key)) undated = Dated4Regex().Replace(key, "");
        var price = lookup.TryGetValue(key, out var exact) ? exact : undated != key && lookup.TryGetValue(undated, out var dated) ? dated : null;
        found[model] = price;
        return price;
    }
    // The catalog or manual model whose prices apply to a record.
    public ModelPrice? Match(TokenEntry entry) => MatchCached(entry).Model;

    private MatchedPrice MatchCached(TokenEntry entry)
    {
        byte kind = entry.Key.StartsWith("ag:", StringComparison.Ordinal) ? (byte)1
            : entry.Key.StartsWith("kimi:", StringComparison.Ordinal) ? (byte)2 : (byte)0;
        var cache = _matched;
        var cacheKey = (entry.Model, entry.PriceModel, kind);
        if (cache.TryGetValue(cacheKey, out var cached)) return cached;

        // A record's own price name (TokenEntry.PriceModel) is tried first, then the name it shows.
        var model = Find(entry.PriceModel ?? entry.Model) ?? (entry.PriceModel is null ? null : Find(entry.Model));
        if (model is null && MaasName(Normalize(entry.Model)) is { } maas) model = FindMaas(maas);
        else if (model is null && kind == 1)
            model = FindAntigravityBase(entry.PriceModel ?? entry.Model) ?? (entry.PriceModel is { } family ? FindGeminiFamily(family) : null);
        else if (kind == 2)
        {
            if (model is null && KimiUsage.PriceModel(entry.Model) is { } priced) model = Find(priced);
            if (model is not null && _unofficial.Contains(model)) model = null;
        }
        bool isManual = false;
        TokenPrices? effectiveBase = null;
        if (model is not null)
        {
            var normalized = Normalize(model.Model);
            isManual = _manual.TryGetValue(normalized, out var manual) && ReferenceEquals(manual, model);
            // A catalog model that prices records is asked for its maker's price on the next refresh.
            if (model.Model.Contains('/') && !_manual.ContainsKey(normalized)) _wanted.TryAdd(OfficialBase(model.Model), 0);
            effectiveBase = isManual ? ApplyManualDefaults(model.Prices) : model.Prices;
        }
        return cache[cacheKey] = new MatchedPrice(model, isManual, effectiveBase);
    }

    private static TokenPrices ApplyManualDefaults(TokenPrices prices)
    {
        var write = prices.CacheWrite ?? prices.Input;
        return prices with { CacheRead = prices.CacheRead ?? 0, CacheWrite = write, CacheWriteHour = prices.CacheWriteHour ?? write };
    }
    // Blank cache prices in a manual entry: a cache read costs nothing, a cache write costs the input price, and a
    // one-hour cache write costs the cache write price. Remote entries keep a missing cache price as unknown, so
    // their records stay unpriced rather than guessed.
    public TokenPrices Effective(ModelPrice model, TokenPrices prices)
    {
        if (!_manual.TryGetValue(Normalize(model.Model), out var manual) || !ReferenceEquals(manual, model)) return prices;
        return ApplyManualDefaults(prices);
    }
    public decimal? Estimate(TokenEntry entry)
    {
        if (entry.ReportedCostUsd is { } reported) return reported;
        var matched = MatchCached(entry);
        if (matched.Model is not { } model) return null;
        TokenPrices prices;
        if (model.OffPeakPrices is { } off && !IsPeak(entry.Time))
            prices = matched.IsManual ? ApplyManualDefaults(off) : off;
        else if (model.Tiers.Count > 0)
        {
            long prompt = entry.Input + entry.CacheRead + entry.CacheWrite + entry.CacheWriteHour;
            TokenPrices? tierPrices = null;
            for (int i = model.Tiers.Count - 1; i >= 0; i--)
                if (prompt >= model.Tiers[i].MinimumPromptTokens) { tierPrices = model.Tiers[i].Prices; break; }
            prices = tierPrices is not null ? (matched.IsManual ? ApplyManualDefaults(tierPrices) : tierPrices) : matched.EffectiveBase!;
        }
        else prices = matched.EffectiveBase!;
        if ((entry.CacheRead > 0 && prices.CacheRead is null) || (entry.CacheWrite > 0 && prices.CacheWrite is null) || (entry.CacheWriteHour > 0 && prices.CacheWriteHour is null)) return null;
        return entry.Input * prices.Input + entry.Output * prices.Output + entry.CacheRead * (prices.CacheRead ?? 0) +
            entry.CacheWrite * (prices.CacheWrite ?? 0) + entry.CacheWriteHour * (prices.CacheWriteHour ?? 0);
    }
    // DeepSeek's peak hours (PeakHours): 9:00-12:00 and 14:00-18:00 Beijing time on weekdays. Its table also counts Chinese public
    // holidays as off-peak; they are not known here, so a holiday on a weekday is priced at the peak price.
    private static bool IsPeak(DateTimeOffset time)
    {
        var beijing = time.ToOffset(TimeSpan.FromHours(8));
        if (beijing.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var at = beijing.TimeOfDay;
        return at >= TimeSpan.FromHours(9) && at < TimeSpan.FromHours(12) || at >= TimeSpan.FromHours(14) && at < TimeSpan.FromHours(18);
    }
    // Cursor reports the amount of each record but not the unit prices behind it. The amount is the token counts
    // times fixed per-category prices, so a least-squares fit over a model's records recovers those prices. The fit is
    // kept only when it reproduces every record's amount, which rejects tiered or otherwise non-linear pricing and
    // sets with too few records to fix each price. A category without tokens has no recoverable price and stays null.
    public static PriceRecovery FromReported(IEnumerable<TokenEntry> source)
    {
        var entries = source.Where(t => t.ReportedCostUsd is not null && t.Total > 0).ToArray();
        Func<TokenEntry, long>[] counts = [t => t.Input, t => t.Output, t => t.CacheRead, t => t.CacheWrite, t => t.CacheWriteHour];
        var used = Enumerable.Range(0, counts.Length).Where(c => entries.Any(t => counts[c](t) > 0)).ToArray();
        int k = used.Length, needed = k + 3;
        PriceRecovery Failed(RecoveryStatus status) => new(status, null, entries.Length, needed);
        if (entries.Length < needed) return Failed(RecoveryStatus.TooFewRecords);
        if (!used.Contains(0) || !used.Contains(1)) return Failed(RecoveryStatus.Undetermined);
        // Each column is scaled to at most 1, so the normal equations stay well conditioned.
        var scale = used.Select(c => (double)entries.Max(t => counts[c](t))).ToArray();
        var a = new double[k, k + 1];
        foreach (var entry in entries)
        {
            var x = used.Select((c, i) => counts[c](entry) / scale[i]).ToArray();
            double y = (double)entry.ReportedCostUsd!.Value;
            for (int i = 0; i < k; i++)
            {
                for (int j = 0; j < k; j++) a[i, j] += x[i] * x[j];
                a[i, k] += x[i] * y;
            }
        }
        double largest = Enumerable.Range(0, k).Max(i => a[i, i]);
        for (int p = 0; p < k; p++)
        {
            int best = p;
            for (int r = p + 1; r < k; r++) if (Math.Abs(a[r, p]) > Math.Abs(a[best, p])) best = r;
            for (int c = 0; c <= k; c++) (a[p, c], a[best, c]) = (a[best, c], a[p, c]);
            if (Math.Abs(a[p, p]) < 1e-10 * largest) return Failed(RecoveryStatus.Undetermined);
            for (int r = 0; r < k; r++)
                if (r != p) { double f = a[r, p] / a[p, p]; for (int c = p; c <= k; c++) a[r, c] -= f * a[p, c]; }
        }
        var prices = new double[k];
        for (int i = 0; i < k; i++)
        {
            prices[i] = a[i, k] / a[i, i] / scale[i];
            if (prices[i] < -1e-12) return Failed(RecoveryStatus.Inconsistent);
        }
        // Cursor gives amounts to 1e-7 USD; a millionth of a dollar leaves room for that rounding and nothing more.
        foreach (var entry in entries)
        {
            double predicted = used.Select((c, i) => counts[c](entry) * prices[i]).Sum(), actual = (double)entry.ReportedCostUsd!.Value;
            if (Math.Abs(predicted - actual) > 1e-6 + 1e-6 * actual) return Failed(RecoveryStatus.Inconsistent);
        }
        decimal? Price(int category) => Array.IndexOf(used, category) is var i and >= 0 ? (decimal)Math.Round(Math.Max(0, prices[i]) * 1e6, 6) / 1_000_000m : null;
        return new(RecoveryStatus.Recovered, new(Price(0)!.Value, Price(1)!.Value, Price(2), Price(3), Price(4)), entries.Length, needed);
    }
    public CostSummary Summarize(IEnumerable<TokenEntry> entries)
    {
        decimal amount = 0; int reported = 0, estimated = 0, unpriced = 0, fitted = 0;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Model) && entry.Total == 0 && entry.ReportedCostUsd is null) continue;
            if (Estimate(entry) is not { } price) { unpriced++; continue; }
            amount += price;
            if (entry.FittedCost) fitted++; else if (entry.ReportedCostUsd is not null) reported++; else estimated++;
        }
        return new(amount, reported, estimated, unpriced, fitted);
    }
    // Antigravity adds its own words to a model name: reasoning levels and other qualifiers, such as "claude-opus-5-5-high",
    // "claude-opus-4-6-thinking", "gpt-oss-120b-medium" (names seen in Antigravity records, confirmed by the user) and
    // "gemini-3.8-flash-control". The catalog lists only base models, so a name without its own price takes the price of the
    // catalog model whose ID is its longest prefix ending at a "-": "gemini-3.8-flash-control" → "google/gemini-3.8-flash".
    // Exact catalog and manual entries are tried first by the caller, and the fallback applies to Antigravity records only.
    //   - The prefix keeps the family and its version: "claude-opus" or "gemini" alone never matches.
    //   - A cut directly before a number is skipped, so "claude-opus-4" never prices "claude-opus-4-7-thinking" or "claude-opus-4-6x".
    //   - The longest prefix wins, so "gemini-3.5-flash-lite-low" keeps the Flash-Lite price.
    //   - If a dropped word names a distinct model of the same family in the catalog (a tier word, such as "lite" in
    //     "gemini-3.5-flash-lite" or "mini" in "gpt-5-mini"), the name stays unpriced instead of taking a cheaper or dearer base.
    //   - A Gemini Pro model that the catalog lists only as a preview: "gemini-3.1-pro-low" → "google/gemini-3.1-pro-preview".
    // Antigravity writes Claude versions as "4-6" and the catalog as "4.6"; Normalize turns both into "4-6".
    // Models offered: https://antigravity.google/docs/models; IDs: https://antigravity.google/docs/enterprise
    private ModelPrice? FindAntigravityBase(string model)
    {
        var key = Normalize(model);
        var vendor = key[..(key.IndexOf('/') + 1)];
        var segments = key[vendor.Length..].Split('-');
        if (Shape(segments) is not { } shape) return null;
        var tiers = _tiers;
        for (int length = segments.Length; length > shape.Version; length--)
        {
            if (length < segments.Length && (segments[length].Length == 0 || char.IsDigit(segments[length][0]))) continue;
            var candidate = vendor + string.Join('-', segments[..length]);
            var price = length < segments.Length ? Find(candidate) : null;
            if (price is null && GeminiProRegex().IsMatch(candidate)) price = Find(candidate + "-preview");
            if (price is null) continue;
            return tiers.TryGetValue(shape.Family, out var words) && segments[length..].Any(words.Contains) ? null : price;
        }
        return null;
    }
    // An Antigravity orchestrator names only the family of the model it runs ("Orchestrator (Carbon)" → "carbon", see
    // AntigravityUsage). It takes the price of the newest Gemini of that family in the catalog: "google/gemini-4-carbon", or
    // "google/gemini-5-carbon" once that is listed. Variants such as ":batch" or "-preview" do not count.
    private ModelPrice? FindGeminiFamily(string family)
    {
        if (!LowerLettersRegex().IsMatch(family)) return null;
        var found = _found; var lookup = _lookup;
        var key = "\0gemini-family:" + family;
        if (found.TryGetValue(key, out var known)) return known;
        var pattern = new Regex(@"^google/gemini-(\d+(?:\.\d+)*)-" + family + "$");
        var price = lookup.Keys.Select(id => (Id: id, Match: pattern.Match(id))).Where(x => x.Match.Success)
            .OrderByDescending(x => Version.TryParse(x.Match.Groups[1].Value.Contains('.') ? x.Match.Groups[1].Value : x.Match.Groups[1].Value + ".0", out var version) ? version : new Version())
            .Select(x => lookup[x.Id]).FirstOrDefault();
        found[key] = price;
        return price;
    }
    // Model names of MaaS gateways, such as CodeAgent's and those of tools that reach its models through a proxy, take the price of
    // the catalog model they serve; a DeepSeek model takes DeepSeek's own price (BuiltIn). Only names that start with "maas-", or that name an automatic route ("GLM-5.2-Auto(Volcano-MaaS)"),
    // are read this way; MaasName returns the name to look for, or null for any other model:
    //   - the "maas-" prefix goes, and an automatic route is read as the model it is named after ("glm-5.2"): it also sends simple
    //     requests to smaller models, so its records are priced at the dearest one;
    //   - a release suffix goes: "-ga-260731", "-260617", "-1017";
    //   - a version written with dashes takes dots: "glm-5-2" → "glm-5.2", "deepseek-v4-1-flash" → "deepseek-v4.1-flash".
    // FindMaas then drops words from the end until a catalog model matches, so a provider or channel word, today's or a later one,
    // does not matter: "glm-5.3-volcengine-codeagent" → "glm-5.3", "qwen3.8-flash-aliyun-codeagent" → "qwen3.8-flash". The word
    // with the version ("5.3", "v4.1", "qwen3.7", "m3") is never dropped, so "glm-5.4-…" takes the price of "z-ai/glm-5.4" once the
    // catalog lists it and stays unpriced until then, never the price of another version. A dropped word that names another model of
    // the same family in the catalog ("flash" when "glm-5.3-flash" is listed) leaves the name unpriced, as FindAntigravityBase does.
    internal static string? MaasName(string key)
    {
        if (MaasAutoRegex().Match(key) is { Success: true } auto) key = auto.Groups["base"].Value;
        else if (key.StartsWith("maas-", StringComparison.Ordinal)) key = key[5..];
        else return null;
        key = MaasReleaseRegex().Replace(key, "");
        key = MaasVersionDashRegex().Replace(key, ".");
        return key.Length > 0 ? key : null;
    }
    // Applies to the records of every tool, in Match: Find, which the editor of prices added by hand also uses, stays an exact lookup.
    private ModelPrice? FindMaas(string name)
    {
        var cache = _maas; var lookup = _lookup;
        if (cache.TryGetValue(name, out var known)) return known;
        return cache[name] = FindMaas(name, lookup);
    }
    private static ModelPrice? FindMaas(string name, Dictionary<string, ModelPrice> lookup)
    {
        var segments = name.Split('-');
        int version = Array.FindIndex(segments, segment => segment.Any(char.IsDigit));
        if (version < 0) return null;
        for (int length = segments.Length; length > version; length--)
        {
            var candidate = string.Join('-', segments[..length]);
            if (!lookup.TryGetValue(candidate, out var price)) continue;
            return segments[length..].Any(word => lookup.ContainsKey(candidate + "-" + word)) ? null : price;
        }
        return null;
    }
    // A model family is the words before the version, the first later word that starts with a digit:
    // "gemini-3.5-flash-lite" → ("gemini", 1), "claude-opus-4-6" → ("claude-opus", 2), "gpt-oss-120b" → ("gpt-oss", 2).
    private static (string Family, int Version)? Shape(string[] segments)
    {
        for (int i = 1; i < segments.Length; i++)
            if (segments[i].Length > 0 && char.IsDigit(segments[i][0])) return (string.Join('-', segments[..i]), i);
        return null;
    }
    public void Dispose() { if (_ownsHttp) _http.Dispose(); }
}
