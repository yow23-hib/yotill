using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Yotill.Data;
using Yotill.Solana;

namespace Yotill.Services;

public sealed class PaymentException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed record PreparedPayment(Guid AttemptId, string TransactionBase64, DateTimeOffset ExpiresAt, PaymentQuote Quote);
public sealed record SubmitResult(string Status, string? Signature, string Message);

/// <summary>
/// Builds the transaction for an invoice (Jupiter swap with receiver = merchant, or a direct USDC transfer), records it,
/// and later submits the customer-signed copy after checking it is unmodified. It never marks an invoice paid:
/// that happens only in on-chain verification.
/// </summary>
public sealed class PaymentService(
    YotillDbContext db, PaymentQuoteService quotes, JupiterService jupiter, SolanaRpcClient rpc,
    TimeProvider clock, ILogger<PaymentService> log)
{
    public static readonly TimeSpan AttemptLifetime = TimeSpan.FromSeconds(60);

    public static bool IsPayable(InvoiceStatus s) => s is InvoiceStatus.Created or InvoiceStatus.AwaitingSignature or InvoiceStatus.Failed;

    public async Task<PreparedPayment> PrepareAsync(Invoice invoice, string inputMint, string payer, CancellationToken ct)
    {
        EnsurePayable(invoice);
        var quote = await quotes.QuoteAsync(invoice, inputMint, payer, ct);
        if (!quote.Eligible) throw new PaymentException(quote.Reason ?? "This token can't be used.", 422);

        string txBase64, messageHash;
        string? requestId = null;
        ulong? lastValid;
        if (quote.Kind == "direct_usdc")
        {
            (txBase64, messageHash, lastValid) = await BuildDirectUsdcAsync(invoice, payer, ulong.Parse(quote.InAmountRaw), ct);
        }
        else
        {
            var order = quote.Order ?? throw new PaymentException("No route from Jupiter. Try again.", 502);
            if (order.QuoteJson is null) throw new PaymentException("No route from Jupiter. Try again.", 502);
            (txBase64, lastValid) = await BuildSwapTransactionAsync(invoice, payer, order.QuoteJson, quote.Fees?.RentLamports > 0, ct);
            SolanaTransaction.TryParse(txBase64, out var jtx);
            messageHash = jtx.MessageHashHex;
        }

        var now = clock.GetUtcNow();
        var attempt = new PaymentAttempt
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            Kind = quote.Kind,
            PayerWallet = payer,
            InputMint = inputMint,
            InputSymbol = Trunc(quote.Symbol, 20),
            InAmountRaw = quote.InAmountRaw,
            InputDecimals = quote.Decimals,
            MinUsdcRaw = PaymentQuoteService.ToRaw(quote.MinUsdc, 6).ToString(),
            MessageHash = messageHash,
            JupiterRequestId = requestId,
            LastValidBlockHeight = lastValid,
            CreatedAt = now,
            ExpiresAt = now + AttemptLifetime,
        };
        db.PaymentAttempts.Add(attempt);
        invoice.Status = InvoiceStatus.AwaitingSignature;
        invoice.FailureReason = null;
        await db.SaveChangesAsync(ct);
        return new PreparedPayment(attempt.Id, txBase64, attempt.ExpiresAt, quote);
    }

    public async Task<SubmitResult> SubmitAsync(Invoice invoice, Guid attemptId, string signedBase64, CancellationToken ct)
    {
        var attempt = await db.PaymentAttempts.FirstOrDefaultAsync(a => a.Id == attemptId && a.InvoiceId == invoice.Id, ct)
            ?? throw new PaymentException("Unknown payment attempt.", 404);
        var now = clock.GetUtcNow();
        if (attempt.Status != AttemptStatus.Pending) throw new PaymentException("This payment was already sent.", 409);
        if (now > attempt.ExpiresAt) throw new PaymentException("This quote expired before it was signed. Get a fresh quote and try again.", 409);
        EnsurePayable(invoice);

        if (!SolanaTransaction.TryParse(signedBase64, out var tx))
            throw new PaymentException("That isn't a valid Solana transaction.");
        if (tx.MessageHashHex != attempt.MessageHash)
        {
            attempt.Status = AttemptStatus.Rejected;
            attempt.Error = "Signed transaction differs from the one issued.";
            await db.SaveChangesAsync(ct);
            throw new PaymentException("The signed transaction was changed, so it was not sent.", 422);
        }
        if (!tx.HasSignatureFrom(attempt.PayerWallet))
            throw new PaymentException("The transaction isn't signed by your wallet.", 422);

        // Lock the invoice BEFORE broadcasting, so a second attempt can't also be sent. RowVersion makes this race-safe.
        var knownSignature = tx.FeePayer == attempt.PayerWallet ? tx.FeePayerSignature : null; // gasless: Jupiter signs as fee payer later
        invoice.Status = InvoiceStatus.Submitted;
        invoice.SubmittedAt = now;
        invoice.PayerWallet = attempt.PayerWallet;
        invoice.PaidTokenMint = attempt.InputMint;
        invoice.PaidTokenSymbol = attempt.InputSymbol;
        invoice.PaidTokenAmount = WalletService.ToUi(System.Numerics.BigInteger.Parse(attempt.InAmountRaw), attempt.InputDecimals);
        invoice.TxSignature = knownSignature;
        invoice.FailureReason = null;
        attempt.Status = AttemptStatus.Submitted;
        attempt.Signature = knownSignature;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new PaymentException("Another payment for this invoice is already in progress.", 409); }
        catch (DbUpdateException) { throw new PaymentException("This transaction was already used for a payment.", 409); }

        try
        {
            string signature;
            if (attempt.Kind == "direct_usdc" || string.IsNullOrEmpty(attempt.JupiterRequestId))
            {
                signature = await rpc.SendTransactionAsync(signedBase64, ct);
            }
            else
            {
                using var res = await jupiter.ExecuteAsync(signedBase64, attempt.JupiterRequestId!, ct);
                var r = res.RootElement;
                var status = r.TryGetProperty("status", out var st) ? st.GetString() : null;
                signature = r.TryGetProperty("signature", out var sg) && sg.ValueKind == JsonValueKind.String ? sg.GetString() ?? "" : "";
                if (!string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase))
                {
                    var err = r.TryGetProperty("error", out var e) ? e.GetString() : null;
                    var code = r.TryGetProperty("code", out var c) ? c.ToString() : "?";
                    log.LogWarning("Jupiter execute failed for invoice {Invoice}: code {Code}", invoice.Id, code);
                    // Not landed (or failed on-chain): nothing was paid. Record it and let the customer retry.
                    await MarkFailedAsync(invoice, attempt, signature, $"Swap failed: {err ?? "unknown error"} (code {code}). No payment was taken.", ct);
                    return new SubmitResult("failed", NullIfEmpty(signature), "The swap didn't go through. Nothing was paid. You can try again.");
                }
            }

            if (!string.IsNullOrEmpty(signature))
            {
                invoice.TxSignature = signature;
                attempt.Signature = signature;
                await db.SaveChangesAsync(ct);
            }
            return new SubmitResult("submitted", NullIfEmpty(signature), "Sent. Verifying on the Solana blockchain…");
        }
        catch (JupiterException ex) when (ex.StatusCode == 422)
        {
            // Jupiter refused the request (e.g. expired order): it never reached the chain.
            await MarkFailedAsync(invoice, attempt, null, $"Jupiter refused the swap: {ex.Message}", ct);
            return new SubmitResult("failed", null, "The swap was refused. Nothing was paid. Get a fresh quote and try again.");
        }
        catch (SolanaRpcException ex) when (!ex.Transient)
        {
            // Rejected at preflight (e.g. insufficient funds): never reached the chain.
            await MarkFailedAsync(invoice, attempt, null, $"Solana rejected the transaction: {ex.Message}", ct);
            return new SubmitResult("failed", null, "Solana rejected the transaction. Nothing was paid. You can try again.");
        }
        catch (Exception ex) when (ex is SolanaRpcException or JupiterException or HttpRequestException or TaskCanceledException)
        {
            // Outcome unknown: the transaction may or may not land. Stay Submitted; verification decides, never a guess.
            log.LogWarning("Submit outcome unknown for invoice {Invoice}: {Error}", invoice.Id, ex.GetType().Name);
            return new SubmitResult("unknown", knownSignature, "We couldn't confirm the send. Don't pay again. We'll check the blockchain.");
        }
    }

    /// <summary>
    /// The customer's wallet signed AND sent the transaction itself (Phantom's signAndSendTransaction, which may add its
    /// own instructions, e.g. priority fees or safety checks). We only record the signature here; the invoice is marked
    /// paid solely by <see cref="PaymentVerifier"/>, which checks on-chain that this exact signature succeeded, was signed
    /// by the attempt's payer after the quote was issued, and delivered at least the invoice amount to the merchant.
    /// </summary>
    public async Task<SubmitResult> RecordWalletSentAsync(Invoice invoice, Guid attemptId, string signature, CancellationToken ct)
    {
        if (!Base58.TryDecode(signature, out var raw) || raw.Length != 64)
            throw new PaymentException("That isn't a valid transaction signature.");
        var attempt = await db.PaymentAttempts.FirstOrDefaultAsync(a => a.Id == attemptId && a.InvoiceId == invoice.Id, ct)
            ?? throw new PaymentException("Unknown payment attempt.", 404);

        // Idempotent: the page may retry after a network hiccup.
        if (attempt.Status == AttemptStatus.Submitted && attempt.Signature == signature)
            return new SubmitResult("submitted", signature, "Sent. Verifying on the Solana blockchain…");
        if (attempt.Status != AttemptStatus.Pending) throw new PaymentException("This payment was already sent.", 409);
        // No expiry check: the wallet has already broadcast it, so the chain decides. Only an invoice that can still be paid is accepted.
        if (invoice.Status == InvoiceStatus.Submitted) throw new PaymentException("A payment for this invoice is already being processed.", 409);
        EnsurePayable(invoice);

        var now = clock.GetUtcNow();
        invoice.Status = InvoiceStatus.Submitted;
        invoice.SubmittedAt = now;
        invoice.PayerWallet = attempt.PayerWallet;
        invoice.PaidTokenMint = attempt.InputMint;
        invoice.PaidTokenSymbol = attempt.InputSymbol;
        invoice.PaidTokenAmount = WalletService.ToUi(System.Numerics.BigInteger.Parse(attempt.InAmountRaw), attempt.InputDecimals);
        invoice.TxSignature = signature;
        invoice.FailureReason = null;
        attempt.Status = AttemptStatus.Submitted;
        attempt.Signature = signature;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new PaymentException("Another payment for this invoice is already in progress.", 409); }
        catch (DbUpdateException) { throw new PaymentException("This transaction was already used for a payment.", 409); }
        return new SubmitResult("submitted", signature, "Sent. Verifying on the Solana blockchain…");
    }

    private async Task MarkFailedAsync(Invoice invoice, PaymentAttempt attempt, string? signature, string reason, CancellationToken ct)
    {
        attempt.Status = AttemptStatus.Failed;
        attempt.Error = Truncate(reason);
        attempt.Signature = NullIfEmpty(signature) ?? attempt.Signature;
        invoice.Status = InvoiceStatus.Failed;
        invoice.FailureReason = Truncate(reason);
        invoice.TxSignature = null;   // a failed tx doesn't consume the invoice; keep the unique slot free
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Jupiter's swap transaction, paying the merchant's USDC account directly. The customer must be its only signer and
    /// fee payer (so their wallet can sign and send it). If the merchant's USDC account is missing, a CreateIdempotent
    /// instruction (paid by the customer) is inserted before the swap.
    /// </summary>
    private async Task<(string TxBase64, ulong? LastValid)> BuildSwapTransactionAsync(Invoice invoice, string payer, string quoteJson, bool createMerchantAta, CancellationToken ct)
    {
        string tx64; ulong? lastValid;
        try { (tx64, lastValid) = await jupiter.BuildSwapAsync(quoteJson, payer, invoice.SettlementTokenAccount, ct); }
        catch (JupiterException ex) { throw new PaymentException(ex.Message, ex.StatusCode); }

        if (!SolanaTransaction.TryParse(tx64, out var tx) || tx.IsVersioned || tx.FeePayer != payer || tx.NumRequiredSignatures != 1)
            throw new PaymentException("Jupiter returned an unexpected transaction.", 502);
        if (createMerchantAta)
        {
            var ix = LegacyTransactionBuilder.CreateAtaIdempotent(payer, invoice.SettlementTokenAccount, invoice.SettlementWallet, invoice.UsdcMint);
            var (bytes, _) = LegacyTransactionBuilder.InsertAfterComputeBudget(tx.Message, ix);
            if (bytes.Length > LegacyTransactionBuilder.MaxTransactionBytes)
                throw new PaymentException("This swap route is too large to also create the merchant's USDC account. Pay with SOL or USDC, or try again.", 422);
            tx64 = Convert.ToBase64String(bytes);
        }
        return (tx64, lastValid);
    }

    private async Task<(string TxBase64, string MessageHash, ulong LastValid)> BuildDirectUsdcAsync(Invoice invoice, string payer, ulong amount, CancellationToken ct)
    {
        // Pay from the payer's own USDC account that can cover the amount (prefer the associated one).
        var accounts = await rpc.GetTokenAccountsForMintAsync(payer, SolanaTokens.UsdcMint, ct);
        var payerAta = SolanaAddress.GetAssociatedTokenAddress(payer, SolanaTokens.UsdcMint);
        var source = accounts.Where(a => a.Amount >= amount).OrderByDescending(a => a.Address == payerAta).Select(a => a.Address).FirstOrDefault()
            ?? throw new PaymentException("No single USDC account in your wallet holds enough for this invoice.", 422);

        var (blockhash, lastValidHeight) = await rpc.GetLatestBlockhashAsync(ct);
        var ixs = new List<Instruction>
        {
            LegacyTransactionBuilder.SetComputeUnitLimit(60_000),
            LegacyTransactionBuilder.SetComputeUnitPrice(20_000),   // micro-lamports per CU: ~0.0000012 SOL priority fee
            LegacyTransactionBuilder.CreateAtaIdempotent(payer, invoice.SettlementTokenAccount, invoice.SettlementWallet, SolanaTokens.UsdcMint),
            LegacyTransactionBuilder.TransferChecked(source, SolanaTokens.UsdcMint, invoice.SettlementTokenAccount, payer, amount, 6),
            LegacyTransactionBuilder.Memo($"Yotill invoice {invoice.Id:N}", payer),
        };
        var (tx, message) = LegacyTransactionBuilder.Build(payer, blockhash, ixs);
        return (Convert.ToBase64String(tx), SolanaTransaction.MessageHash(message), lastValidHeight);
    }

    private static void EnsurePayable(Invoice invoice)
    {
        if (invoice.Status == InvoiceStatus.Expired) throw new PaymentException("This payment link has expired. Ask the merchant for a new one.", 409);
        if (invoice.Status == InvoiceStatus.Confirmed) throw new PaymentException("This invoice is already paid.", 409);
        if (invoice.Status == InvoiceStatus.Submitted) throw new PaymentException("A payment for this invoice is already being processed.", 409);
        if (!IsPayable(invoice.Status)) throw new PaymentException("This invoice can't be paid right now.", 409);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    private static string? Trunc(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
