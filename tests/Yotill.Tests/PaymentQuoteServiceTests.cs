using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Yotill.Data;
using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Tests;

/// <summary>Fake Solana RPC: answers by JSON-RPC method name.</summary>
public sealed class FakeRpcHandler : HttpMessageHandler
{
    public ulong Lamports = 2_000_000_000;                         // 2 SOL
    public Dictionary<string, (string Raw, int Decimals)> Tokens = new();   // mint -> balance
    public HashSet<string> ExistingAccounts = new();
    public Dictionary<string, int> MintDecimals = new();
    public List<string> Sent = [];
    public Dictionary<string, JsonNode> Transactions = new();        // signature -> getTransaction result
    public List<string> AddressSignatures = [];
    public ulong BlockHeight = 50;
    public string? SendError;                                       // simulate a preflight rejection
    public string? OwnerForAccounts;

    private static JsonObject Account(string pubkey, string mint, string raw, int decimals) => new()
    {
        ["pubkey"] = pubkey,
        ["account"] = new JsonObject { ["data"] = new JsonObject { ["parsed"] = new JsonObject { ["info"] = new JsonObject
        {
            ["mint"] = mint,
            ["tokenAmount"] = new JsonObject { ["amount"] = raw, ["decimals"] = decimals },
        } } } },
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
        var method = body["method"]!.GetValue<string>();
        var p = body["params"]!.AsArray();
        if (method == "sendTransaction")
        {
            if (SendError is not null)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["error"] = new JsonObject { ["code"] = -32002, ["message"] = SendError } }.ToJsonString()) };
            var b64 = p[0]!.GetValue<string>();
            Sent.Add(b64);
            SolanaTransaction.TryParse(b64, out var stx);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = stx.FeePayerSignature }.ToJsonString()) };
        }
        if (method == "getTokenAccountsByOwner" && p[1]!["mint"] is { } mintNode)
        {
            var mint = mintNode.GetValue<string>();
            var owner = p[0]!.GetValue<string>();
            var arr = Tokens.TryGetValue(mint, out var t)
                ? new JsonArray(Account(SolanaAddress.GetAssociatedTokenAddress(owner, mint), mint, t.Raw, t.Decimals))
                : new JsonArray();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = new JsonObject { ["value"] = arr } }.ToJsonString()) };
        }
        JsonNode? result = method switch
        {
            "getLatestBlockhash" => new JsonObject { ["value"] = new JsonObject { ["blockhash"] = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v", ["lastValidBlockHeight"] = 100 } },
            "getBalance" => new JsonObject { ["value"] = Lamports },
            "getTokenAccountsByOwner" => new JsonObject
            {
                ["value"] = p[1]!["programId"]!.GetValue<string>() == SolanaAddress.TokenProgram
                    ? new JsonArray(Tokens.Select(t => (JsonNode)new JsonObject
                    {
                        ["pubkey"] = "acc",
                        ["account"] = new JsonObject { ["data"] = new JsonObject { ["parsed"] = new JsonObject { ["info"] = new JsonObject
                        {
                            ["mint"] = t.Key,
                            ["tokenAmount"] = new JsonObject { ["amount"] = t.Value.Raw, ["decimals"] = t.Value.Decimals },
                        } } } },
                    }).ToArray())
                    : new JsonArray(),
            },
            "getAccountInfo" => new JsonObject
            {
                ["value"] = MintDecimals.TryGetValue(p[0]!.GetValue<string>(), out var d)
                    ? new JsonObject { ["data"] = new JsonObject { ["parsed"] = new JsonObject { ["info"] = new JsonObject { ["decimals"] = d } } } }
                    : ExistingAccounts.Contains(p[0]!.GetValue<string>()) ? new JsonObject { ["lamports"] = 1 } : null,
            },
            "getTransaction" => Transactions.TryGetValue(p[0]!.GetValue<string>(), out var t) ? t.DeepClone() : null,
            "getSignaturesForAddress" => new JsonArray(AddressSignatures.Select(x => (JsonNode)new JsonObject { ["signature"] = x }).ToArray()),
            "getBlockHeight" => BlockHeight,
            _ => throw new InvalidOperationException(method),
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = result }.ToJsonString()) };
    }
}

