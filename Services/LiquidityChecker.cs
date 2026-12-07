using Microsoft.Extensions.Options;

namespace Yotill.Services;

public sealed record PoolSummary(
    string Address, string Name, string? Dex,
    string? BaseToken, string? QuoteToken,   // mint addresses
    decimal ReserveUsd, decimal Volume24hUsd, int Trades24h);

/// <summary>A pool that passed the filters, with the liquidity we are willing to count for it.</summary>
public sealed record UsablePool(PoolSummary Pool, decimal EffectiveReserveUsd);

public sealed record LiquidityVerdict(
    bool Ok,
    string Status,              // ok | too_thin | no_pools | inactive
    string Message,             // plain words for the customer
    decimal PaymentUsd,
    decimal? EstimatedPriceImpactPercent,
    UsablePool? DeepestPool,
    decimal TotalReserveUsd,
    decimal TotalVolume24hUsd,
    int PoolCount);

/// <summary>
/// Decides whether a token has enough onchain liquidity to be swapped to USDC for a given payment.
/// Uses CoinGecko "top pools by token address" data. The estimate is deliberately conservative:
/// it assumes the whole payment goes through the single deepest pool (a real router can split it).
/// </summary>
public sealed class LiquidityChecker(CoinGeckoService cg, IOptions<LiquidityOptions> options)
{
    private readonly LiquidityOptions _o = options.Value;

    public async Task<LiquidityVerdict> CheckAsync(string token, decimal paymentUsd, CancellationToken ct)
    {
        if (SolanaTokens.IsUsdc(token))
            return new LiquidityVerdict(true, "ok", "Paying in USDC: no swap needed.", paymentUsd, 0m, null, 0m, 0m, 0);

        IReadOnlyList<PoolSummary> pools;
        try
        {
            pools = await cg.GetSolanaTokenPoolsAsync(token, ct);
        }
        catch (CoinGeckoException ex) when (ex.StatusCode == 404)
        {
            pools = [];
        }
        // Count only pools that (a) pair the token with SOL/USDC/USDT, i.e. a real route to USDC,
        // and (b) actually trade. Cap each pool's counted liquidity by its volume so a pool with a
        // mispriced token (huge reported reserve, little trading) can't make a token look safe.
        var usable = pools
            .Where(p => p.ReserveUsd > 0 && p.Trades24h >= _o.MinPoolTrades24h && PairsWithRoutingAsset(p, token))
            .Select(p => new UsablePool(p, Math.Min(p.ReserveUsd, p.Volume24hUsd * _o.MaxReserveToVolumeRatio)))
            .Where(u => u.EffectiveReserveUsd > 0)
            .ToList();
        if (usable.Count == 0)
            return new LiquidityVerdict(false, "no_pools",
                "This token has no active trading pools we can use. Pick another token.", paymentUsd, null, null, 0m, 0m, 0);

        var deepest = usable.MaxBy(u => u.EffectiveReserveUsd)!;
        var totalReserve = usable.Sum(u => u.EffectiveReserveUsd);
        var totalVolume = usable.Sum(u => u.Pool.Volume24hUsd);

        // Constant-product approximation: selling X into a pool with reserve R (both sides, in USD)
        // moves the price by roughly X / (R/2) = 2X/R.
        var impact = Math.Round(2m * paymentUsd / deepest.EffectiveReserveUsd * 100m, 3);

        LiquidityVerdict Verdict(bool ok, string status, string msg) =>
            new(ok, status, msg, paymentUsd, impact, deepest, Math.Round(totalReserve, 2), Math.Round(totalVolume, 2), usable.Count);

        if (deepest.EffectiveReserveUsd < _o.MinPoolReserveUsd)
            return Verdict(false, "too_thin", "This token has too little trading to swap safely. Pick another token.");
        if (totalVolume < _o.MinVolume24hUsd)
            return Verdict(false, "inactive", "This token has barely traded today, so its price may be wrong. Pick another token.");
        if (impact > _o.MaxPriceImpactPercent)
            return Verdict(false, "too_thin", "This payment is too big for this token's market. Pick another token or pay a smaller amount.");

        return Verdict(true, "ok", "Enough liquidity to swap this payment safely.");
    }

    private static bool PairsWithRoutingAsset(PoolSummary p, string token)
    {
        var other = string.Equals(p.BaseToken, token, StringComparison.Ordinal) ? p.QuoteToken
                  : string.Equals(p.QuoteToken, token, StringComparison.Ordinal) ? p.BaseToken
                  : null;
        return other is not null && SolanaTokens.RoutingAssets.Contains(other);
    }
}
