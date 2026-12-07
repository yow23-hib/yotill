namespace Yotill.Services;

public static class SolanaTokens
{
    /// <summary>Native USDC mint on Solana mainnet. Paying in USDC needs no swap.</summary>
    public const string UsdcMint = "EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v";

    public const string WrappedSolMint = "So11111111111111111111111111111111111111112";
    public const string UsdtMint = "Es9vMFrzaCERmJfrF4H2FYD4KCoNkY11McCe8BenwNYB";

    /// <summary>Deep, trusted assets. A pool only counts toward liquidity if its other side is one of these.</summary>
    public static readonly IReadOnlySet<string> RoutingAssets = new HashSet<string>(StringComparer.Ordinal)
    {
        UsdcMint, WrappedSolMint, UsdtMint,
    };

    public static bool IsUsdc(string address) => string.Equals(address, UsdcMint, StringComparison.Ordinal);
}
