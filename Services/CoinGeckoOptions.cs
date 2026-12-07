namespace Yotill.Services;

/// <summary>Bound from the "CoinGecko" config section. The key comes from user-secrets / server config, never from source.</summary>
public sealed class CoinGeckoOptions
{
    public const string Section = "CoinGecko";

    /// <summary>"Pro" for any paid plan (Analyst, Lite, Pro, Enterprise) or "Demo" for the free key.</summary>
    public string Plan { get; set; } = "Pro";

    public string ApiKey { get; set; } = "";

    public bool IsPaid => !string.Equals(Plan, "Demo", StringComparison.OrdinalIgnoreCase);

    // Per CoinGecko docs (reference/authentication): paid = pro-api root + x-cg-pro-api-key header.
    public string BaseUrl => IsPaid ? "https://pro-api.coingecko.com/api/v3/" : "https://api.coingecko.com/api/v3/";
    public string HeaderName => IsPaid ? "x-cg-pro-api-key" : "x-cg-demo-api-key";
}
