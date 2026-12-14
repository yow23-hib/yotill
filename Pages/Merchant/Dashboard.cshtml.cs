using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Yotill.Data;
using Yotill.Services;

namespace Yotill.Pages.Merchant;

public sealed class DashboardModel(InvoiceService invoices, PaymentQuoteService quotes, ILogger<DashboardModel> log) : PageModel
{
    public Data.Merchant Merchant { get; private set; } = null!;
    public List<Invoice> Invoices { get; private set; } = [];
    public bool JustCreated { get; private set; }
    public Guid? NewInvoiceId { get; private set; }
    public bool FirstInvoiceFailed { get; private set; }
    public Invoice? NewInvoice => NewInvoiceId is { } id ? Invoices.FirstOrDefault(i => i.Id == id) : null;
    public string? Error { get; private set; }

    /// <summary>Whether the merchant's USDC account exists on-chain (null = couldn't check right now).</summary>
    public bool? UsdcAccountExists { get; private set; }

    [BindProperty] public decimal? Amount { get; set; }
    [BindProperty] public string? Description { get; set; }
    [BindProperty] public int ExpiryMinutes { get; set; } = 60;

    public async Task<IActionResult> OnGetAsync(string token, string? created, Guid? invoice, string? firstInvoiceFailed, CancellationToken ct)
    {
        if (!await LoadAsync(token, ct)) return NotFound();
        JustCreated = IsSet(created);
        NewInvoiceId = invoice;
        FirstInvoiceFailed = IsSet(firstInvoiceFailed);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string token, CancellationToken ct)
    {
        if (!await LoadAsync(token, ct)) return NotFound();
        try
        {
            if (Amount is null) throw new InvoiceValidationException("Enter the price in Naira.");
            var inv = await invoices.CreateInvoiceAsync(Merchant, Amount.Value, Description, ExpiryMinutes, ct);
            return Redirect($"/m/{token}?invoice={inv.Id}");
        }
        catch (InvoiceValidationException ex) { Error = ex.Message; }
        catch (CoinGeckoException ex) { Error = $"Couldn't get the Naira rate right now: {ex.Message}"; }
        Invoices = await invoices.ListInvoicesAsync(Merchant, ct);
        return Page();
    }

    private async Task<bool> LoadAsync(string token, CancellationToken ct)
    {
        // Secret link: never cache, never leak it to other sites via Referer.
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        var m = await invoices.FindMerchantByTokenAsync(token, ct);
        if (m is null) return false;
        Merchant = m;
        Invoices = await invoices.ListInvoicesAsync(m, ct);
        try
        {
            var ata = Solana.SolanaAddress.GetAssociatedTokenAddress(m.SettlementWallet, SolanaTokens.UsdcMint);
            UsdcAccountExists = await quotes.MerchantAtaExistsAsync(ata, ct);
        }
        catch (Solana.SolanaRpcException ex) { log.LogWarning("ATA check failed: {Error}", ex.Message); }
        return true;
    }

    public int PaidCount => Invoices.Count(i => i.Status == InvoiceStatus.Confirmed);
    public decimal UsdcReceivedTotal => Invoices.Where(i => i.Status == InvoiceStatus.Confirmed).Sum(i => i.UsdcReceived ?? 0m);
    public decimal NgnPaidTotal => Invoices.Where(i => i.Status == InvoiceStatus.Confirmed).Sum(i => i.NgnAmount);
    public int OpenCount => Invoices.Count(i => PaymentService.IsPayable(i.Status));

    /// <summary>Invoices whose status can still change on its own (the page polls these).</summary>
    public IEnumerable<Invoice> Live => Invoices.Where(i => i.Status is InvoiceStatus.AwaitingSignature or InvoiceStatus.Submitted);

    public static (string Label, string Css) StatusView(InvoiceStatus s) => s switch
    {
        InvoiceStatus.Created => ("Awaiting payment", "pill-open"),
        InvoiceStatus.AwaitingSignature => ("Customer paying", "pill-busy"),
        InvoiceStatus.Submitted => ("Verifying on-chain", "pill-busy"),
        InvoiceStatus.Confirmed => ("Paid", "pill-paid"),
        InvoiceStatus.Failed => ("Attempt failed, still open", "pill-failed"),
        InvoiceStatus.Expired => ("Expired", "pill-expired"),
        _ => (s.ToString(), "pill-open"),
    };

    // Query flags arrive as "1"; a bool parameter would only accept "true".
    private static bool IsSet(string? v) => v is "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);

    public static string Short(string? a) => a is null || a.Length < 12 ? a ?? "" : $"{a[..4]}…{a[^4..]}";

    public string PayLink(Invoice i) => $"{Request.Scheme}://{Request.Host}/pay/{i.Id}";
}
