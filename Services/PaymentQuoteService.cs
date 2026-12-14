using System.Numerics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Yotill.Data;
using Yotill.Solana;

namespace Yotill.Services;

public sealed class PaymentOptions
{
    public const string Section = "Payments";

    /// <summary>How long a quote is valid before the page must fetch a fresh one.</summary>
    public int QuoteTtlSeconds { get; set; } = 30;

    /// <summary>Reject if Jupiter's executable price is this much worse than CoinGecko's price.</summary>
    public decimal MaxPriceDeviationPercent { get; set; } = 5m;

    /// <summary>Extra input added to the CoinGecko estimate before asking Jupiter (covers small price moves).</summary>
    public decimal EstimateMarginPercent { get; set; } = 0.5m;

    /// <summary>If Jupiter's minimum output exceeds the invoice by more than this, re-quote a smaller input.</summary>
    public decimal MaxOvershootPercent { get; set; } = 0.5m;

    /// <summary>SOL kept back for network fees and rent when the customer pays with SOL (0.01 SOL).</summary>
    public long SolFeeReserveLamports { get; set; } = 10_000_000;

    /// <summary>Warn when the wallet has less SOL than this for fees (0.003 SOL).</summary>
    public long MinSolForFeesLamports { get; set; } = 3_000_000;
}

public sealed record QuoteFees(
    int JupiterFeeBps, string? JupiterFeeMint,
    long NetworkFeeLamports, string NetworkFeePaidBy,
    long RentLamports, string? RentPaidBy, string Note);

public sealed record PaymentQuote(
    bool Eligible,
    string? Reason,                 // plain-words reason when not eligible
    string Kind,                    // "direct_usdc" | "swap"
    string InputMint, string Symbol, int Decimals,
    string InAmountRaw, decimal InAmount,
    decimal RequiredUsdc,           // invoice amount (locked at creation)
    decimal ExpectedUsdc,           // what the route is expected to deliver
    decimal MinUsdc,                // guaranteed minimum after slippage (>= RequiredUsdc when eligible)
    decimal? PriceImpactPercent,
    decimal? CoinGeckoPriceUsd,
    decimal? PriceDeviationPercent, // Jupiter vs CoinGecko; positive = Jupiter worse
    LiquidityVerdict? Liquidity,
    QuoteFees? Fees,
    string? Router,
    decimal? PayerBalance,
    string? Warning,
    DateTimeOffset QuotedAt,
    DateTimeOffset ExpiresAt,
    [property: System.Text.Json.Serialization.JsonIgnore] JupiterOrder? Order = null);

