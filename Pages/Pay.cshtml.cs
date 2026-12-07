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
}