/// <summary>Fake Jupiter /order: out = in * UsdcPerToken, with configurable impact and slippage.</summary>
public sealed class FakeJupiterHandler : HttpMessageHandler
{
    public decimal UsdcPerToken = 60m;     // e.g. SOL at $60
    public int InputDecimals = 9;
    public decimal PriceImpact = 0.01m;    // percent
    public int SlippageBps = 0;
    public List<ulong> RequestedAmounts = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
        var amount = ulong.Parse(q["amount"]!, CultureInfo.InvariantCulture);
        RequestedAmounts.Add(amount);
        var outUi = amount / (decimal)Math.Pow(10, InputDecimals) * UsdcPerToken;
        var outRaw = (ulong)decimal.Floor(outUi * 1_000_000m);
        var minRaw = outRaw * (ulong)(10_000 - SlippageBps) / 10_000;
        var json = JsonSerializer.Serialize(new
        {
            inputMint = q["inputMint"], outputMint = q["outputMint"],
            inAmount = amount.ToString(CultureInfo.InvariantCulture),
            outAmount = outRaw.ToString(CultureInfo.InvariantCulture),
            otherAmountThreshold = minRaw.ToString(CultureInfo.InvariantCulture),
            slippageBps = SlippageBps, priceImpact = PriceImpact, feeBps = 2, feeMint = q["inputMint"],
            signatureFeeLamports = 5000, prioritizationFeeLamports = 1000, rentFeeLamports = 0,
            gasless = false, router = "metis", requestId = "req-1", transaction = "AQ==",
        });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }
}

public class PaymentQuoteServiceTests
{
    internal const string Payer = "4Dg89gRmz8rUrTRiBP6XzfWJWtEuAxEYAWXn64AE3xvi";
    internal const string MerchantWallet = "8Vkgsarud8mSc1gkzayGA7XhNQfq4wDJRxTWDgq8RaJD";
    private const string Sol = SolanaTokens.WrappedSolMint;
    private const string Usdc = SolanaTokens.UsdcMint;

    internal sealed record Rig(PaymentQuoteService Svc, FakeCoinGeckoHandler Cg, FakeRpcHandler Rpc, FakeJupiterHandler Jup, SolanaRpcClient RpcClient, JupiterService JupClient);

