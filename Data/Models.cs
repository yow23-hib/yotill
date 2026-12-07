using System.ComponentModel.DataAnnotations;

namespace Yotill.Data;

public enum InvoiceStatus
{
    Created,            // link shared, nobody has started paying
    AwaitingSignature,  // customer built a transaction and is being asked to sign it
    Submitted,          // customer's wallet returned a signature; not yet verified on-chain
    Confirmed,          // server verified the transaction on-chain (the only "paid" state)
    Failed,             // verified on-chain as failed / wrong, or rejected by verification
    Expired,            // passed ExpiresAt without a confirmed payment
}

/// <summary>A merchant identified only by a secret dashboard link (no login system).</summary>
public sealed class Merchant
{
    public Guid Id { get; set; }

    [MaxLength(80)] public required string Name { get; set; }

    /// <summary>Solana wallet (owner) that receives USDC.</summary>
    [MaxLength(44)] public required string SettlementWallet { get; set; }

    /// <summary>SHA-256 (hex) of the secret dashboard token. The token itself is never stored.</summary>
    [MaxLength(64)] public required string DashboardTokenHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public List<Invoice> Invoices { get; set; } = [];
}

/// <summary>
/// An NGN-priced invoice. Merchant name, settlement wallet/account and the USDC amount are copied
/// onto the invoice when it is created, so nothing the customer sends can change who gets paid or how much.
/// </summary>
public sealed class Invoice
{
    public Guid Id { get; set; }

    public Guid MerchantId { get; set; }
    public Merchant? Merchant { get; set; }

    [MaxLength(80)] public required string MerchantName { get; set; }
    [MaxLength(200)] public required string Description { get; set; }

    /// <summary>Merchant's wallet (owner).</summary>
    [MaxLength(44)] public required string SettlementWallet { get; set; }

    /// <summary>Merchant's USDC associated token account, derived from wallet + mint at creation.</summary>
    [MaxLength(44)] public required string SettlementTokenAccount { get; set; }

    [MaxLength(44)] public required string UsdcMint { get; set; }

    public decimal NgnAmount { get; set; }

    /// <summary>USDC the merchant must receive, locked at creation from CoinGecko's NGN rate.</summary>
    public decimal UsdcAmount { get; set; }

    /// <summary>NGN per 1 USDC used to lock <see cref="UsdcAmount"/> (CoinGecko usd-coin price in ngn).</summary>
    public decimal RateNgnPerUsdc { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    public InvoiceStatus Status { get; set; } = InvoiceStatus.Created;

    /// <summary>Payment transaction signature. Unique across all invoices: one tx can pay one invoice once.</summary>
    [MaxLength(88)] public string? TxSignature { get; set; }

    [MaxLength(44)] public string? PayerWallet { get; set; }
    [MaxLength(44)] public string? PaidTokenMint { get; set; }
    [MaxLength(20)] public string? PaidTokenSymbol { get; set; }
    public decimal? PaidTokenAmount { get; set; }

    /// <summary>USDC actually received by the settlement account, as measured on-chain.</summary>
    public decimal? UsdcReceived { get; set; }

    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    [MaxLength(300)] public string? FailureReason { get; set; }

    [Timestamp] public byte[]? RowVersion { get; set; }

    public bool IsExpired(DateTimeOffset now) => Status is InvoiceStatus.Created or InvoiceStatus.AwaitingSignature or InvoiceStatus.Failed && now >= ExpiresAt;
}

public enum AttemptStatus { Pending, Submitted, Rejected, Failed }

/// <summary>
/// One transaction Yotill built for an invoice and handed to the customer to sign. The server only submits a
/// signed transaction whose message hash matches the one stored here, so the customer can't alter it.
/// </summary>
public sealed class PaymentAttempt
{
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public Invoice? Invoice { get; set; }

    [MaxLength(12)] public required string Kind { get; set; }        // "swap" | "direct_usdc"
    [MaxLength(44)] public required string PayerWallet { get; set; }
    [MaxLength(44)] public required string InputMint { get; set; }
    [MaxLength(20)] public string? InputSymbol { get; set; }
    [MaxLength(20)] public required string InAmountRaw { get; set; }
    public int InputDecimals { get; set; }
    [MaxLength(20)] public required string MinUsdcRaw { get; set; }  // guaranteed minimum to the merchant

    /// <summary>SHA-256 (hex) of the exact message bytes issued.</summary>
    [MaxLength(64)] public required string MessageHash { get; set; }
    [MaxLength(80)] public string? JupiterRequestId { get; set; }

    /// <summary>After this block height the transaction's blockhash has expired and it can never land.</summary>
    public ulong? LastValidBlockHeight { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public AttemptStatus Status { get; set; } = AttemptStatus.Pending;
    [MaxLength(88)] public string? Signature { get; set; }
    [MaxLength(300)] public string? Error { get; set; }
}
