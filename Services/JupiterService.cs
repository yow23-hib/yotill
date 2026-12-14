using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Yotill.Services;

public sealed class JupiterOptions
{
    public const string Section = "Jupiter";

    /// <summary>Swap API V2 (developers.jup.ag/docs/api-reference/swap/order).</summary>
    public string BaseUrl { get; set; } = "https://api.jup.ag/swap/v2/";

    /// <summary>Optional. Keyless works at 0.5 RPS; a free key from developers.jup.ag/portal gives 1 RPS. Server-only secret.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Client-side throttle so we stay inside the plan's rate limit (keyless 0.5, free 1).</summary>
    public double RequestsPerSecond { get; set; } = 0.5;
}

public sealed class JupiterException(string message, int statusCode = 502) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>Subset of the GET /order response Yotill relies on.</summary>
public sealed record JupiterOrder(
    string InputMint, string OutputMint,
    ulong InAmount, ulong OutAmount, ulong MinOutAmount,   // MinOut = otherAmountThreshold (after slippage)
    int SlippageBps, decimal PriceImpactPercent,
    int FeeBps, string? FeeMint,
    long SignatureFeeLamports, string? SignatureFeePayer,
    long PrioritizationFeeLamports, string? PrioritizationFeePayer,
    long RentFeeLamports, string? RentFeePayer,
    bool Gasless, string? Router, string RequestId,
    string? TransactionBase64, string? LastValidBlockHeight,
    decimal? InUsdValue, decimal? OutUsdValue,
    string? QuoteJson = null);   // Metis /quote response, passed back unchanged to /swap