/// <summary>
/// Builds the customer's quote for one invoice and one token, and decides eligibility.
/// CoinGecko: token price (estimate + sanity check) and liquidity verdict. Jupiter: the executable route.
/// </summary>
public sealed class PaymentQuoteService(
    CoinGeckoService cg, LiquidityChecker liquidity, JupiterService jupiter, WalletService wallets,
    SolanaRpcClient rpc, IMemoryCache cache, IOptions<PaymentOptions> options, IOptions<LiquidityOptions> liqOptions, TimeProvider clock)
{
    private readonly PaymentOptions _o = options.Value;
    private const int UsdcDecimals = 6;
    public const long AtaRentLamports = 2_039_280;    // rent-exempt minimum for a 165-byte token account
    public const long BaseSignatureFeeLamports = 5_000;

    public async Task<PaymentQuote> QuoteAsync(Invoice invoice, string inputMint, string payer, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var expires = now.AddSeconds(_o.QuoteTtlSeconds);
        var requiredRaw = ToRaw(invoice.UsdcAmount, UsdcDecimals);

        var tokens = await wallets.GetBalancesAsync(payer, ct);
        var held = tokens.FirstOrDefault(t => t.Mint == inputMint);
        var native = tokens.FirstOrDefault(t => t.IsNative);
        var lamports = native is null ? 0UL : ulong.Parse(native.RawAmount);
        var solWarning = inputMint != SolanaTokens.WrappedSolMint && lamports < (ulong)_o.MinSolForFeesLamports
            ? "Your wallet has very little SOL. You may need about 0.003 SOL for network fees." : null;

        PaymentQuote Reject(string reason, string kind = "swap", string symbol = "?", int decimals = 0, decimal? cgPrice = null, LiquidityVerdict? liq = null) =>
            new(false, reason, kind, inputMint, held?.Symbol ?? symbol, held?.Decimals ?? decimals, "0", 0m,
                invoice.UsdcAmount, 0m, 0m, null, cgPrice, null, liq, null, null, held?.UiAmount, solWarning, now, expires);

        if (payer == invoice.SettlementWallet)
            return Reject("This is the merchant's own wallet. Pay from a different wallet.");
        if (held is null)
            return Reject("This token isn't in your wallet.");

        // ---- Paying in USDC: direct transfer, no swap. ----
        if (SolanaTokens.IsUsdc(inputMint))
        {
            var ataExists = await MerchantAtaExistsAsync(invoice.SettlementTokenAccount, ct);
            var fees = new QuoteFees(0, null, BaseSignatureFeeLamports, "you", ataExists ? 0 : AtaRentLamports, ataExists ? null : "you",
                ataExists ? "Direct USDC transfer: no swap and no Yotill fee." : "Direct USDC transfer. The merchant's USDC account doesn't exist yet, so this payment also creates it (one-time Solana rent, about 0.002 SOL).");
            var bal = BigInteger.Parse(held.RawAmount);
            var ok = bal >= requiredRaw;
            return new PaymentQuote(ok, ok ? null : "You don't have enough USDC for this invoice.", "direct_usdc",
                inputMint, held.Symbol, UsdcDecimals, requiredRaw.ToString(), invoice.UsdcAmount,
                invoice.UsdcAmount, invoice.UsdcAmount, invoice.UsdcAmount, 0m, null, null, null, fees, null,
                held.UiAmount, solWarning, now, expires);
        }

        // ---- Swap path: CoinGecko price + liquidity gate first. ----
        var fiat = await cg.GetUsdcFiatRateAsync(ct);
        var price = await cg.GetSolanaTokenPriceAsync(inputMint, ct);
        if (price is null) return Reject("CoinGecko has no price for this token. Pick another token.");
        var paymentUsd = invoice.UsdcAmount * fiat.UsdcInUsd;
        var verdict = await liquidity.CheckAsync(inputMint, paymentUsd, ct);
        if (!verdict.Ok) return Reject(verdict.Message, cgPrice: price.PriceUsd, liq: verdict);

        var decimals = await GetMintDecimalsAsync(inputMint, held.Decimals, ct);

        // ---- Jupiter: find an input amount whose guaranteed minimum covers the invoice. ----
        var estimateUi = paymentUsd / price.PriceUsd * (1 + _o.EstimateMarginPercent / 100m);
        var inRaw = ToRaw(estimateUi, decimals);
        JupiterOrder order;
        try
        {
            order = await jupiter.GetQuoteAsync(inputMint, SolanaTokens.UsdcMint, (ulong)inRaw, ct);
            if (order.MinOutAmount == 0) return Reject("Jupiter couldn't route this token to USDC. Pick another token.", cgPrice: price.PriceUsd, liq: verdict);

            var minOut = new BigInteger(order.MinOutAmount);
            var tooLow = minOut < requiredRaw;
            var tooHigh = minOut * 1000 > requiredRaw * (1000 + (int)(_o.MaxOvershootPercent * 10));
            if (tooLow || tooHigh)
            {
                // Scale the input by required/minOut, plus 0.2% headroom, and ask once more.
                var scaled = inRaw * requiredRaw * 1002 / (minOut * 1000) + 1;
                var second = await jupiter.GetQuoteAsync(inputMint, SolanaTokens.UsdcMint, (ulong)scaled, ct);
                if (second.MinOutAmount >= requiredRaw) order = second;
                else if (tooLow) return Reject("The price moved while quoting. Try again.", cgPrice: price.PriceUsd, liq: verdict);
            }
        }
        catch (JupiterException ex)
        {
            return Reject(ex.Message, cgPrice: price.PriceUsd, liq: verdict);
        }

        var inUi = WalletService.ToUi(order.InAmount, decimals);
        var minUsdc = WalletService.ToUi(order.MinOutAmount, UsdcDecimals);
        var expUsdc = WalletService.ToUi(order.OutAmount, UsdcDecimals);

        // CoinGecko sanity check: Jupiter's effective price per token vs CoinGecko's.
        var jupPrice = minUsdc * fiat.UsdcInUsd / inUi;
        var deviation = Math.Round((price.PriceUsd - jupPrice) / price.PriceUsd * 100m, 2);

        // The customer's transaction also creates the merchant's USDC account if it doesn't exist yet.
        var swapAtaExists = await MerchantAtaExistsAsync(invoice.SettlementTokenAccount, ct);
        var swapFees = new QuoteFees(order.FeeBps, order.FeeMint,
            order.SignatureFeeLamports + order.PrioritizationFeeLamports, "you (at most)",
            swapAtaExists ? 0 : AtaRentLamports, swapAtaExists ? null : "you",
            $"Swap via Jupiter ({order.Router ?? "best route"}), straight into the merchant's USDC account. No Yotill fee. "
            + (swapAtaExists ? "" : "The merchant's USDC account doesn't exist yet, so this payment also creates it (one-time Solana rent, about 0.002 SOL). ")
            + "Your wallet shows the final network fee before you approve.");

        string? reason = null;
        if (order.PriceImpactPercent > liqOptions.Value.MaxPriceImpactPercent)
            reason = $"This swap would move the price {order.PriceImpactPercent:0.##}%. Pick another token or pay a smaller amount.";
        else if (deviation > _o.MaxPriceDeviationPercent)
            reason = $"Jupiter's price is {deviation:0.#}% worse than CoinGecko's market price. Pick another token.";
        else
        {
            var available = BigInteger.Parse(held.RawAmount);
            if (held.IsNative) available -= _o.SolFeeReserveLamports;
            if (available < order.InAmount)
                reason = held.IsNative
                    ? "You don't have enough SOL for this invoice (we keep 0.01 SOL back for network fees)."
                    : $"You don't have enough {held.Symbol} for this invoice.";
        }

        return new PaymentQuote(reason is null, reason, "swap",
            inputMint, held.Symbol, decimals, order.InAmount.ToString(), inUi,
            invoice.UsdcAmount, expUsdc, minUsdc,
            order.PriceImpactPercent, price.PriceUsd, deviation, verdict, swapFees, order.Router,
            held.UiAmount, solWarning, now, expires, order);
    }

    public Task<bool> MerchantAtaExistsAsync(string ata, CancellationToken ct) =>
        cache.GetOrCreateAsync($"ata:{ata}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            return await rpc.GetAccountInfoParsedAsync(ata, ct) is not null;
        });

    private Task<int> GetMintDecimalsAsync(string mint, int fallback, CancellationToken ct) =>
        cache.GetOrCreateAsync($"decimals:{mint}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
            if (mint == SolanaTokens.WrappedSolMint) return 9;
            var acc = await rpc.GetAccountInfoParsedAsync(mint, ct);
            return acc?["data"]?["parsed"]?["info"]?["decimals"]?.GetValue<int>() ?? fallback;
        });

    /// <summary>UI amount -> integer base units, rounded UP (never short the merchant).</summary>
    public static BigInteger ToRaw(decimal ui, int decimals)
    {
        var scaled = ui * Pow10(decimals);
        var floor = decimal.Floor(scaled);
        return new BigInteger(floor) + (scaled > floor ? 1 : 0);
    }

    private static decimal Pow10(int n) { var r = 1m; for (var i = 0; i < n; i++) r *= 10; return r; }
}
