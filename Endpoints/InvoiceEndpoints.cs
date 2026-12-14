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
            if (!PaymentService.IsPayable(invoice.Status))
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
        // POST /api/invoices/{id}/prepare  { token, payer }
        // Fresh quote + the exact transaction for the customer to sign. Destination and amount come from the invoice only.
        app.MapPost("/api/invoices/{id:guid}/prepare", async (Guid id, PrepareRequest req,
            InvoiceService invoices, PaymentService payments, CancellationToken ct) =>
        {
            if (!SolanaAddress.IsValid(req.Token)) return Results.Problem("Pick a token.", statusCode: 400);
            if (!SolanaAddress.IsValid(req.Payer)) return Results.Problem("Connect your wallet first.", statusCode: 400);
            var invoice = await invoices.GetInvoiceAsync(id, ct);
            if (invoice is null) return Results.Problem("Invoice not found.", statusCode: 404);
            try
            {
                var p = await payments.PrepareAsync(invoice, req.Token!, req.Payer!, ct);
                return Results.Ok(new { attemptId = p.AttemptId, transaction = p.TransactionBase64, expiresAt = p.ExpiresAt, quote = p.Quote, attribution = "Data by CoinGecko API" });
            }
            catch (PaymentException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
            catch (CoinGeckoException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
            catch (SolanaRpcException ex) { return Results.Problem(ex.Message, statusCode: 503); }
        });

        // POST /api/invoices/{id}/submit  { attemptId, signedTransaction }
        // Accepts only the unmodified, customer-signed transaction, then broadcasts it. Does NOT mark the invoice paid.
        app.MapPost("/api/invoices/{id:guid}/submit", async (Guid id, SubmitRequest req,
            InvoiceService invoices, PaymentService payments, CancellationToken ct) =>
        {
            if (req.AttemptId == Guid.Empty || string.IsNullOrEmpty(req.SignedTransaction) || req.SignedTransaction.Length > 4000)
                return Results.Problem("Missing signed transaction.", statusCode: 400);
            var invoice = await invoices.GetInvoiceAsync(id, ct);
            if (invoice is null) return Results.Problem("Invoice not found.", statusCode: 404);
            try
            {
                var r = await payments.SubmitAsync(invoice, req.AttemptId, req.SignedTransaction, ct);
                return Results.Ok(r);
            }
            catch (PaymentException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
        });

        // POST /api/invoices/{id}/sent  { attemptId, signature }
        // The customer's wallet signed and broadcast the transaction itself. Records the signature; does NOT mark the invoice paid.
        app.MapPost("/api/invoices/{id:guid}/sent", async (Guid id, SentRequest req,
            InvoiceService invoices, PaymentService payments, CancellationToken ct) =>
        {
            if (req.AttemptId == Guid.Empty || string.IsNullOrEmpty(req.Signature) || req.Signature.Length > 100)
                return Results.Problem("Missing transaction signature.", statusCode: 400);
            var invoice = await invoices.GetInvoiceAsync(id, ct);
            if (invoice is null) return Results.Problem("Invoice not found.", statusCode: 404);
            try
            {
                return Results.Ok(await payments.RecordWalletSentAsync(invoice, req.AttemptId, req.Signature, ct));
            }
            catch (PaymentException ex) { return Results.Problem(ex.Message, statusCode: ex.StatusCode); }
        });

        // GET /api/invoices/{id}/status : verifies on-chain if a payment was submitted, then reports.
        app.MapGet("/api/invoices/{id:guid}/status", async (Guid id, InvoiceService invoices, PaymentVerifier verifier, CancellationToken ct) =>
        {
            var invoice = await invoices.GetInvoiceAsync(id, ct);
            if (invoice is null) return Results.Problem("Invoice not found.", statusCode: 404);
            string? detail = null;
            if (invoice.Status == InvoiceStatus.Submitted)
                detail = (await verifier.VerifyAsync(invoice, ct)).Detail;
            return Results.Ok(new
            {
                status = invoice.Status.ToString(),
                detail = detail ?? invoice.FailureReason,
                signature = invoice.TxSignature,
                usdcReceived = invoice.UsdcReceived,
                usdcRequired = invoice.UsdcAmount,
                confirmedAt = invoice.ConfirmedAt,
            });
        });

        return app;
    }

    public sealed record PrepareRequest(string? Token, string? Payer);
    public sealed record SubmitRequest(Guid AttemptId, string? SignedTransaction);
    public sealed record SentRequest(Guid AttemptId, string? Signature);
}
