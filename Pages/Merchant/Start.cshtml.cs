using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Yotill.Data;
using Yotill.Services;

namespace Yotill.Pages.Merchant;

/// <summary>
/// "Create an invoice": one form creates the merchant's private dashboard and their first invoice,
/// then sends them to the dashboard where the new pay link is shown.
/// </summary>
public sealed class StartModel(InvoiceService invoices, ILogger<StartModel> log) : PageModel
{
    public const int FirstInvoiceExpiryMinutes = 1440;

    [BindProperty] public string? BusinessName { get; set; }
    [BindProperty] public string? Description { get; set; }
    [BindProperty] public string? Amount { get; set; } = "50000";
    [BindProperty] public string? Wallet { get; set; }
    public string? Error { get; private set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        // Check the invoice fields first, so a typo doesn't leave a merchant without an invoice.
        if (!TryParseNgn(Amount, out var ngn) || ngn < InvoiceService.MinNgn || ngn > InvoiceService.MaxNgn || decimal.Round(ngn, 2) != ngn)
        {
            Error = $"Enter an amount between ₦{InvoiceService.MinNgn:N0} and ₦{InvoiceService.MaxNgn:N0}.";
            return Page();
        }
        if (string.IsNullOrWhiteSpace(Description) || Description.Trim().Length > 200)
        {
            Error = "Say what the invoice is for (up to 200 characters).";
            return Page();
        }

        Data.Merchant merchant;
        string token;
        try
        {
            (merchant, token) = await invoices.CreateMerchantAsync(BusinessName, Wallet, ct);
        }
        catch (InvoiceValidationException ex)
        {
            Error = ex.Message;
            return Page();
        }

        try
        {
            var inv = await invoices.CreateInvoiceAsync(merchant, ngn, Description, FirstInvoiceExpiryMinutes, ct);
            return Redirect($"/m/{token}?created=1&invoice={inv.Id}");
        }
        catch (Exception ex) when (ex is InvoiceValidationException or CoinGeckoException)
        {
            // The dashboard exists now; let the merchant create the invoice from there.
            log.LogWarning("First invoice failed for new merchant: {Error}", ex.Message);
            return Redirect($"/m/{token}?created=1&firstInvoiceFailed=1");
        }
    }

    public static bool TryParseNgn(string? text, out decimal value)
    {
        var clean = (text ?? "").Replace(",", "").Replace("₦", "").Trim();
        return decimal.TryParse(clean, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }
}
