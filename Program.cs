using Microsoft.EntityFrameworkCore;
using Yotill.Data;
using Yotill.Endpoints;
using Yotill.Services;
using Yotill.Solana;

var builder = WebApplication.CreateBuilder(args);

// Server-only secrets file (never committed). Holds CoinGecko:ApiKey etc. on the host.
builder.Configuration.AddJsonFile("appsettings.Secrets.json", optional: true, reloadOnChange: true);

builder.Services.AddRazorPages();
builder.Services.AddMemoryCache();
builder.Services.Configure<CoinGeckoOptions>(builder.Configuration.GetSection(CoinGeckoOptions.Section));
builder.Services.AddHttpClient<CoinGeckoService>();
builder.Services.Configure<LiquidityOptions>(builder.Configuration.GetSection(LiquidityOptions.Section));
builder.Services.AddScoped<LiquidityChecker>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddDbContext<YotillDbContext>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Yotill")
        ?? throw new InvalidOperationException("ConnectionStrings:Yotill is not configured.")));
builder.Services.AddScoped<InvoiceService>();
builder.Services.Configure<SolanaOptions>(builder.Configuration.GetSection(SolanaOptions.Section));
builder.Services.AddHttpClient<SolanaRpcClient>();
builder.Services.AddScoped<WalletService>();
builder.Services.Configure<JupiterOptions>(builder.Configuration.GetSection(JupiterOptions.Section));
builder.Services.AddHttpClient<JupiterService>();
builder.Services.Configure<PaymentOptions>(builder.Configuration.GetSection(PaymentOptions.Section));
builder.Services.AddScoped<PaymentQuoteService>();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddScoped<PaymentVerifier>();
builder.Services.AddHostedService<VerificationWorker>();

var app = builder.Build();

// Apply EF Core migrations on startup (works on SmarterASP.NET where the app user owns the database).
if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<YotillDbContext>().Database.Migrate();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();

// Hello-world check for the first deploy: confirms .NET 8 runs on the host.
app.MapGet("/api/health", () => Results.Ok(new
{
    status = "ok",
    runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
    utc = DateTime.UtcNow
}));

app.MapQuoteEndpoints();
app.MapWalletEndpoints();
app.MapInvoiceEndpoints();
app.MapRazorPages();

app.Run();
