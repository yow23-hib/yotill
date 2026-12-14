using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Yotill.Pages;

/// <summary>The home page is the merchant's "Create an invoice" screen.</summary>
public class IndexModel : PageModel
{
    public IActionResult OnGet() => Redirect("/merchant");
}
