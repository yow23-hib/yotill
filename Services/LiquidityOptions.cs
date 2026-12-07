namespace Yotill.Services;

/// <summary>Thresholds for the "is this token safe to swap for this payment?" check. Bound from "Liquidity".</summary>
public sealed class LiquidityOptions
{
    public const string Section = "Liquidity";

    /// <summary>Largest acceptable estimated price impact on the deepest pool, in percent.</summary>
    public decimal MaxPriceImpactPercent { get; set; } = 2m;

    /// <summary>Deepest pool must hold at least this much liquidity (USD), whatever the payment size.</summary>
    public decimal MinPoolReserveUsd { get; set; } = 10_000m;

    /// <summary>Total 24h volume across the token's top pools must reach this (USD), to rule out dead pools.</summary>
    public decimal MinVolume24hUsd { get; set; } = 1_000m;

    /// <summary>A pool needs at least this many trades in 24h to count (filters stale or fake pools).</summary>
    public int MinPoolTrades24h { get; set; } = 20;

    /// <summary>
    /// Counted liquidity is capped at this multiple of the pool's 24h volume. A pool that reports
    /// huge liquidity but barely trades usually has a mispriced token inflating its reserve.
    /// </summary>
    public decimal MaxReserveToVolumeRatio { get; set; } = 50m;
}
