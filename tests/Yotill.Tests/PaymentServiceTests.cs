using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Yotill.Data;
using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Tests;

public class PaymentServiceTests
{
    private const string Usdc = SolanaTokens.UsdcMint;

    private sealed record Ctx(PaymentService Svc, YotillDbContext Db, Invoice Invoice, FakeRpcHandler Rpc, FakeTimeProvider Clock);

    private static async Task<Ctx> MakeAsync()
    {
        var rig = PaymentQuoteServiceTests.Make();
        rig.Rpc.Tokens[Usdc] = ("10000000", 6);  // payer holds 10 USDC
        var db = new YotillDbContext(new DbContextOptionsBuilder<YotillDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var invoice = PaymentQuoteServiceTests.MakeInvoice(3.663004m);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var svc = new PaymentService(db, rig.Svc, rig.JupClient, rig.RpcClient, clock, NullLogger<PaymentService>.Instance);
        return new Ctx(svc, db, invoice, rig.Rpc, clock);
    }

    private static string Sign(string unsignedBase64)
    {
        // Fill the payer's (fee payer, index 0) signature slot. Real ed25519 signatures are checked by the network.
        var bytes = Convert.FromBase64String(unsignedBase64);
        for (var i = 1; i <= 64; i++) bytes[i] = 7;
        return Convert.ToBase64String(bytes);
    }

    [Fact]
    public async Task Prepare_direct_usdc_builds_transfer_to_merchant_ata_for_exact_amount()
    {
        var c = await MakeAsync();
        var p = await c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);

        Assert.Equal(InvoiceStatus.AwaitingSignature, c.Invoice.Status);
        Assert.True(SolanaTransaction.TryParse(p.TransactionBase64, out var tx));
        Assert.False(tx.IsVersioned);
        Assert.Equal(PaymentQuoteServiceTests.Payer, tx.FeePayer);
        Assert.Equal(1, tx.NumRequiredSignatures);
        Assert.Contains(c.Invoice.SettlementTokenAccount, tx.StaticAccountKeys);
        // TransferChecked data: 0x0c, amount u64 LE (3,663,004), decimals 6
        var data = Convert.ToHexString(BitConverter.GetBytes(3_663_004UL));
        Assert.Contains("0C" + data + "06", Convert.ToHexString(tx.Message));
        var attempt = Assert.Single(c.Db.PaymentAttempts);
        Assert.Equal(tx.MessageHashHex, attempt.MessageHash);
    }

    [Fact]
    public async Task Submit_valid_signed_tx_marks_submitted_but_never_confirmed()
    {
        var c = await MakeAsync();
        var p = await c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        var r = await c.Svc.SubmitAsync(c.Invoice, p.AttemptId, Sign(p.TransactionBase64), default);

        Assert.Equal("submitted", r.Status);
        Assert.Equal(InvoiceStatus.Submitted, c.Invoice.Status);     // NOT Confirmed: only on-chain verification confirms
        Assert.NotNull(c.Invoice.TxSignature);
        Assert.Equal(r.Signature, c.Invoice.TxSignature);
        Assert.Single(c.Rpc.Sent);
    }

    [Fact]
    public async Task Submit_rejects_modified_transaction_and_sends_nothing()
    {
        var c = await MakeAsync();
        var p = await c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        var bytes = Convert.FromBase64String(Sign(p.TransactionBase64));
        bytes[^1] ^= 1;   // change one byte of the message (e.g. the memo / amount)
        var ex = await Assert.ThrowsAsync<PaymentException>(() => c.Svc.SubmitAsync(c.Invoice, p.AttemptId, Convert.ToBase64String(bytes), default));
        Assert.Equal(422, ex.StatusCode);
        Assert.Empty(c.Rpc.Sent);
        Assert.Equal(AttemptStatus.Rejected, c.Db.PaymentAttempts.Single().Status);
        Assert.NotEqual(InvoiceStatus.Submitted, c.Invoice.Status);
    }

    [Fact]
    public async Task Submit_rejects_unsigned_transaction()
    {
        var c = await MakeAsync();
        var p = await c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        var ex = await Assert.ThrowsAsync<PaymentException>(() => c.Svc.SubmitAsync(c.Invoice, p.AttemptId, p.TransactionBase64, default));
        Assert.Equal(422, ex.StatusCode);
        Assert.Empty(c.Rpc.Sent);
    }

