using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Endpoints;

public static class WalletEndpoints
{
    public static IEndpointRouteBuilder MapWalletEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/wallet/{owner}/balances : SOL + SPL (Token and Token-2022) balances, read via the server's RPC.
        app.MapGet("/api/wallet/{owner}/balances", async (string owner, WalletService wallets, CancellationToken ct) =>
        {
            if (!SolanaAddress.IsValid(owner))
                return Results.Problem("That is not a valid Solana wallet address.", statusCode: 400, title: "Invalid wallet");
            try
            {
                var tokens = await wallets.GetBalancesAsync(owner, ct);
                return Results.Ok(new { owner, tokens, attribution = "Data by CoinGecko API" });
            }
            catch (SolanaRpcException ex)
            {
                return Results.Problem(ex.Message, statusCode: ex.Transient ? 503 : 502, title: "Couldn't read wallet");
            }
        });
        return app;
    }
}
