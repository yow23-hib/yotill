using System.Net;
using Microsoft.Extensions.Options;
using Yotill.Services;

namespace Yotill.Tests;

public class LiquidityCheckerTests
{
    private const string Token = "DezXAZ8z7PnrnRJjz3wXBoRgixCa6xjnB7YaB1pPB263"; // BONK
    private const string Sol = SolanaTokens.WrappedSolMint;
    private const string Usdc = SolanaTokens.UsdcMint;
    private const string Junk = "5uPUdmRQNSijREAVFV33buU9N67Ht6SURiA2D61ipump"; // not a routing asset

    private static (LiquidityChecker Checker, FakeCoinGeckoHandler Handler) Make(string poolsJson, HttpStatusCode status = HttpStatusCode.OK)
    {
        var (cg, handler) = Fake.CoinGecko();
        handler.Routes[$"/tokens/{Token}/pools"] = (status, poolsJson);
        return (new LiquidityChecker(cg, Options.Create(new LiquidityOptions())), handler);
    }

    [Fact]
    public async Task Usdc_needs_no_swap_and_makes_no_api_call()
    {
        var (checker, handler) = Make(Fake.Pools());
        var v = await checker.CheckAsync(Usdc, 1_000_000m, default);
        Assert.True(v.Ok);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Deep_active_pool_is_ok()
    {
        var (checker, _) = Make(Fake.Pools(Fake.Pool(Token, Sol, 200_000m, 300_000m, 6000, 6000)));
        var v = await checker.CheckAsync(Token, 4m, default);
        Assert.True(v.Ok);
        Assert.Equal("ok", v.Status);
        Assert.Equal(0.004m, v.EstimatedPriceImpactPercent); // 2*4/200000*100
    }

    [Fact]
    public async Task Payment_too_big_for_pool_is_rejected()
    {
        var (checker, _) = Make(Fake.Pools(Fake.Pool(Token, Sol, 200_000m, 300_000m, 6000, 6000)));
        var v = await checker.CheckAsync(Token, 36_000m, default); // ~36% impact
        Assert.False(v.Ok);
        Assert.Equal("too_thin", v.Status);
        Assert.Contains("Pick another token", v.Message);
    }

    [Fact]
    public async Task Inflated_pool_against_unknown_asset_is_ignored()
    {
        // A "MONERO / SOL"-style pool: huge reported reserve, paired with a non-routing asset.
        var (checker, _) = Make(Fake.Pools(
            Fake.Pool(Token, Junk, 1_900_000_000m, 3_000_000m, 90, 90),
            Fake.Pool(Token, Sol, 5_000m, 1_000m, 30, 30)));
        var v = await checker.CheckAsync(Token, 4m, default);
        Assert.False(v.Ok);                       // only the $5k SOL pool counts -> below the $10k minimum
        Assert.Equal(5_000m, v.DeepestPool!.EffectiveReserveUsd);
    }

    [Fact]
    public async Task Reserve_is_capped_by_volume()
    {
        // Paired with SOL but reports $50M liquidity on $10k/day volume: counted as 50 x 10k = $500k.
        var (checker, _) = Make(Fake.Pools(Fake.Pool(Token, Sol, 50_000_000m, 10_000m, 100, 100)));
        var v = await checker.CheckAsync(Token, 4m, default);
        Assert.True(v.Ok);
        Assert.Equal(500_000m, v.DeepestPool!.EffectiveReserveUsd);
        Assert.Equal(50_000_000m, v.DeepestPool.Pool.ReserveUsd);
    }

    [Fact]
    public async Task Pools_with_too_few_trades_are_ignored()
    {
        var (checker, _) = Make(Fake.Pools(Fake.Pool(Token, Usdc, 1_000_000m, 500_000m, 5, 5)));
        var v = await checker.CheckAsync(Token, 4m, default);
        Assert.False(v.Ok);
        Assert.Equal("no_pools", v.Status);
    }

    [Fact]
    public async Task Low_total_volume_is_inactive()
    {
        // $40k reserve, but capped at 50 x $900 = $45k... stays $40k; volume $900 < $1k minimum.
        var (checker, _) = Make(Fake.Pools(Fake.Pool(Token, Sol, 40_000m, 900m, 15, 15)));
        var v = await checker.CheckAsync(Token, 4m, default);
        Assert.False(v.Ok);
        Assert.Equal("inactive", v.Status);
    }

    [Fact]
    public async Task Unknown_token_has_no_pools()
    {
        var (checker, _) = Make("{}", HttpStatusCode.NotFound);
        var v = await checker.CheckAsync(Token, 4m, default);
        Assert.False(v.Ok);
        Assert.Equal("no_pools", v.Status);
    }

    [Fact]
    public async Task Api_key_is_sent_as_pro_header_not_in_url()
    {
        var (checker, handler) = Make(Fake.Pools(Fake.Pool(Token, Sol, 200_000m, 300_000m, 6000, 6000)));
        await checker.CheckAsync(Token, 4m, default);
        var req = Assert.Single(handler.Requests);
        Assert.Equal("test-key", req.Headers.GetValues("x-cg-pro-api-key").Single());
        Assert.DoesNotContain("test-key", req.RequestUri!.ToString());
        Assert.StartsWith("https://pro-api.coingecko.com/api/v3/onchain/networks/solana/tokens/", req.RequestUri.ToString());
    }
}