    [Fact]
    public async Task Submit_after_attempt_expiry_is_refused()
    {
        var c = await MakeAsync();
        var p = await c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        c.Clock.Advance(PaymentService.AttemptLifetime + TimeSpan.FromSeconds(1));
        var ex = await Assert.ThrowsAsync<PaymentException>(() => c.Svc.SubmitAsync(c.Invoice, p.AttemptId, Sign(p.TransactionBase64), default));
        Assert.Equal(409, ex.StatusCode);
        Assert.Empty(c.Rpc.Sent);
    }

    [Fact]
    public async Task Same_attempt_cannot_be_submitted_twice_and_invoice_cannot_be_prepared_again()
    {
        var c = await MakeAsync();
        var p = await c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        await c.Svc.SubmitAsync(c.Invoice, p.AttemptId, Sign(p.TransactionBase64), default);
        await Assert.ThrowsAsync<PaymentException>(() => c.Svc.SubmitAsync(c.Invoice, p.AttemptId, Sign(p.TransactionBase64), default));
        await Assert.ThrowsAsync<PaymentException>(() => c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default));
        Assert.Single(c.Rpc.Sent);
    }

    [Fact]
    public async Task Preflight_rejection_marks_failed_and_frees_invoice_for_retry()
    {
        var c = await MakeAsync();
        c.Rpc.SendError = "Transaction simulation failed: insufficient funds";
        var p = await c.Svc.PrepareAsync(c.Invoice, Usdc, PaymentQuoteServiceTests.Payer, default);
        var r = await c.Svc.SubmitAsync(c.Invoice, p.AttemptId, Sign(p.TransactionBase64), default);

        Assert.Equal("failed", r.Status);
        Assert.Equal(InvoiceStatus.Failed, c.Invoice.Status);
        Assert.Null(c.Invoice.TxSignature);
        Assert.True(PaymentService.IsPayable(c.Invoice.Status));
    }

    [Fact]
    public void Create_account_instruction_is_inserted_after_compute_budget_and_roundtrips()
    {
        const string payer = PaymentQuoteServiceTests.Payer, owner = PaymentQuoteServiceTests.MerchantWallet;
        var ata = SolanaAddress.GetAssociatedTokenAddress(owner, SolanaTokens.UsdcMint);
        var blockhash = "4uQeVj5tqViQh7yWWGStvkEG1Zmhx6uasJtWCJziofM";
        var (_, msg) = LegacyTransactionBuilder.Build(payer, blockhash,
        [
            LegacyTransactionBuilder.SetComputeUnitLimit(200_000),
            LegacyTransactionBuilder.SetComputeUnitPrice(1000),
            LegacyTransactionBuilder.Memo("swap", payer),
        ]);

        var (tx, newMsg) = LegacyTransactionBuilder.InsertAfterComputeBudget(msg,
            LegacyTransactionBuilder.CreateAtaIdempotent(payer, ata, owner, SolanaTokens.UsdcMint));

        var (feePayer, bh, ixs) = LegacyTransactionBuilder.Decompile(newMsg);
        Assert.Equal(payer, feePayer);
        Assert.Equal(blockhash, bh);
        Assert.Equal([LegacyTransactionBuilder.ComputeBudgetProgram, LegacyTransactionBuilder.ComputeBudgetProgram,
            SolanaAddress.AssociatedTokenProgram, LegacyTransactionBuilder.MemoProgram], ixs.Select(i => i.ProgramId));
        Assert.Contains(ixs[2].Accounts, a => a.Address == ata && a.IsWritable && !a.IsSigner);
        Assert.True(SolanaTransaction.TryParse(tx, out var parsed));
        Assert.Equal(1, parsed.NumRequiredSignatures);
        Assert.Equal(payer, parsed.FeePayer);
    }

    [Fact]
    public void Legacy_builder_output_roundtrips_through_parser()
    {
        var payer = PaymentQuoteServiceTests.Payer;
        var (tx, message) = LegacyTransactionBuilder.Build(payer, Usdc,
        [
            LegacyTransactionBuilder.SetComputeUnitLimit(60_000),
            LegacyTransactionBuilder.TransferChecked(SolanaAddress.GetAssociatedTokenAddress(payer, Usdc), Usdc,
                SolanaAddress.GetAssociatedTokenAddress(PaymentQuoteServiceTests.MerchantWallet, Usdc), payer, 1, 6),
        ]);
        Assert.True(SolanaTransaction.TryParse(tx, out var parsed));
        Assert.Equal(payer, parsed.StaticAccountKeys[0]);
        Assert.Equal(SolanaTransaction.MessageHash(message), parsed.MessageHashHex);
        Assert.Null(parsed.FeePayerSignature);   // unsigned
        // header: 1 signer, 0 readonly signed, readonly unsigned = mint + 2 programs
        Assert.Equal(new byte[] { 1, 0, 3 }, message[..3]);
    }
}
