using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Yotill.Solana;

public sealed class SolanaOptions
{
    public const string Section = "Solana";

    /// <summary>Mainnet RPC URL. May embed a provider key (e.g. Helius), so treat it as a secret: user-secrets / server config.</summary>
    public string RpcUrl { get; set; } = "https://api.mainnet-beta.solana.com";
}

public sealed class SolanaRpcException(string message, bool transient) : Exception(message)
{
    /// <summary>Network/rate-limit problems: the answer is unknown, not negative.</summary>
    public bool Transient { get; } = transient;
}

/// <summary>Minimal JSON-RPC client for the few Solana calls Yotill needs. Never logs the RPC URL.</summary>
public sealed class SolanaRpcClient
{
    private readonly HttpClient _http;
    private readonly ILogger<SolanaRpcClient> _log;
    private int _id;

    public SolanaRpcClient(HttpClient http, IOptions<SolanaOptions> options, ILogger<SolanaRpcClient> log)
    {
        _http = http;
        _log = log;
        _http.BaseAddress = new Uri(options.Value.RpcUrl);
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public async Task<JsonNode?> CallAsync(string method, JsonArray parameters, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var body = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Interlocked.Increment(ref _id),
                ["method"] = method,
                ["params"] = parameters.DeepClone(),
            };
            HttpResponseMessage res;
            try
            {
                res = await _http.PostAsJsonAsync("", body, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log.LogWarning("Solana RPC {Method} failed: {Error}", method, ex.GetType().Name);
                if (attempt < 3) { await Task.Delay(400 * attempt, ct); continue; }
                throw new SolanaRpcException("Couldn't reach the Solana network. Try again.", transient: true);
            }

            using (res)
            {
                if (res.StatusCode == HttpStatusCode.TooManyRequests || (int)res.StatusCode >= 500)
                {
                    _log.LogWarning("Solana RPC {Method} returned {Status}", method, (int)res.StatusCode);
                    if (attempt < 3) { await Task.Delay(600 * attempt, ct); continue; }
                    throw new SolanaRpcException("The Solana network is busy. Try again in a moment.", transient: true);
                }
                var json = await res.Content.ReadFromJsonAsync<JsonNode>(cancellationToken: ct);
                if (json?["error"] is { } err)
                {
                    _log.LogWarning("Solana RPC {Method} error {Code}", method, err["code"]?.ToString());
                    throw new SolanaRpcException($"Solana RPC error: {err["message"]}", transient: false);
                }
                return json?["result"];
            }
        }
    }

    public async Task<ulong> GetBalanceLamportsAsync(string owner, CancellationToken ct)
    {
        var r = await CallAsync("getBalance", [owner, new JsonObject { ["commitment"] = "confirmed" }], ct);
        return r?["value"]?.GetValue<ulong>() ?? 0;
    }

    /// <summary>Parsed token accounts owned by <paramref name="owner"/> under one token program.</summary>
    public async Task<JsonArray> GetTokenAccountsByOwnerAsync(string owner, string programId, CancellationToken ct)
    {
        var r = await CallAsync("getTokenAccountsByOwner",
            [owner, new JsonObject { ["programId"] = programId }, new JsonObject { ["encoding"] = "jsonParsed", ["commitment"] = "confirmed" }], ct);
        return r?["value"] as JsonArray ?? [];
    }

    /// <summary>Returns the parsed account, or null if it doesn't exist.</summary>
    public async Task<JsonNode?> GetAccountInfoParsedAsync(string address, CancellationToken ct)
    {
        var r = await CallAsync("getAccountInfo", [address, new JsonObject { ["encoding"] = "jsonParsed", ["commitment"] = "confirmed" }], ct);
        return r?["value"];
    }

    public async Task<(string Blockhash, ulong LastValidBlockHeight)> GetLatestBlockhashAsync(CancellationToken ct)
    {
        var r = await CallAsync("getLatestBlockhash", [new JsonObject { ["commitment"] = "confirmed" }], ct);
        return (r!["value"]!["blockhash"]!.GetValue<string>(), r["value"]!["lastValidBlockHeight"]!.GetValue<ulong>());
    }

    /// <summary>Token accounts of <paramref name="owner"/> for one mint, with raw balances.</summary>
    public async Task<List<(string Address, ulong Amount)>> GetTokenAccountsForMintAsync(string owner, string mint, CancellationToken ct)
    {
        var r = await CallAsync("getTokenAccountsByOwner",
            [owner, new JsonObject { ["mint"] = mint }, new JsonObject { ["encoding"] = "jsonParsed", ["commitment"] = "confirmed" }], ct);
        var list = new List<(string, ulong)>();
        foreach (var a in r?["value"] as JsonArray ?? [])
        {
            var amt = a?["account"]?["data"]?["parsed"]?["info"]?["tokenAmount"]?["amount"]?.GetValue<string>();
            if (a?["pubkey"]?.GetValue<string>() is { } pk && ulong.TryParse(amt, out var u)) list.Add((pk, u));
        }
        return list;
    }

    /// <summary>Broadcasts a signed transaction (with preflight simulation). Returns the signature.</summary>
    public async Task<string> SendTransactionAsync(string signedBase64, CancellationToken ct)
    {
        var r = await CallAsync("sendTransaction",
            [signedBase64, new JsonObject { ["encoding"] = "base64", ["preflightCommitment"] = "confirmed", ["maxRetries"] = 5 }], ct);
        return r!.GetValue<string>();
    }

    /// <summary>Full transaction (base64 wire bytes + meta) at "confirmed", or null if the node doesn't have it (yet).</summary>
    public Task<JsonNode?> GetTransactionAsync(string signature, CancellationToken ct) =>
        CallAsync("getTransaction",
            [signature, new JsonObject { ["encoding"] = "base64", ["commitment"] = "confirmed", ["maxSupportedTransactionVersion"] = 0 }], ct);

    /// <summary>Recent signatures touching an address (newest first).</summary>
    public async Task<List<(string Signature, long? BlockTime)>> GetSignaturesForAddressAsync(string address, int limit, CancellationToken ct)
    {
        var r = await CallAsync("getSignaturesForAddress", [address, new JsonObject { ["limit"] = limit, ["commitment"] = "confirmed" }], ct);
        var list = new List<(string, long?)>();
        foreach (var x in r as JsonArray ?? [])
            if (x?["signature"]?.GetValue<string>() is { } sig)
                list.Add((sig, x["blockTime"] is JsonValue v && v.TryGetValue<long>(out var t) ? t : null));
        return list;
    }

    public async Task<ulong> GetBlockHeightAsync(CancellationToken ct) =>
        (await CallAsync("getBlockHeight", [new JsonObject { ["commitment"] = "confirmed" }], ct))!.GetValue<ulong>();

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);
}
