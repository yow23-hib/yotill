using Yotill.Endpoints;
using Yotill.Services;

var builder = WebApplication.CreateBuilder(args);

// Server-only secrets file (never committed). Holds CoinGecko:ApiKey etc. on the host.
builder.Configuration.AddJsonFile("appsettings.Secrets.json", optional: true, reloadOnChange: true);

builder.Services.AddRazorPages();
builder.Services.AddMemoryCache();
builder.Services.Configure<CoinGeckoOptions>(builder.Configuration.GetSection(CoinGeckoOptions.Section));
builder.Services.AddHttpClient<CoinGeckoService>();
builder.Services.Configure<LiquidityOptions>(builder.Configuration.GetSection(LiquidityOptions.Section));
builder.Services.AddScoped<LiquidityChecker>();

var app = builder.Build();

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
app.MapRazorPages();

app.Run();
