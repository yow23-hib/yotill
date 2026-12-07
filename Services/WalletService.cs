using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Yotill.Solana;

namespace Yotill.Services;

public sealed record WalletToken(
    string Mint,            // wSOL mint for native SOL (Jupiter's convention)
    bool IsNative,
    string Symbol,
    string Name,
    string? ImageUrl,
    int Decimals,
    string RawAmount,       // integer base units, as a string (u64 can exceed JS number precision)
    decimal UiAmount,
    decimal? PriceUsd,
    decimal? ValueUsd);

public sealed class WalletService(SolanaRpcClient rpc, CoinGeckoService cg, IMemoryCache cache)
{
    public const string Token2022Program = "TokenzQdBNbLqP5VEhdkAS6EPFLC1PHnBqCXEpPxuEb";
    private const int SolDecimals = 9;

    /// <summary>SOL and SPL balances (both token programs) for a wallet, with CoinGecko symbol/price where known.</summary>
    public Task<IReadOnlyList<WalletToken>> GetBalancesAsync(string owner, CancellationToken ct) =>
        cache.GetOrCreateAsync($"wallet:{owner}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15);

            var solTask = rpc.GetBalanceLamportsAsync(owner, ct);
            var splTask = rpc.GetTokenAccountsByOwnerAsync(owner, SolanaAddress.TokenProgram, ct);
            var t22Task = rpc.GetTokenAccountsByOwnerAsync(owner, Token2022Program, ct);
            await Task.WhenAll(solTask, splTask, t22Task);

            // Sum balances per mint (a wallet can hold several accounts of one mint).
            var byMint = new Dictionary<string, (System.Numerics.BigInteger Raw, int Decimals)>(StringComparer.Ordinal);
            foreach (var acc in splTask.Result.Concat(t22Task.Result))
            {
                var info = acc?["account"]?["data"]?["parsed"]?["info"];
                var mint = info?["mint"]?.GetValue<string>();
                var amount = info?["tokenAmount"]?["amount"]?.GetValue<string>();
                var decimals = info?["tokenAmount"]?["decimals"]?.GetValue<int>() ?? 0;
                if (mint is null || amount is null || !System.Numerics.BigInteger.TryParse(amount, out var raw) || raw.IsZero) continue;
                byMint[mint] = byMint.TryGetValue(mint, out var cur) ? (cur.Raw + raw, decimals) : (raw, decimals);
            }

            var lamports = solTask.Result;
            var mints = byMint.Keys.Append(SolanaTokens.WrappedSolMint).Distinct().ToList();
            // Balances still show if CoinGecko is unavailable; they just lack names/prices.
            IReadOnlyDictionary<string, TokenInfo> meta;
            try { meta = await cg.GetSolanaTokensAsync(mints, ct); }
            catch (CoinGeckoException) { meta = new Dictionary<string, TokenInfo>(); }

            var list = new List<WalletToken>();
            if (lamports > 0)
                list.Add(Build(SolanaTokens.WrappedSolMint, true, lamports, SolDecimals, meta, "SOL", "Solana"));
            foreach (var (mint, (raw, dec)) in byMint)
                list.Add(Build(mint, false, raw, dec, meta, null, null));

            return (IReadOnlyList<WalletToken>)list
                .OrderByDescending(t => t.ValueUsd ?? -1m)
                .ThenBy(t => t.Symbol, StringComparer.OrdinalIgnoreCase)
                .ToList();
        })!;

    private static WalletToken Build(string mint, bool native, System.Numerics.BigInteger raw, int decimals,
        IReadOnlyDictionary<string, TokenInfo> meta, string? symbol, string? name)
    {
        meta.TryGetValue(mint, out var m);
        var ui = ToUi(raw, decimals);
        var price = m?.PriceUsd;
        return new WalletToken(
            mint, native,
            symbol ?? m?.Symbol ?? ShortMint(mint),
            name ?? m?.Name ?? "Unknown token",
            m?.ImageUrl,
            decimals,
            raw.ToString(CultureInfo.InvariantCulture),
            ui,
            price,
            price is { } p ? Math.Round(ui * p, 2) : null);
    }

    public static decimal ToUi(System.Numerics.BigInteger raw, int decimals)
    {
        // decimal holds 28-29 significant digits; clamp absurd balances instead of overflowing.
        var s = raw.ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
        var str = decimals == 0 ? s : s[..^decimals] + "." + s[^decimals..];
        return decimal.TryParse(str, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : decimal.MaxValue;
    }

    private static string ShortMint(string m) => $"{m[..4]}…{m[^4..]}";
}
