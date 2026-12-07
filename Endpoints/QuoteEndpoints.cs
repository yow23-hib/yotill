using System.Text.RegularExpressions;
using Yotill.Services;

namespace Yotill.Endpoints;

public static partial class QuoteEndpoints
{
    private const decimal MaxNgn = 100_000_000m; // ₦100m sanity cap for a single checkout

    [GeneratedRegex("^[1-9A-HJ-NP-Za-km-z]{32,44}$")] // Solana base58 address
    private static partial Regex SolanaAddress();

    public static IEndpointRouteBuilder MapQuoteEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/quote?ngn=5000&token=EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v
        app.MapGet("/api/quote", async (decimal? ngn, string? token, CoinGeckoService cg, CancellationToken ct) =>
        {
            if (ngn is null or <= 0 || ngn > MaxNgn)
                return Results.Problem("Enter a Naira amount between ₦1 and ₦100,000,000.", statusCode: 400, title: "Invalid amount");
            token = token?.Trim();
            if (string.IsNullOrEmpty(token) || !SolanaAddress().IsMatch(token))
                return Results.Problem("That doesn't look like a Solana token address.", statusCode: 400, title: "Invalid token");

            try
            {
                var fiatTask = cg.GetUsdcFiatRateAsync(ct);
                var priceTask = cg.GetSolanaTokenPriceAsync(token, ct);
                var fiat = await fiatTask;
                var price = await priceTask;
                if (price is null)
                    return Results.Problem("No price for this token. Pick another token.", statusCode: 404, title: "Token not priced");

                var usdcAmount = ngn.Value / fiat.UsdcInNgn;          // what the merchant receives
                var usdValue = usdcAmount * fiat.UsdcInUsd;
                var tokenAmount = usdValue / price.PriceUsd;          // what the customer pays (before swap slippage)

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
                    tokenAmount = Math.Round(tokenAmount, 9, MidpointRounding.ToPositiveInfinity),
                    rates = new
                    {
                        usdcInNgn = fiat.UsdcInNgn,
                        ngnPerUsd = Math.Round(fiat.UsdcInNgn / fiat.UsdcInUsd, 4),
                        fiatUpdatedAt = fiat.LastUpdated,
                    },
                    timestamp = DateTimeOffset.UtcNow,
                    refreshAfterSeconds = 10,
                    attribution = "Data by CoinGecko API",
                });
            }
            catch (CoinGeckoException ex)
            {
                return Results.Problem(ex.Message, statusCode: ex.StatusCode, title: "Price unavailable");
            }
        });

        return app;
    }
}
