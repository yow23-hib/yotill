using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Data;

public sealed class InvoiceValidationException(string message) : Exception(message);

public sealed class InvoiceService(YotillDbContext db, CoinGeckoService cg, TimeProvider clock)
{
    public const decimal MinNgn = 100m;
    public const decimal MaxNgn = 100_000_000m;
    public static readonly int[] ExpiryChoicesMinutes = [30, 60, 24 * 60];

    // ---------- merchants ----------

    /// <summary>Creates a merchant and returns the secret dashboard token (shown once, stored only as a hash).</summary>
    public async Task<(Merchant Merchant, string DashboardToken)> CreateMerchantAsync(string? name, string? wallet, CancellationToken ct)
    {
        name = name?.Trim() ?? "";
        wallet = wallet?.Trim() ?? "";
        if (name.Length is < 2 or > 80) throw new InvoiceValidationException("Business name must be 2 to 80 characters.");
        ValidateSettlementWallet(wallet);

        var token = NewSecretToken();
        var merchant = new Merchant
        {
            Id = Guid.NewGuid(),
            Name = name,
            SettlementWallet = wallet,
            DashboardTokenHash = HashToken(token),
            CreatedAt = clock.GetUtcNow(),
        };
        db.Merchants.Add(merchant);
        await db.SaveChangesAsync(ct);
        return (merchant, token);
    }

    public Task<Merchant?> FindMerchantByTokenAsync(string? token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return Task.FromResult<Merchant?>(null);
        var hash = HashToken(token);
        return db.Merchants.FirstOrDefaultAsync(m => m.DashboardTokenHash == hash, ct);
    }

    // ---------- invoices ----------

    public async Task<Invoice> CreateInvoiceAsync(Merchant merchant, decimal ngnAmount, string? description, int expiryMinutes, CancellationToken ct)
    {
        description = description?.Trim() ?? "";
        if (ngnAmount < MinNgn || ngnAmount > MaxNgn)
            throw new InvoiceValidationException($"Amount must be between ₦{MinNgn:N0} and ₦{MaxNgn:N0}.");
        if (decimal.Round(ngnAmount, 2) != ngnAmount)
            throw new InvoiceValidationException("Amount can have at most 2 decimal places.");
        if (description.Length is < 1 or > 200)
            throw new InvoiceValidationException("Add a short description (up to 200 characters).");
        if (!ExpiryChoicesMinutes.Contains(expiryMinutes))
            throw new InvoiceValidationException("Pick a valid expiry.");
        ValidateSettlementWallet(merchant.SettlementWallet);

        // Lock the USDC amount now from CoinGecko's live NGN rate. Round UP so the merchant is never short.
        var fiat = await cg.GetUsdcFiatRateAsync(ct);
        var usdc = Math.Round(ngnAmount / fiat.UsdcInNgn, 6, MidpointRounding.ToPositiveInfinity);
        if (usdc < 0.01m) throw new InvoiceValidationException("Amount is too small.");

        var now = clock.GetUtcNow();
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            MerchantId = merchant.Id,
            MerchantName = merchant.Name,
            Description = description,
            SettlementWallet = merchant.SettlementWallet,
            SettlementTokenAccount = SolanaAddress.GetAssociatedTokenAddress(merchant.SettlementWallet, SolanaTokens.UsdcMint),
            UsdcMint = SolanaTokens.UsdcMint,
            NgnAmount = ngnAmount,
            UsdcAmount = usdc,
            RateNgnPerUsdc = fiat.UsdcInNgn,
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(expiryMinutes),
            Status = InvoiceStatus.Created,
        };
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync(ct);
        return invoice;
    }

    /// <summary>Loads an invoice and marks it Expired if its time has passed (and it isn't paid or in flight).</summary>
    public async Task<Invoice?> GetInvoiceAsync(Guid id, CancellationToken ct)
    {
        var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == id, ct);
        if (invoice is not null && invoice.IsExpired(clock.GetUtcNow()))
        {
            invoice.Status = InvoiceStatus.Expired;
            await db.SaveChangesAsync(ct);
        }
        return invoice;
    }

    public async Task<List<Invoice>> ListInvoicesAsync(Merchant merchant, CancellationToken ct)
    {
        var list = await db.Invoices.Where(i => i.MerchantId == merchant.Id)
            .OrderByDescending(i => i.CreatedAt).Take(200).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var changed = false;
        foreach (var i in list.Where(i => i.IsExpired(now))) { i.Status = InvoiceStatus.Expired; changed = true; }
        if (changed) await db.SaveChangesAsync(ct);
        return list;
    }

    // ---------- helpers ----------

    public static void ValidateSettlementWallet(string wallet)
    {
        if (!SolanaAddress.IsValid(wallet))
            throw new InvoiceValidationException("That is not a valid Solana wallet address.");
        if (SolanaTokens.RoutingAssets.Contains(wallet) || wallet is SolanaAddress.TokenProgram or SolanaAddress.AssociatedTokenProgram)
            throw new InvoiceValidationException("That is a token or program address, not a wallet. Paste your wallet address.");
        if (!SolanaAddress.IsWalletAddress(wallet))
            throw new InvoiceValidationException("That address is not a normal wallet (it may be a token account). Paste your wallet address.");
    }

    public static string NewSecretToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
}
