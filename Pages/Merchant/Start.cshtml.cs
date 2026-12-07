using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Yotill.Data;

namespace Yotill.Pages.Merchant;

public sealed class StartModel(InvoiceService invoices) : PageModel
{
    [BindProperty] public string? BusinessName { get; set; }
    [BindProperty] public string? Wallet { get; set; }
    public string? Error { get; private set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        try
        {
            var (_, token) = await invoices.CreateMerchantAsync(BusinessName, Wallet, ct);
            return Redirect($"/m/{token}?created=1");
        }
        catch (InvoiceValidationException ex)
        {
            Error = ex.Message;
            return Page();
        }
    }
}
