using Yotill.Data;
using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Endpoints;

public static class InvoiceEndpoints
{
    public static IEndpointRouteBuilder MapInvoiceEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/invoices/{id}/quote?token=<mint>&payer=<wallet>
        // Amount of the chosen token needed to pay this invoice, with eligibility, fees and expiry.
        app.MapGet("/api/invoices/{id:guid}/quote", async (Guid id, string? token, string? payer,
            InvoiceService invoices, PaymentQuoteService quotes, CancellationToken ct) =>
        {
            if (!SolanaAddress.IsValid(token)) return Results.Problem("Pick a token.", statusCode: 400, title: "Invalid token");
            if (!SolanaAddress.IsValid(payer)) return Results.Problem("Connect your wallet first.", statusCode: 400, title: "Invalid wallet");

            var invoice = await invoices.GetInvoiceAsync(id, ct);
            if (invoice is null) return Results.Problem("Invoice not found.", statusCode: 404);
            if (invoice.Status is not (InvoiceStatus.Created or InvoiceStatus.AwaitingSignature))
                return Results.Problem(invoice.Status switch
                {
                    InvoiceStatus.Expired => "This payment link has expired. Ask the merchant for a new one.",
                    InvoiceStatus.Confirmed => "This invoice is already paid.",
                    _ => "A payment for this invoice is already being processed.",
                }, statusCode: 409, title: "Invoice not payable");

            try
            {
                var quote = await quotes.QuoteAsync(invoice, token!, payer!, ct);
                return Results.Ok(new { quote, invoiceExpiresAt = invoice.ExpiresAt, attribution = "Data by CoinGecko API" });
            }
            catch (CoinGeckoException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode, title: "Price unavailable"); }
            catch (SolanaRpcException ex) { return Results.Problem(ex.Message, statusCode: 503, title: "Solana unavailable"); }
        });
        return app;
    }
}