/// <summary>
/// Jupiter Swap API V2 client. The optional API key is sent only as the x-api-key header.
/// Requests are serialized and spaced to respect the plan's requests-per-second limit.
/// </summary>
public sealed class JupiterService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTimeOffset _nextSlot = DateTimeOffset.MinValue;

    private readonly HttpClient _http;
    private readonly JupiterOptions _o;
    private readonly ILogger<JupiterService> _log;

    public JupiterService(HttpClient http, IOptions<JupiterOptions> options, ILogger<JupiterService> log)
    {
        _http = http;
        _o = options.Value;
        _log = log;
        _http.BaseAddress = new Uri(_o.BaseUrl.EndsWith('/') ? _o.BaseUrl : _o.BaseUrl + "/");
        _http.Timeout = TimeSpan.FromSeconds(15);
        if (!string.IsNullOrWhiteSpace(_o.ApiKey)) _http.DefaultRequestHeaders.Add("x-api-key", _o.ApiKey.Trim());
    }

    /// <summary>
    /// GET /order (ExactIn). With <paramref name="taker"/> the response includes a transaction for that wallet to sign.
    /// <paramref name="receiver"/> is a wallet; Jupiter sends output to its ATA and creates the ATA if missing.
    /// </summary>
    public async Task<JupiterOrder> GetOrderAsync(string inputMint, string outputMint, ulong amount, string? taker, string? receiver, CancellationToken ct)
    {
        var q = $"order?inputMint={inputMint}&outputMint={outputMint}&amount={amount}&swapMode=ExactIn";
        if (taker is not null) q += $"&taker={taker}";
        if (receiver is not null) q += $"&receiver={receiver}";

        using var doc = await SendAsync(HttpMethod.Get, q, null, ct);
        var r = doc.RootElement;
        if (r.TryGetProperty("errorMessage", out var em) && em.ValueKind == JsonValueKind.String && !r.TryGetProperty("inAmount", out _))
            throw new JupiterException(Friendly(em.GetString()), 422);

        return new JupiterOrder(
            Str(r, "inputMint") ?? inputMint, Str(r, "outputMint") ?? outputMint,
            U64(r, "inAmount"), U64(r, "outAmount"), U64(r, "otherAmountThreshold"),
            (int)(Num(r, "slippageBps") ?? 0), Num(r, "priceImpact") ?? 0m,
            (int)(Num(r, "feeBps") ?? 0), Str(r, "feeMint"),
            (long)(Num(r, "signatureFeeLamports") ?? 0), Str(r, "signatureFeePayer"),
            (long)(Num(r, "prioritizationFeeLamports") ?? 0), Str(r, "prioritizationFeePayer"),
            (long)(Num(r, "rentFeeLamports") ?? 0), Str(r, "rentFeePayer"),
            r.TryGetProperty("gasless", out var g) && g.ValueKind == JsonValueKind.True,
            Str(r, "router"), Str(r, "requestId") ?? "",
            Str(r, "transaction"), Str(r, "lastValidBlockHeight"),
            Num(r, "inUsdValue"), Num(r, "outUsdValue"));
    }

    /// <summary>Slippage for the standard (Metis) swap. The quote's guaranteed minimum already accounts for it.</summary>
    public const int SwapSlippageBps = 50;
    /// <summary>Cap on the priority fee the customer pays (0.00002 SOL).</summary>
    public const long PriorityFeeCapLamports = 20_000;

    /// <summary>
    /// Standard swap quote (GET /swap/v1/quote, ExactIn), sized to fit a legacy transaction so a "create account"
    /// instruction can be added. Unlike /order this never returns a gasless route: the customer pays the network fee,
    /// so their wallet can sign and send it by itself.
    /// </summary>
    public async Task<JupiterOrder> GetQuoteAsync(string inputMint, string outputMint, ulong amount, CancellationToken ct)
    {
        var q = $"../v1/quote?inputMint={inputMint}&outputMint={outputMint}&amount={amount}&slippageBps={SwapSlippageBps}" +
                "&swapMode=ExactIn&asLegacyTransaction=true&maxAccounts=20";
        using var doc = await SendAsync(HttpMethod.Get, q, null, ct);
        var r = doc.RootElement;
        if (!r.TryGetProperty("inAmount", out _))
            throw new JupiterException(Friendly(Str(r, "error") ?? Str(r, "errorMessage")), 422);
        // priceImpactPct is a fraction ("0.0012" = 0.12%); the test fake and /order use percent "priceImpact".
        var impact = Num(r, "priceImpactPct") is { } frac ? frac * 100m : Num(r, "priceImpact") ?? 0m;
        string? router = null;
        if (r.TryGetProperty("routePlan", out var plan) && plan.ValueKind == JsonValueKind.Array)
            router = string.Join(" + ", plan.EnumerateArray()
                .Select(p => p.TryGetProperty("swapInfo", out var si) ? Str(si, "label") : null).Where(l => l is not null).Distinct());
        return new JupiterOrder(
            Str(r, "inputMint") ?? inputMint, Str(r, "outputMint") ?? outputMint,
            U64(r, "inAmount"), U64(r, "outAmount"), U64(r, "otherAmountThreshold"),
            (int)(Num(r, "slippageBps") ?? SwapSlippageBps), impact,
            0, null, 5000, null, PriorityFeeCapLamports, null, 0, null,
            false, string.IsNullOrEmpty(router) ? Str(r, "router") : router, "",
            null, null, null, null, r.GetRawText());
    }

    /// <summary>
    /// POST /swap/v1/swap: a legacy transaction for <paramref name="user"/> (sole signer and fee payer) that delivers the
    /// output straight into <paramref name="destinationTokenAccount"/> (the merchant's USDC account, which must exist
    /// by the time it runs). Includes compute-budget instructions, so wallets don't add their own fees.
    /// </summary>
    public async Task<(string TransactionBase64, ulong? LastValidBlockHeight)> BuildSwapAsync(string quoteJson, string user, string destinationTokenAccount, CancellationToken ct)
    {
        var body = new System.Text.Json.Nodes.JsonObject
        {
            ["quoteResponse"] = System.Text.Json.Nodes.JsonNode.Parse(quoteJson),
            ["userPublicKey"] = user,
            ["destinationTokenAccount"] = destinationTokenAccount,
            ["asLegacyTransaction"] = true,
            ["wrapAndUnwrapSol"] = true,
            ["dynamicComputeUnitLimit"] = true,
            ["prioritizationFeeLamports"] = new System.Text.Json.Nodes.JsonObject
            {
                ["priorityLevelWithMaxLamports"] = new System.Text.Json.Nodes.JsonObject { ["maxLamports"] = PriorityFeeCapLamports, ["priorityLevel"] = "medium" },
            },
        };
        using var doc = await SendAsync(HttpMethod.Post, "../v1/swap", body.ToJsonString(), ct);
        var r = doc.RootElement;
        var tx = Str(r, "swapTransaction") ?? throw new JupiterException("Jupiter didn't return a transaction. Try again.", 502);
        ulong? lastValid = r.TryGetProperty("lastValidBlockHeight", out var lv) && lv.ValueKind == JsonValueKind.Number && lv.TryGetUInt64(out var h) ? h
            : ulong.TryParse(Str(r, "lastValidBlockHeight"), out var hs) ? hs : null;
        return (tx, lastValid);
    }

    /// <summary>POST /execute: lands a transaction from /order that the customer has signed.</summary>
    public async Task<JsonDocument> ExecuteAsync(string signedTransactionBase64, string requestId, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { signedTransaction = signedTransactionBase64, requestId });
        return await SendAsync(HttpMethod.Post, "execute", body, ct, throttle: false); // /execute has its own bucket
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, string? jsonBody, CancellationToken ct, bool throttle = true)
    {
        if (throttle) await WaitForSlotAsync(ct);
        using var req = new HttpRequestMessage(method, path);
        if (jsonBody is not null) req.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");

        HttpResponseMessage res;
        try { res = await _http.SendAsync(req, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.LogWarning("Jupiter {Path} failed: {Error}", path.Split('?')[0], ex.GetType().Name);
            throw new JupiterException("Couldn't reach Jupiter. Try again.", 503);
        }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                _log.LogWarning("Jupiter {Path} returned {Status}", path.Split('?')[0], (int)res.StatusCode);
                string? msg = null;
                try { using var e = JsonDocument.Parse(text); msg = Str(e.RootElement, "error") ?? Str(e.RootElement, "errorMessage"); } catch (JsonException) { }
                throw res.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => new JupiterException("Jupiter is busy. Try again in a few seconds.", 503),
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new JupiterException("Jupiter rejected the API key.", 502),
                    _ when (int)res.StatusCode < 500 => new JupiterException(Friendly(msg), 422),
                    _ => new JupiterException("Jupiter had an error. Try again.", 502),
                };
            }
            return JsonDocument.Parse(text);
        }
    }

    private async Task WaitForSlotAsync(CancellationToken ct)
    {
        var spacing = TimeSpan.FromSeconds(1 / Math.Max(0.1, _o.RequestsPerSecond));
        await Gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_nextSlot > now) await Task.Delay(_nextSlot - now, ct);
            _nextSlot = DateTimeOffset.UtcNow + spacing;
        }
        finally { Gate.Release(); }
    }

    private static string Friendly(string? m) =>
        string.IsNullOrWhiteSpace(m) ? "Jupiter couldn't find a route for this token."
        : m.Contains("route", StringComparison.OrdinalIgnoreCase) ? "Jupiter couldn't find a route to swap this token to USDC. Pick another token."
        : $"Jupiter: {m}";

    private static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static ulong U64(JsonElement e, string n) => ulong.TryParse(Str(e, n), NumberStyles.None, CultureInfo.InvariantCulture, out var u) ? u : 0;
    private static decimal? Num(JsonElement e, string n) =>
        !e.TryGetProperty(n, out var v) ? null
        : v.ValueKind == JsonValueKind.Number ? (v.TryGetDecimal(out var d) ? d : (decimal)v.GetDouble())
        : v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : null;
}
