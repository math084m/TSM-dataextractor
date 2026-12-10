using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TsmDataExtractor.Data;

/// <summary>One buyout listing. UnitPrice is copper per unit; TimeLeft is SHORT, MEDIUM, LONG or VERY_LONG.</summary>
public sealed record AuctionListing(long AuctionId, int ItemId, int Quantity, long UnitPrice, string TimeLeft);

public sealed record AuctionSnapshot(DateTimeOffset LastModified, IReadOnlyList<AuctionListing> Listings);

/// <summary>
/// Reads WoW Forever auction houses from the Blizzard Game Data API (client-credentials OAuth). The ruleset routes are
/// undocumented; every ruleset returns the same houses, so the ruleset is only part of the path.
/// </summary>
public sealed class BlizzardAuctionClient(HttpClient http, string clientId, string clientSecret, string region = "eu", int ruleset = 2)
{
    private string? token;

    public static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromMinutes(3)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TsmDataExtractor/1.0");
        return client;
    }

    /// <summary>Regular and commodity listings of one house, or null when the snapshot is not newer than <paramref name="ifModifiedSince"/>.</summary>
    public async Task<AuctionSnapshot?> FetchAsync(int houseId, DateTimeOffset? ifModifiedSince, CancellationToken ct = default)
    {
        var path = $"https://{region}.api.blizzard.com/data/wow/ruleset/{ruleset}/auctions/{houseId}";
        using var regular = await GetAsync(path, ifModifiedSince, ct);
        if (regular.StatusCode == HttpStatusCode.NotModified) return null;
        regular.EnsureSuccessStatusCode();
        var lastModified = regular.Content.Headers.LastModified
            ?? throw new InvalidDataException("The auction house response has no Last-Modified header.");
        if (lastModified <= ifModifiedSince) return null;

        using var commodities = await GetAsync(path + "/commodities", null, ct);
        commodities.EnsureSuccessStatusCode();
        await using var regularBody = await regular.Content.ReadAsStreamAsync(ct);
        await using var commodityBody = await commodities.Content.ReadAsStreamAsync(ct);
        return new AuctionSnapshot(lastModified, [.. await ParseAsync(regularBody, ct), .. await ParseAsync(commodityBody, ct)]);
    }

    private async Task<HttpResponseMessage> GetAsync(string url, DateTimeOffset? ifModifiedSince, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}?namespace=dynamic-forever-{region}&locale=en_GB");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ??= await RequestTokenAsync(ct));
        request.Headers.IfModifiedSince = ifModifiedSince;
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private async Task<string> RequestTokenAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth.battle.net/token")
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials")])
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return body.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidDataException("The Battle.net token response has no access_token.");
    }

    /// <summary>
    /// Parses a regular or commodity list. Regular listings use buyout / quantity as the unit price; commodities use
    /// unit_price. Bid-only listings and variants with bonus_lists are skipped. A missing auctions key is an empty house.
    /// </summary>
    public static async Task<IReadOnlyList<AuctionListing>> ParseAsync(Stream json, CancellationToken ct = default)
    {
        var house = await JsonSerializer.DeserializeAsync<HouseDto>(json, cancellationToken: ct);
        var listings = new List<AuctionListing>();
        foreach (var auction in house?.Auctions ?? [])
        {
            if (auction.Item is null || auction.Quantity <= 0 || auction.Item.BonusLists is { Length: > 0 }) continue;
            var unit = auction.UnitPrice ?? (auction.Buyout is { } buyout ? (buyout + auction.Quantity - 1) / auction.Quantity : null);
            if (unit is not > 0) continue;
            listings.Add(new AuctionListing(auction.Id, auction.Item.Id, auction.Quantity, unit.Value, auction.TimeLeft ?? "VERY_LONG"));
        }

        return listings;
    }

    private sealed record HouseDto([property: JsonPropertyName("auctions")] AuctionDto[]? Auctions);

    private sealed record AuctionDto(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("item")] ItemDto? Item,
        [property: JsonPropertyName("quantity")] int Quantity,
        [property: JsonPropertyName("buyout")] long? Buyout,
        [property: JsonPropertyName("unit_price")] long? UnitPrice,
        [property: JsonPropertyName("time_left")] string? TimeLeft);

    private sealed record ItemDto(
        [property: JsonPropertyName("id")] int Id,
        [property: JsonPropertyName("bonus_lists")] int[]? BonusLists);
}