    internal static Rig Make(decimal cgSolPrice = 60m)
    {
        var (cg, cgHandler) = Fake.CoinGecko();
        cgHandler.Routes["simple/price"] = (HttpStatusCode.OK, Fake.FiatJson(1365m, 1m));
        cgHandler.Routes[$"token_price/{Sol}"] = (HttpStatusCode.OK,
            JsonSerializer.Serialize(new { data = new { id = "x", type = "simple_token_price",
                attributes = new { token_prices = new Dictionary<string, string> { [Sol] = cgSolPrice.ToString(CultureInfo.InvariantCulture) } } } }));
        cgHandler.Routes[$"tokens/{Sol}/pools"] = (HttpStatusCode.OK, Fake.Pools(Fake.Pool(Sol, Usdc, 14_000_000m, 70_000_000m, 40000, 40000, "SOL / USDC")));
        cgHandler.Routes["tokens/multi"] = (HttpStatusCode.OK, "{\"data\":[]}");

        var rpcHandler = new FakeRpcHandler();
        var rpc = new SolanaRpcClient(new HttpClient(rpcHandler), Options.Create(new SolanaOptions { RpcUrl = "http://rpc.test/" }), NullLogger<SolanaRpcClient>.Instance);
        var jupHandler = new FakeJupiterHandler();
        var jup = new JupiterService(new HttpClient(jupHandler), Options.Create(new JupiterOptions { BaseUrl = "http://jup.test/", RequestsPerSecond = 1000 }), NullLogger<JupiterService>.Instance);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var liqOpts = Options.Create(new LiquidityOptions());
        var svc = new PaymentQuoteService(cg, new LiquidityChecker(cg, liqOpts), jup, new WalletService(rpc, cg, cache), rpc, cache,
            Options.Create(new PaymentOptions()), liqOpts, new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero)));
        return new Rig(svc, cgHandler, rpcHandler, jupHandler, rpc, jup);
    }

    internal static Invoice MakeInvoice(decimal usdc = 3.663004m) => new()
    {
        Id = Guid.NewGuid(), MerchantId = Guid.NewGuid(), MerchantName = "Shop", Description = "x",
        SettlementWallet = MerchantWallet,
        SettlementTokenAccount = SolanaAddress.GetAssociatedTokenAddress(MerchantWallet, Usdc),
        UsdcMint = Usdc, NgnAmount = 5000m, UsdcAmount = usdc, RateNgnPerUsdc = 1365m,
        CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
    };

    [Fact]
    public async Task Sol_swap_is_eligible_and_guarantees_at_least_the_invoice()
    {
        var rig = Make();
        var q = await rig.Svc.QuoteAsync(MakeInvoice(), Sol, Payer, default);
        Assert.True(q.Eligible, q.Reason);
        Assert.Equal("swap", q.Kind);
        Assert.True(q.MinUsdc >= q.RequiredUsdc);
        Assert.True(q.MinUsdc <= q.RequiredUsdc * 1.006m);          // overshoot stays small
        Assert.Single(rig.Jup.RequestedAmounts);                     // CoinGecko estimate + 0.5% was enough
        Assert.Equal(0, q.Fees!.JupiterFeeBps);                      // standard swap: no Jupiter platform fee
        Assert.Equal(5000 + JupiterService.PriorityFeeCapLamports, q.Fees.NetworkFeeLamports);   // upper bound, paid by the customer
        Assert.Equal("you (at most)", q.Fees.NetworkFeePaidBy);
    }

    [Fact]
    public async Task Rescales_input_when_first_quote_falls_short()
    {
        var rig = Make();
        rig.Jup.UsdcPerToken = 59.0m;  // Jupiter ~1.7% worse than CoinGecko's $60
        var q = await rig.Svc.QuoteAsync(MakeInvoice(), Sol, Payer, default);
        Assert.True(q.Eligible, q.Reason);
        Assert.Equal(2, rig.Jup.RequestedAmounts.Count);
        Assert.True(rig.Jup.RequestedAmounts[1] > rig.Jup.RequestedAmounts[0]);
        Assert.True(q.MinUsdc >= q.RequiredUsdc);
        Assert.InRange(q.PriceDeviationPercent!.Value, 1.5m, 1.8m);
    }

    [Fact]
    public async Task Rejects_when_jupiter_price_is_far_worse_than_coingecko()
    {
        var rig = Make();
        rig.Jup.UsdcPerToken = 54m;    // 10% worse
        var q = await rig.Svc.QuoteAsync(MakeInvoice(), Sol, Payer, default);
        Assert.False(q.Eligible);
        Assert.Contains("CoinGecko", q.Reason);
    }

    [Fact]
    public async Task Rejects_high_price_impact()
    {
        var rig = Make();
        rig.Jup.PriceImpact = 3.5m;
        var q = await rig.Svc.QuoteAsync(MakeInvoice(), Sol, Payer, default);
        Assert.False(q.Eligible);
        Assert.Contains("move the price", q.Reason);
    }

    [Fact]
    public async Task Rejects_when_balance_is_too_low_keeping_sol_for_fees()
    {
        var rig = Make();
        rig.Rpc.Lamports = 65_000_000;  // 0.065 SOL; needs ~0.061 + 0.01 reserve
        var q = await rig.Svc.QuoteAsync(MakeInvoice(), Sol, Payer, default);
        Assert.False(q.Eligible);
        Assert.Contains("enough SOL", q.Reason);
    }

    [Fact]
    public async Task Thin_liquidity_is_rejected_before_asking_jupiter()
    {
        var rig = Make();
        rig.Cg.Routes[$"tokens/{Sol}/pools"] = (HttpStatusCode.OK, Fake.Pools(Fake.Pool(Sol, Usdc, 4_000m, 5_000m, 100, 100)));
        var q = await rig.Svc.QuoteAsync(MakeInvoice(), Sol, Payer, default);
        Assert.False(q.Eligible);
        Assert.Contains("Pick another token", q.Reason);
        Assert.Empty(rig.Jup.RequestedAmounts);
    }

    [Fact]
    public async Task Usdc_pays_exact_amount_directly_and_flags_missing_merchant_account()
    {
        var rig = Make();
        rig.Rpc.Tokens[Usdc] = ("10000000", 6);  // 10 USDC
        var q = await rig.Svc.QuoteAsync(MakeInvoice(3.663004m), Usdc, Payer, default);
        Assert.True(q.Eligible, q.Reason);
        Assert.Equal("direct_usdc", q.Kind);
        Assert.Equal("3663004", q.InAmountRaw);
        Assert.Equal(PaymentQuoteService.AtaRentLamports, q.Fees!.RentLamports);  // merchant ATA doesn't exist in the fake
        Assert.Empty(rig.Jup.RequestedAmounts);
    }

    [Fact]
    public async Task Usdc_balance_too_low_is_rejected()
    {
        var rig = Make();
        rig.Rpc.Tokens[Usdc] = ("3000000", 6);
        var q = await rig.Svc.QuoteAsync(MakeInvoice(3.663004m), Usdc, Payer, default);
        Assert.False(q.Eligible);
    }

    [Fact]
    public async Task Merchant_cannot_pay_own_invoice()
    {
        var rig = Make();
        var q = await rig.Svc.QuoteAsync(MakeInvoice(), Sol, MerchantWallet, default);
        Assert.False(q.Eligible);
        Assert.Contains("merchant's own wallet", q.Reason);
    }

    [Fact]
    public void ToRaw_rounds_up()
    {
        Assert.Equal(3663004, (long)PaymentQuoteService.ToRaw(3.663004m, 6));
        Assert.Equal(3663005, (long)PaymentQuoteService.ToRaw(3.6630041m, 6));
    }
}
