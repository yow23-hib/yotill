using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Yotill.Services;

public sealed class CoinGeckoException(string message, int statusCode = 502) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>USDC price in NGN and USD, from /simple/price.</summary>
public sealed record FiatRate(decimal UsdcInNgn, decimal UsdcInUsd, DateTimeOffset? LastUpdated);

/// <summary>Token metadata + price from CoinGecko onchain "tokens data by addresses".</summary>
public sealed record TokenInfo(string Address, string Symbol, string Name, string? ImageUrl, int? Decimals, decimal? PriceUsd);

/// <summary>Onchain token price on Solana, from /onchain/simple/networks/solana/token_price.</summary>
public sealed record TokenPrice(string Address, decimal PriceUsd, decimal? TotalReserveUsd);

/// <summary>
/// Typed HttpClient for the CoinGecko API. The API key is attached as a request header here and
/// nowhere else: it is never logged, never returned to callers, never put in a URL.
/// Upstream responses are cached for ~10 seconds to stay inside rate limits.
/// </summary>
public sealed class CoinGeckoService
{
    public const string Network = "solana";
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CoinGeckoService> _log;

    public CoinGeckoService(HttpClient http, IOptions<CoinGeckoOptions> options, IMemoryCache cache, ILogger<CoinGeckoService> log)
    {
        var o = options.Value;
        _http = http;
        _cache = cache;
        _log = log;
        _http.BaseAddress = new Uri(o.BaseUrl);
        _http.Timeout = TimeSpan.FromSeconds(10);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        if (!string.IsNullOrWhiteSpace(o.ApiKey))
            _http.DefaultRequestHeaders.Add(o.HeaderName, o.ApiKey.Trim());
        IsConfigured = !string.IsNullOrWhiteSpace(o.ApiKey);
    }

    public bool IsConfigured { get; }

    /// <summary>NGN → USD/USDC conversion via the USDC coin price in ngn and usd.</summary>
    public Task<FiatRate> GetUsdcFiatRateAsync(CancellationToken ct) =>
        _cache.GetOrCreateAsync("cg:fiat:usdc", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;
            using var doc = await GetJsonAsync("simple/price?ids=usd-coin&vs_currencies=ngn,usd&include_last_updated_at=true", ct);
            if (!doc.RootElement.TryGetProperty("usd-coin", out var coin))
                throw new CoinGeckoException("CoinGecko returned no USDC price.");
            var ngn = ReadDecimal(coin, "ngn") ?? throw new CoinGeckoException("CoinGecko returned no NGN rate.");
            var usd = ReadDecimal(coin, "usd") ?? 1m;
            DateTimeOffset? updated = coin.TryGetProperty("last_updated_at", out var t) && t.TryGetInt64(out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
            if (ngn <= 0) throw new CoinGeckoException("CoinGecko returned an invalid NGN rate.");
            return new FiatRate(ngn, usd, updated);
        })!;

