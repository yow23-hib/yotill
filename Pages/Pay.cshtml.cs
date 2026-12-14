using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Yotill.Data;

namespace Yotill.Pages;

public sealed class PayModel(InvoiceService invoices) : PageModel
{
    public Invoice Invoice { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct)
    {
        var inv = await invoices.GetInvoiceAsync(id, ct);
        if (inv is null) return NotFound();
        Invoice = inv;
        return Page();
    }

    /// <summary>Short display reference for the invoice (the real id is the GUID in the link).</summary>
    public string Ref => $"YT-{Invoice.Id.ToString("N")[..6].ToUpperInvariant()}";

    public static string Short(string? a) => a is null || a.Length < 12 ? a ?? "" : $"{a[..4]}…{a[^4..]}";
}
