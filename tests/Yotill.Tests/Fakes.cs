using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Yotill.Services;

namespace Yotill.Tests;

/// <summary>Serves canned JSON by URL substring so CoinGecko parsing is exercised for real.</summary>
public sealed class FakeCoinGeckoHandler : HttpMessageHandler
{
    public readonly Dictionary<string, (HttpStatusCode Status, string Body)> Routes = new();
    public readonly List<HttpRequestMessage> Requests = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        var url = request.RequestUri!.ToString();
        foreach (var (key, (status, body)) in Routes)
            if (url.Contains(key, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
    }
}

public static class Fake
{
    public static (CoinGeckoService Service, FakeCoinGeckoHandler Handler) CoinGecko(string apiKey = "test-key")
    {
        var handler = new FakeCoinGeckoHandler();
        var svc = new CoinGeckoService(
            new HttpClient(handler),
            Options.Create(new CoinGeckoOptions { Plan = "Pro", ApiKey = apiKey }),
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<CoinGeckoService>.Instance);
        return (svc, handler);
    }

    public static string FiatJson(decimal ngn, decimal usd = 1m) =>
        $$$"""{"usd-coin":{"ngn":{{{ngn}}},"usd":{{{usd}}},"last_updated_at":1765000000}}""";

    public static string Pool(string baseMint, string quoteMint, decimal reserve, decimal vol24h, int buys, int sells, string name = "X / Y") =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "solana_pool",
            type = "pool",
            attributes = new
            {
                address = $"Pool{baseMint[..4]}{quoteMint[..4]}",
                name,
                reserve_in_usd = reserve.ToString(System.Globalization.CultureInfo.InvariantCulture),
                volume_usd = new { h24 = vol24h.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                transactions = new { h24 = new { buys, sells } },
            },
            relationships = new
            {
                base_token = new { data = new { id = $"solana_{baseMint}", type = "token" } },
                quote_token = new { data = new { id = $"solana_{quoteMint}", type = "token" } },
                dex = new { data = new { id = "orca", type = "dex" } },
            },
        });

    public static string Pools(params string[] pools) => $$"""{"data":[{{string.Join(",", pools)}}]}""";
}
