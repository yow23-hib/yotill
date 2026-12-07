using System.Text.RegularExpressions;
using Yotill.Services;

namespace Yotill.Endpoints;

public static partial class QuoteEndpoints
{
    private const decimal MaxNgn = 100_000_000m; // ₦100m sanity cap for a single checkout
    private const string Attribution = "Data by CoinGecko API";

    [GeneratedRegex("^[1-9A-HJ-NP-Za-km-z]{32,44}$")] // Solana base58 address
    private static partial Regex SolanaAddress();

    public static IEndpointRouteBuilder MapQuoteEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/quote?ngn=5000&token=<mint>
        // Price in NGN -> USD/USDC -> amount of the chosen token, plus the liquidity verdict.
        app.MapGet("/api/quote", async (decimal? ngn, string? token, CoinGeckoService cg, LiquidityChecker liquidity, CancellationToken ct) =>
        {
            if (Validate(ngn, ref token) is { } bad) return bad;
            try
            {
                var fiatTask = cg.GetUsdcFiatRateAsync(ct);
                var priceTask = cg.GetSolanaTokenPriceAsync(token!, ct);
                var fiat = await fiatTask;
                var price = await priceTask;
                if (price is null)
                    return Results.Problem("No price for this token. Pick another token.", statusCode: 404, title: "Token not priced");

                var usdcAmount = ngn!.Value / fiat.UsdcInNgn;   // what the merchant receives
                var usdValue = usdcAmount * fiat.UsdcInUsd;
                var isUsdc = SolanaTokens.IsUsdc(token!);
                // Paying in USDC needs no swap: the customer pays exactly what the merchant gets.
                var tokenAmount = isUsdc ? usdcAmount : usdValue / price.PriceUsd;
                var check = await liquidity.CheckAsync(token!, usdValue, ct);

                return Results.Ok(new
                {
                    ngn = ngn.Value,
                    usdValue = Math.Round(usdValue, 6),
                    usdcAmount = Math.Round(usdcAmount, 6, MidpointRounding.ToPositiveInfinity),
                    token = new
                    {
                        address = price.Address,
                        network = CoinGeckoService.Network,
                        priceUsd = price.PriceUsd,
                        totalReserveUsd = price.TotalReserveUsd is { } r ? Math.Round(r, 2) : (decimal?)null,
                    },
                    tokenAmount = Math.Round(tokenAmount, isUsdc ? 6 : 9, MidpointRounding.ToPositiveInfinity),
                    swapNeeded = !isUsdc,
                    canPay = check.Ok,
                    liquidity = ToDto(check),
                    rates = new
                    {
                        usdcInNgn = fiat.UsdcInNgn,
                        ngnPerUsd = Math.Round(fiat.UsdcInNgn / fiat.UsdcInUsd, 4),
                        fiatUpdatedAt = fiat.LastUpdated,
                    },
                    timestamp = DateTimeOffset.UtcNow,
                    refreshAfterSeconds = 10,
                    attribution = Attribution,
                });
            }
            catch (CoinGeckoException ex)
            {
                return Results.Problem(ex.Message, statusCode: ex.StatusCode, title: "Price unavailable");
            }
        });

        // GET /api/liquidity-check?ngn=5000&token=<mint>
        // Can this token be swapped to USDC for this payment without a bad price?
        app.MapGet("/api/liquidity-check", async (decimal? ngn, string? token, CoinGeckoService cg, LiquidityChecker liquidity, CancellationToken ct) =>
        {
            if (Validate(ngn, ref token) is { } bad) return bad;
            try
            {
                var fiat = await cg.GetUsdcFiatRateAsync(ct);
                var usdValue = ngn!.Value / fiat.UsdcInNgn * fiat.UsdcInUsd;
                var check = await liquidity.CheckAsync(token!, usdValue, ct);
                return Results.Ok(new
                {
                    ngn = ngn.Value,
                    token,
                    network = CoinGeckoService.Network,
                    liquidity = ToDto(check),
                    timestamp = DateTimeOffset.UtcNow,
                    attribution = Attribution,
                });
            }
            catch (CoinGeckoException ex)
            {
                return Results.Problem(ex.Message, statusCode: ex.StatusCode, title: "Liquidity unavailable");
            }
        });

        return app;
    }

    private static IResult? Validate(decimal? ngn, ref string? token)
    {
        if (ngn is null or <= 0 || ngn > MaxNgn)
            return Results.Problem("Enter a Naira amount between ₦1 and ₦100,000,000.", statusCode: 400, title: "Invalid amount");
        token = token?.Trim();
        if (string.IsNullOrEmpty(token) || !SolanaAddress().IsMatch(token))
            return Results.Problem("That doesn't look like a Solana token address.", statusCode: 400, title: "Invalid token");
        return null;
    }

    private static object ToDto(LiquidityVerdict v) => new
    {
        ok = v.Ok,
        status = v.Status,
        message = v.Message,
        paymentUsd = Math.Round(v.PaymentUsd, 6),
        estimatedPriceImpactPercent = v.EstimatedPriceImpactPercent,
        deepestPool = v.DeepestPool is { } u ? new
        {
            address = u.Pool.Address,
            name = u.Pool.Name,
            dex = u.Pool.Dex,
            reserveUsd = Math.Round(u.EffectiveReserveUsd, 2),       // what we count
            reportedReserveUsd = Math.Round(u.Pool.ReserveUsd, 2),   // what CoinGecko reports
            volume24hUsd = Math.Round(u.Pool.Volume24hUsd, 2),
            trades24h = u.Pool.Trades24h,
        } : null,
        totalReserveUsd = v.TotalReserveUsd,
        totalVolume24hUsd = v.TotalVolume24hUsd,
        poolCount = v.PoolCount,
    };
}
