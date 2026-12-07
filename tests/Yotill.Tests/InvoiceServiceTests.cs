using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Yotill.Data;
using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Tests;

public class InvoiceServiceTests
{
    // A keypair-generated (on-curve) address used as a stand-in merchant wallet.
    private const string Wallet = "MemoSq4gqABAXKb96qnH8TysNcWxMyWCqXgDLGmfcHr"; // keypair-generated (on-curve) stand-in wallet

    private static (InvoiceService Service, YotillDbContext Db, FakeTimeProvider Clock) Make(decimal ngnPerUsdc = 1365m)
    {
        var (cg, handler) = Fake.CoinGecko();
        handler.Routes["simple/price"] = (System.Net.HttpStatusCode.OK, Fake.FiatJson(ngnPerUsdc));
        var db = new YotillDbContext(new DbContextOptionsBuilder<YotillDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        return (new InvoiceService(db, cg, clock), db, clock);
    }

    [Fact]
    public async Task Creates_invoice_with_locked_usdc_rounded_up_and_merchant_ata()
    {
        var (svc, _, clock) = Make(1365m);
        var (merchant, token) = await svc.CreateMerchantAsync("Mama Put", Wallet, default);
        var inv = await svc.CreateInvoiceAsync(merchant, 5000m, "Jollof", 60, default);

        Assert.Equal(3.663004m, inv.UsdcAmount);            // 5000/1365 = 3.66300366... rounded UP
        Assert.Equal(1365m, inv.RateNgnPerUsdc);
        Assert.Equal(SolanaTokens.UsdcMint, inv.UsdcMint);
        Assert.Equal(SolanaAddress.GetAssociatedTokenAddress(Wallet, SolanaTokens.UsdcMint), inv.SettlementTokenAccount);
        Assert.Equal(clock.GetUtcNow().AddHours(1), inv.ExpiresAt);
        Assert.Equal(InvoiceStatus.Created, inv.Status);
        Assert.False(string.IsNullOrEmpty(token));
    }

    [Fact]
    public async Task Dashboard_token_is_stored_only_as_hash_and_finds_merchant()
    {
        var (svc, db, _) = Make();
        var (merchant, token) = await svc.CreateMerchantAsync("Shop", Wallet, default);
        Assert.NotEqual(token, merchant.DashboardTokenHash);
        Assert.DoesNotContain(db.Merchants, m => m.DashboardTokenHash == token);
        Assert.Equal(merchant.Id, (await svc.FindMerchantByTokenAsync(token, default))!.Id);
        Assert.Null(await svc.FindMerchantByTokenAsync(token + "x", default));
        Assert.Null(await svc.FindMerchantByTokenAsync("", default));
    }

    [Theory]
    [InlineData("not-a-wallet")]
    [InlineData(SolanaTokens.UsdcMint)]                          // token mint, not a wallet
    [InlineData("6oLj1d9659ryEm1daytQ32c9pg8LQCwUHvsGHMyn86K2")]  // a USDC token account (off-curve)
    public async Task Rejects_non_wallet_settlement_addresses(string wallet)
    {
        var (svc, _, _) = Make();
        await Assert.ThrowsAsync<InvoiceValidationException>(() => svc.CreateMerchantAsync("Shop", wallet, default));
    }

    [Theory]
    [InlineData(99, "x", 60)]           // below minimum
    [InlineData(100_000_001, "x", 60)]  // above maximum
    [InlineData(1000.555, "x", 60)]     // more than 2 decimals
    [InlineData(1000, "", 60)]          // no description
    [InlineData(1000, "x", 7)]          // expiry not offered
    public async Task Rejects_invalid_invoices(double ngn, string description, int expiry)
    {
        var (svc, _, _) = Make();
        var (merchant, _) = await svc.CreateMerchantAsync("Shop", Wallet, default);
        await Assert.ThrowsAsync<InvoiceValidationException>(() =>
            svc.CreateInvoiceAsync(merchant, (decimal)ngn, description, expiry, default));
    }

    [Fact]
    public async Task Unpaid_invoice_expires_after_its_time()
    {
        var (svc, _, clock) = Make();
        var (merchant, _) = await svc.CreateMerchantAsync("Shop", Wallet, default);
        var inv = await svc.CreateInvoiceAsync(merchant, 1000m, "x", 30, default);

        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(InvoiceStatus.Created, (await svc.GetInvoiceAsync(inv.Id, default))!.Status);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(InvoiceStatus.Expired, (await svc.GetInvoiceAsync(inv.Id, default))!.Status);
    }

    [Fact]
    public async Task Submitted_invoice_does_not_expire_while_payment_is_in_flight()
    {
        var (svc, db, clock) = Make();
        var (merchant, _) = await svc.CreateMerchantAsync("Shop", Wallet, default);
        var inv = await svc.CreateInvoiceAsync(merchant, 1000m, "x", 30, default);
        inv.Status = InvoiceStatus.Submitted;
        await db.SaveChangesAsync();

        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal(InvoiceStatus.Submitted, (await svc.GetInvoiceAsync(inv.Id, default))!.Status);
    }
}