    /// <summary>USD price of a Solana token by mint address. Returns null if CoinGecko/GeckoTerminal doesn't know it.</summary>
    public Task<TokenPrice?> GetSolanaTokenPriceAsync(string address, CancellationToken ct) =>
        _cache.GetOrCreateAsync($"cg:price:{address}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;
            using var doc = await GetJsonAsync(
                $"onchain/simple/networks/{Network}/token_price/{Uri.EscapeDataString(address)}?include_total_reserve_in_usd=true", ct);
            var attrs = doc.RootElement.GetProperty("data").GetProperty("attributes");
            var price = FindByAddress(attrs, "token_prices", address);
            if (price is null or <= 0) return null;
            return new TokenPrice(address, price.Value, FindByAddress(attrs, "total_reserve_in_usd", address));
        });

    /// <summary>
    /// Symbol, name, image and USD price for many Solana tokens (CoinGecko onchain
    /// /networks/solana/tokens/multi, up to 50 addresses per call on paid plans). Unknown tokens are omitted.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, TokenInfo>> GetSolanaTokensAsync(IEnumerable<string> addresses, CancellationToken ct)
    {
        var result = new Dictionary<string, TokenInfo>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var a in addresses.Distinct(StringComparer.Ordinal))
        {
            if (_cache.TryGetValue($"cg:token:{a}", out TokenInfo? hit) && hit is not null) result[a] = hit;
            else missing.Add(a);
        }
        foreach (var batch in missing.Chunk(50))
        {
            JsonDocument doc;
            try { doc = await GetJsonAsync($"onchain/networks/{Network}/tokens/multi/{string.Join(',', batch)}", ct); }
            catch (CoinGeckoException ex) when (ex.StatusCode == 404) { continue; } // none of the batch is known
            using var _ = doc;
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) continue;
            foreach (var t in data.EnumerateArray())
            {
                if (!t.TryGetProperty("attributes", out var a)) continue;
                var addr = a.TryGetProperty("address", out var ad) ? ad.GetString() : null;
                if (addr is null) continue;
                var info = new TokenInfo(
                    addr,
                    a.TryGetProperty("symbol", out var sy) ? sy.GetString() ?? "" : "",
                    a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "",
                    a.TryGetProperty("image_url", out var im) && im.ValueKind == JsonValueKind.String && im.GetString() is { } u && u.StartsWith("https://") ? u : null,
                    a.TryGetProperty("decimals", out var de) && de.ValueKind == JsonValueKind.Number ? de.GetInt32() : null,
                    ReadDecimal(a, "price_usd"));
                // Match the caller's spelling of the address.
                var key = batch.FirstOrDefault(b => string.Equals(b, addr, StringComparison.OrdinalIgnoreCase)) ?? addr;
                _cache.Set($"cg:token:{key}", info, CacheFor);
                result[key] = info;
            }
        }
        return result;
    }

    /// <summary>Top pools for a Solana token (CoinGecko onchain "top pools by token address"), page 1.</summary>
    public Task<IReadOnlyList<PoolSummary>> GetSolanaTokenPoolsAsync(string address, CancellationToken ct) =>
        _cache.GetOrCreateAsync($"cg:pools:{address}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;
            using var doc = await GetJsonAsync(
                $"onchain/networks/{Network}/tokens/{Uri.EscapeDataString(address)}/pools", ct);
            var list = new List<PoolSummary>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var pool in data.EnumerateArray())
                {
                    if (!pool.TryGetProperty("attributes", out var a)) continue;
                    decimal? vol = a.TryGetProperty("volume_usd", out var v) && v.ValueKind == JsonValueKind.Object
                        ? ReadDecimal(v, "h24") : null;
                    pool.TryGetProperty("relationships", out var rel);
                    var trades = 0;
                    if (a.TryGetProperty("transactions", out var tx) && tx.TryGetProperty("h24", out var tx24))
                        trades = ReadInt(tx24, "buys") + ReadInt(tx24, "sells");
                    list.Add(new PoolSummary(
                        a.TryGetProperty("address", out var addr) ? addr.GetString() ?? "" : "",
                        a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        RelationshipId(rel, "dex"),
                        StripNetwork(RelationshipId(rel, "base_token")),
                        StripNetwork(RelationshipId(rel, "quote_token")),
                        ReadDecimal(a, "reserve_in_usd") ?? 0m,
                        vol ?? 0m,
                        trades));
                }
            }
            return (IReadOnlyList<PoolSummary>)list;
        })!;

    private async Task<JsonDocument> GetJsonAsync(string pathAndQuery, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new CoinGeckoException("CoinGecko API key is not configured on the server.", 503);

        HttpResponseMessage res;
        try
        {
            res = await _http.GetAsync(pathAndQuery, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning("CoinGecko request failed: {Path} ({Error})", StripQuery(pathAndQuery), ex.GetType().Name);
            throw new CoinGeckoException("Could not reach CoinGecko. Try again in a moment.");
        }

        using (res)
        {
            if (!res.IsSuccessStatusCode)
            {
                var code = (int)res.StatusCode;
                _log.LogWarning("CoinGecko returned {Status} for {Path}", code, StripQuery(pathAndQuery));
                throw code switch
                {
                    401 or 403 => new CoinGeckoException("CoinGecko rejected the API key (check plan and key).", 502),
                    404 => new CoinGeckoException("Token not found on CoinGecko.", 404),
                    429 => new CoinGeckoException("CoinGecko rate limit hit. Try again in a few seconds.", 503),
                    _ => new CoinGeckoException($"CoinGecko error ({code}).", 502),
                };
            }
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
    }

    // GeckoTerminal keys results by address; match case-insensitively to be safe.
    private static decimal? FindByAddress(JsonElement attrs, string field, string address)
    {
        if (!attrs.TryGetProperty(field, out var map) || map.ValueKind != JsonValueKind.Object) return null;
        foreach (var p in map.EnumerateObject())
            if (string.Equals(p.Name, address, StringComparison.OrdinalIgnoreCase))
                return ParseDecimal(p.Value);
        return null;
    }

    private static decimal? ReadDecimal(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) ? ParseDecimal(v) : null;

    private static decimal? ParseDecimal(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetDecimal(out var d) => d,
        JsonValueKind.Number => (decimal)v.GetDouble(),
        JsonValueKind.String when decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var f) => (decimal)f,
        _ => null,
    };

    private static string? RelationshipId(JsonElement rel, string name) =>
        rel.ValueKind == JsonValueKind.Object && rel.TryGetProperty(name, out var r)
        && r.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
        && d.TryGetProperty("id", out var id) ? id.GetString() : null;

    // Onchain ids look like "solana_<mint>".
    private static string? StripNetwork(string? id) =>
        id is not null && id.StartsWith(Network + "_", StringComparison.Ordinal) ? id[(Network.Length + 1)..] : id;

    private static int ReadInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static string StripQuery(string p) => p.Split('?')[0];
}
