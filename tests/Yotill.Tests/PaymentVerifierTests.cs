using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Yotill.Data;
using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Tests;

public class PaymentVerifierTests
{
    private const string Usdc = SolanaTokens.UsdcMint;
    private const string Sig = "5VERv8NMvzbJMEkV8xnrLkEaWRtSz9CosKDYjCJjBRnbJLgp8uirBgmQpjKhoR4tjF3ZpRzrFmBV6UjKdiSZkQUW";

    private sealed record Ctx(PaymentService Pay, PaymentVerifier Verifier, YotillDbContext Db, Invoice Invoice, FakeRpcHandler Rpc);

    private static async Task<Ctx> MakeAsync()
    {
        var rig = PaymentQuoteServiceTests.Make();
        rig.Rpc.Tokens[Usdc] = ("10000000", 6);
        var db = new YotillDbContext(new DbContextOptionsBuilder<YotillDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var invoice = PaymentQuoteServiceTests.MakeInvoice(3.663004m);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var pay = new PaymentService(db, rig.Svc, rig.JupClient, rig.RpcClient, clock, NullLogger<PaymentService>.Instance);
        var verifier = new PaymentVerifier(db, rig.RpcClient, clock, NullLogger<PaymentVerifier>.Instance);
        return new Ctx(pay, verifier, db, invoice, rig.Rpc);
    }

    private static string Sign(string b64)
    {
        var bytes = Convert.FromBase64String(b64);
        for (var i = 1; i <= 64; i++) bytes[i] = 7;
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Prepares + submits a direct USDC payment; returns the signed wire tx and the signature recorded.</summary>
    private static async Task<(string Wire, string Signature)> PayAsync(Ctx c)
    {
        var p = await c.Pay.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        var signed = Sign(p.TransactionBase64);
        var r = await c.Pay.SubmitAsync(c.Invoice, p.AttemptId, signed, default);
        return (signed, r.Signature!);
    }

    private static JsonNode TxResult(string wire, Invoice inv, string preRaw, string postRaw, JsonNode? err = null, string? mint = null, string? owner = null)
    {
        SolanaTransaction.TryParse(wire, out var tx);
        var idx = Array.IndexOf(tx.StaticAccountKeys, inv.SettlementTokenAccount);
        JsonObject Bal(string raw) => new()
        {
            ["accountIndex"] = idx, ["mint"] = mint ?? Usdc, ["owner"] = owner ?? inv.SettlementWallet,
            ["uiTokenAmount"] = new JsonObject { ["amount"] = raw, ["decimals"] = 6 },
        };
        return new JsonObject
        {
            ["blockTime"] = 1765000000,
            ["transaction"] = new JsonArray(wire, "base64"),
            ["meta"] = new JsonObject
            {
                ["err"] = err,
                ["preTokenBalances"] = preRaw == "none" ? new JsonArray() : new JsonArray(Bal(preRaw)),
                ["postTokenBalances"] = new JsonArray(Bal(postRaw)),
            },
        };
    }

    [Fact]
    public async Task Confirms_when_merchant_ata_receives_full_amount()
    {
        var c = await MakeAsync();
        var (wire, sig) = await PayAsync(c);
        c.Rpc.Transactions[sig] = TxResult(wire, c.Invoice, "none", "3663004");   // ATA created in this tx

        var r = await c.Verifier.VerifyAsync(c.Invoice, default);
        Assert.Equal(InvoiceStatus.Confirmed, r.Status);
        Assert.Equal(3.663004m, c.Invoice.UsdcReceived);
        Assert.Equal(sig, c.Invoice.TxSignature);
        Assert.NotNull(c.Invoice.ConfirmedAt);

        // Idempotent: verifying again changes nothing.
        var again = await c.Verifier.VerifyAsync(c.Invoice, default);
        Assert.Equal(InvoiceStatus.Confirmed, again.Status);
    }

    /// <summary>Phantom's signAndSendTransaction may add instructions: the landed bytes differ from what Yotill issued.</summary>
    private static async Task<(string Wire, string Signature, PreparedPayment P)> WalletSendsModifiedAsync(Ctx c)
    {
        var p = await c.Pay.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        var bytes = Convert.FromBase64String(Sign(p.TransactionBase64));
        bytes[^1] ^= 0x5A;                                   // the wallet changed the message
        var wire = Convert.ToBase64String(bytes);
        var sig = Base58.Encode(bytes.AsSpan(1, 64));
        var r = await c.Pay.RecordWalletSentAsync(c.Invoice, p.AttemptId, sig, default);
        Assert.Equal("submitted", r.Status);
        Assert.Equal(InvoiceStatus.Submitted, c.Invoice.Status);
        return (wire, sig, p);
    }

    [Fact]
    public async Task Wallet_sent_modified_transaction_confirms_when_signature_payer_time_and_amount_match()
    {
        var c = await MakeAsync();
        var (wire, sig, _) = await WalletSendsModifiedAsync(c);
        var tx = TxResult(wire, c.Invoice, "0", "3663004");
        tx["blockTime"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        c.Rpc.Transactions[sig] = tx;

        var r = await c.Verifier.VerifyAsync(c.Invoice, default);
        Assert.Equal(InvoiceStatus.Confirmed, r.Status);
        Assert.Equal(sig, c.Invoice.TxSignature);
    }

    [Fact]
    public async Task Wallet_sent_transaction_that_landed_before_the_quote_is_rejected()
    {
        var c = await MakeAsync();
        var (wire, sig, _) = await WalletSendsModifiedAsync(c);
        c.Rpc.Transactions[sig] = TxResult(wire, c.Invoice, "0", "3663004");   // blockTime long before the attempt
        Assert.Equal(InvoiceStatus.Failed, (await c.Verifier.VerifyAsync(c.Invoice, default)).Status);
        Assert.Null(c.Invoice.TxSignature);
    }

    [Fact]
    public async Task Wallet_sent_rejects_a_malformed_signature()
    {
        var c = await MakeAsync();
        var p = await c.Pay.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        await Assert.ThrowsAsync<PaymentException>(() => c.Pay.RecordWalletSentAsync(c.Invoice, p.AttemptId, "not-a-signature", default));
        Assert.NotEqual(InvoiceStatus.Submitted, c.Invoice.Status);
    }

    [Fact]
    public async Task Fails_when_amount_is_short()
    {
        var c = await MakeAsync();
        var (wire, sig) = await PayAsync(c);
        c.Rpc.Transactions[sig] = TxResult(wire, c.Invoice, "1000000", "4663003");  // +3.663003, one unit short
        var r = await c.Verifier.VerifyAsync(c.Invoice, default);
        Assert.Equal(InvoiceStatus.Failed, r.Status);
        Assert.Null(c.Invoice.TxSignature);
    }

    [Fact]
    public async Task Fails_when_transaction_failed_on_chain()
    {
        var c = await MakeAsync();
        var (wire, sig) = await PayAsync(c);
        c.Rpc.Transactions[sig] = TxResult(wire, c.Invoice, "0", "0", err: new JsonObject { ["InstructionError"] = new JsonArray(3, "Custom") });
        Assert.Equal(InvoiceStatus.Failed, (await c.Verifier.VerifyAsync(c.Invoice, default)).Status);
    }

    [Fact]
    public async Task Ignores_wrong_mint_and_wrong_owner()
    {
        var c = await MakeAsync();
        var (wire, sig) = await PayAsync(c);
        c.Rpc.Transactions[sig] = TxResult(wire, c.Invoice, "0", "3663004", mint: SolanaTokens.UsdtMint);
        Assert.Equal(InvoiceStatus.Failed, (await c.Verifier.VerifyAsync(c.Invoice, default)).Status);

        var c2 = await MakeAsync();
        var (wire2, sig2) = await PayAsync(c2);
        c2.Rpc.Transactions[sig2] = TxResult(wire2, c2.Invoice, "0", "3663004", owner: PaymentQuoteServiceTests.Payer);
        Assert.Equal(InvoiceStatus.Failed, (await c2.Verifier.VerifyAsync(c2.Invoice, default)).Status);
    }

    [Fact]
    public async Task Fails_when_landed_message_is_not_the_one_issued()
    {
        var c = await MakeAsync();
        var (wire, sig) = await PayAsync(c);
        var bytes = Convert.FromBase64String(wire); bytes[^1] ^= 1;
        c.Rpc.Transactions[sig] = TxResult(Convert.ToBase64String(bytes), c.Invoice, "0", "3663004");
        Assert.Equal(InvoiceStatus.Failed, (await c.Verifier.VerifyAsync(c.Invoice, default)).Status);
    }

    [Fact]
    public async Task Not_found_stays_submitted_until_blockhash_expires()
    {
        var c = await MakeAsync();
        await PayAsync(c);                         // fake blockhash lastValidBlockHeight = 100
        c.Rpc.BlockHeight = 110;                   // within margin: never guess
        Assert.Equal(InvoiceStatus.Submitted, (await c.Verifier.VerifyAsync(c.Invoice, default)).Status);
        c.Rpc.BlockHeight = 200;                   // expired: can never land
        var r = await c.Verifier.VerifyAsync(c.Invoice, default);
        Assert.Equal(InvoiceStatus.Failed, r.Status);
        Assert.True(PaymentService.IsPayable(c.Invoice.Status));
    }

    [Fact]
    public async Task Same_signature_cannot_confirm_two_invoices()
    {
        var c = await MakeAsync();
        var (wire, sig) = await PayAsync(c);
        c.Rpc.Transactions[sig] = TxResult(wire, c.Invoice, "0", "3663004");
        Assert.Equal(InvoiceStatus.Confirmed, (await c.Verifier.VerifyAsync(c.Invoice, default)).Status);

        // A second invoice pointing at the same signature (e.g. a replayed submit) must not confirm.
        var other = PaymentQuoteServiceTests.MakeInvoice(3.663004m);
        other.Status = InvoiceStatus.Submitted;
        c.Db.Invoices.Add(other);
        c.Db.PaymentAttempts.Add(new PaymentAttempt
        {
            Id = Guid.NewGuid(), InvoiceId = other.Id, Kind = "direct_usdc", PayerWallet = PaymentQuoteServiceTests.Payer,
            InputMint = Usdc, InAmountRaw = "3663004", MinUsdcRaw = "3663004", Status = AttemptStatus.Submitted,
            MessageHash = c.Db.PaymentAttempts.First(a => a.InvoiceId == c.Invoice.Id).MessageHash,
        });
        await c.Db.SaveChangesAsync();
        c.Rpc.AddressSignatures.Add(sig);
        var r = await c.Verifier.VerifyAsync(other, default);
        Assert.NotEqual(InvoiceStatus.Confirmed, r.Status);
    }

    [Fact]
    public async Task Gasless_swap_signature_is_found_by_message_hash()
    {
        var c = await MakeAsync();
        var (wire, sig) = await PayAsync(c);
        c.Invoice.TxSignature = null;              // as if the fee payer (Jupiter) signed and we never learned the signature
        await c.Db.SaveChangesAsync();
        c.Rpc.AddressSignatures.Add(Sig);
        c.Rpc.Transactions[Sig] = TxResult(wire, c.Invoice, "0", "3663004");
        var r = await c.Verifier.VerifyAsync(c.Invoice, default);
        Assert.Equal(InvoiceStatus.Confirmed, r.Status);
        Assert.Equal(Sig, c.Invoice.TxSignature);
    }
}
