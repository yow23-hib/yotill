using System.Numerics;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Yotill.Data;
using Yotill.Solana;

namespace Yotill.Services;

public sealed record VerificationResult(InvoiceStatus Status, string Detail);

/// <summary>
/// Independently verifies a submitted payment on Solana before an invoice is marked paid. Rules:
/// the transaction succeeded; its message is exactly one Yotill issued for this invoice; the merchant's USDC
/// token account (owned by the merchant wallet, USDC mint) gained at least the invoice amount; and the signature
/// is not attached to any other invoice. If the transaction can't be found, nothing is guessed: the invoice stays
/// Submitted until it is found, or until its blockhash has expired (then it can never land and is marked Failed).
/// Idempotent: safe to call any number of times.
/// </summary>
public sealed class PaymentVerifier(YotillDbContext db, SolanaRpcClient rpc, TimeProvider clock, ILogger<PaymentVerifier> log)
{
    private const int UsdcDecimals = 6;
    private const int ExpiryMarginBlocks = 20;

    public async Task<VerificationResult> VerifyAsync(Invoice invoice, CancellationToken ct)
    {
        if (invoice.Status != InvoiceStatus.Submitted)
            return new(invoice.Status, "Nothing to verify.");

        var attempts = await db.PaymentAttempts
            .Where(a => a.InvoiceId == invoice.Id && a.Status == AttemptStatus.Submitted)
            .OrderByDescending(a => a.CreatedAt).ToListAsync(ct);
        if (attempts.Count == 0) return new(invoice.Status, "No submitted attempt.");
        var issuedHashes = attempts.Select(a => a.MessageHash).ToHashSet(StringComparer.Ordinal);

        try
        {
            // 1. Locate the transaction.
            JsonNode? tx = null;
            string? signature = invoice.TxSignature;
            if (signature is not null)
                tx = await rpc.GetTransactionAsync(signature, ct);
            else
                (signature, tx) = await FindByMessageAsync(invoice, issuedHashes, ct);

            if (tx is null)
                return await HandleNotFoundAsync(invoice, attempts, ct);

            // 2. The landed message must be one we issued for THIS invoice (binds the tx to the invoice).
            //    Or, when the customer's wallet sent it itself (it may add instructions, so the bytes differ): the exact
            //    signature reported for one of this invoice's attempts, signed by that attempt's payer, landed after the quote.
            var wire = tx["transaction"]?[0]?.GetValue<string>();
            if (wire is null || !SolanaTransaction.TryParse(wire, out var parsed))
                return await FailAsync(invoice, attempts, signature, "The transaction on-chain is not the one issued for this invoice.", ct);
            var walletSent = issuedHashes.Contains(parsed.MessageHashHex) ? null : attempts.FirstOrDefault(a => a.Signature == signature);
            if (!issuedHashes.Contains(parsed.MessageHashHex) && !IsWalletSentMatch(walletSent, parsed, tx))
                return await FailAsync(invoice, attempts, signature, "The transaction on-chain is not the one issued for this invoice.", ct);

            // 3. It must have succeeded.
            var meta = tx["meta"];
            if (meta is null) return new(invoice.Status, "Transaction meta not available yet.");
            if (meta["err"] is not null && meta["err"]!.GetValueKind() != System.Text.Json.JsonValueKind.Null)
                return await FailAsync(invoice, attempts, signature, "The transaction failed on-chain. No payment was taken.", ct);

            // 4. Merchant USDC account must have received at least the invoice amount.
            var keys = parsed.StaticAccountKeys.ToList();
            foreach (var k in meta["loadedAddresses"]?["writable"] as JsonArray ?? []) keys.Add(k!.GetValue<string>());
            foreach (var k in meta["loadedAddresses"]?["readonly"] as JsonArray ?? []) keys.Add(k!.GetValue<string>());
            var received = MerchantDelta(meta, keys, invoice);
            var required = PaymentQuoteService.ToRaw(invoice.UsdcAmount, UsdcDecimals);
            if (received < required)
                return await FailAsync(invoice, attempts, signature,
                    $"Merchant received {WalletService.ToUi(received, UsdcDecimals)} USDC, less than the invoice's {invoice.UsdcAmount} USDC.", ct);

            // 5. One signature pays one invoice, once.
            if (await db.Invoices.AnyAsync(i => i.Id != invoice.Id && i.TxSignature == signature, ct))
                return await FailAsync(invoice, attempts, null, "This transaction was already used for another invoice.", ct);

            invoice.Status = InvoiceStatus.Confirmed;
            invoice.TxSignature = signature;
            invoice.UsdcReceived = WalletService.ToUi(received, UsdcDecimals);
            invoice.ConfirmedAt = tx["blockTime"] is JsonValue bt && bt.TryGetValue<long>(out var unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix) : clock.GetUtcNow();
            invoice.FailureReason = null;
            var winner = attempts.FirstOrDefault(a => a.MessageHash == parsed.MessageHashHex) ?? walletSent;
            if (winner is not null) winner.Signature = signature;
            await db.SaveChangesAsync(ct);
            log.LogInformation("Invoice {Invoice} confirmed on-chain", invoice.Id);
            return new(InvoiceStatus.Confirmed, $"Verified on-chain: merchant received {invoice.UsdcReceived} USDC.");
        }
        catch (SolanaRpcException ex)
        {
            // Unknown, not negative: keep Submitted and try again later.
            log.LogWarning("Verification RPC problem for {Invoice}: {Error}", invoice.Id, ex.Message);
            return new(invoice.Status, "Couldn't reach Solana to verify. Will retry.");
        }
        catch (DbUpdateException)
        {
            // Unique index on TxSignature: another invoice already holds this signature.
            db.ChangeTracker.Clear();
            return new(InvoiceStatus.Submitted, "Signature conflict; will re-check.");
        }
    }

    /// <summary>A wallet-sent transaction counts only if it is the attempt's reported signature, signed by its payer, after the quote.</summary>
    public static bool IsWalletSentMatch(PaymentAttempt? attempt, SolanaTransaction parsed, JsonNode tx)
    {
        if (attempt is null || !parsed.HasSignatureFrom(attempt.PayerWallet)) return false;
        if (tx["blockTime"] is JsonValue bt && bt.TryGetValue<long>(out var unix))
            return DateTimeOffset.FromUnixTimeSeconds(unix) >= attempt.CreatedAt.AddMinutes(-2);   // clock skew margin
        return true;
    }

    /// <summary>USDC gained by the invoice's settlement account in this transaction (post - pre, raw units).</summary>
    public static BigInteger MerchantDelta(JsonNode meta, IReadOnlyList<string> keys, Invoice invoice)
    {
        BigInteger Sum(string field)
        {
            BigInteger total = 0;
            foreach (var b in meta[field] as JsonArray ?? [])
            {
                var idx = b?["accountIndex"]?.GetValue<int>() ?? -1;
                if (idx < 0 || idx >= keys.Count || keys[idx] != invoice.SettlementTokenAccount) continue;
                if (b?["mint"]?.GetValue<string>() != invoice.UsdcMint) continue;
                if (b?["owner"]?.GetValue<string>() is { } owner && owner != invoice.SettlementWallet) continue;
                if (BigInteger.TryParse(b?["uiTokenAmount"]?["amount"]?.GetValue<string>(), out var amt)) total += amt;
            }
            return total;
        }
        return Sum("postTokenBalances") - Sum("preTokenBalances");
    }

    private async Task<(string?, JsonNode?)> FindByMessageAsync(Invoice invoice, HashSet<string> hashes, CancellationToken ct)
    {
        // Gasless Jupiter routes: the fee payer (Jupiter/market maker) signs last, so we learn the signature from the chain.
        var since = (invoice.SubmittedAt ?? invoice.CreatedAt).AddMinutes(-2).ToUnixTimeSeconds();
        var sigs = await rpc.GetSignaturesForAddressAsync(invoice.SettlementTokenAccount, 25, ct);
        foreach (var (sig, time) in sigs.Where(s => s.BlockTime is null || s.BlockTime >= since))
        {
            if (await db.Invoices.AnyAsync(i => i.TxSignature == sig && i.Id != invoice.Id, ct)) continue;
            var tx = await rpc.GetTransactionAsync(sig, ct);
            var wire = tx?["transaction"]?[0]?.GetValue<string>();
            if (wire is not null && SolanaTransaction.TryParse(wire, out var p) && hashes.Contains(p.MessageHashHex))
                return (sig, tx);
        }
        return (null, null);
    }

    private async Task<VerificationResult> HandleNotFoundAsync(Invoice invoice, List<PaymentAttempt> attempts, CancellationToken ct)
    {
        // Only conclude "it will never land" when every submitted attempt's blockhash has expired.
        var maxValid = attempts.Max(a => a.LastValidBlockHeight);
        if (maxValid is null) return new(invoice.Status, "Waiting for the transaction to appear on-chain.");
        var height = await rpc.GetBlockHeightAsync(ct);
        if (height <= maxValid.Value + ExpiryMarginBlocks)
            return new(invoice.Status, "Waiting for the transaction to appear on-chain.");
        return await FailAsync(invoice, attempts, null, "The transaction never landed on-chain (it expired). Nothing was paid.", ct);
    }

    private async Task<VerificationResult> FailAsync(Invoice invoice, List<PaymentAttempt> attempts, string? signature, string reason, CancellationToken ct)
    {
        foreach (var a in attempts) { a.Status = AttemptStatus.Failed; a.Error ??= reason; }
        invoice.Status = InvoiceStatus.Failed;
        invoice.FailureReason = reason;
        invoice.TxSignature = null;   // keep the unique slot for a real payment
        await db.SaveChangesAsync(ct);
        log.LogWarning("Invoice {Invoice} verification failed: {Reason} (sig {Sig})", invoice.Id, reason, signature);
        return new(InvoiceStatus.Failed, reason);
    }
}

/// <summary>Keeps verifying submitted invoices even if the customer closed the page.</summary>
public sealed class VerificationWorker(IServiceScopeFactory scopes, ILogger<VerificationWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<YotillDbContext>();
                var verifier = scope.ServiceProvider.GetRequiredService<PaymentVerifier>();
                var pending = await db.Invoices.Where(i => i.Status == InvoiceStatus.Submitted).OrderBy(i => i.SubmittedAt).Take(20).ToListAsync(stop);
                foreach (var inv in pending) await verifier.VerifyAsync(inv, stop);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Verification sweep failed: {Error}", ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(15), stop);
        }
    }
}
