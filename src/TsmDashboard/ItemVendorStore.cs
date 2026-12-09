using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace TsmDashboard;

/// <summary>
/// Vendor sell price per unit, in copper, from the Wowhead Classic tooltip. Auction deposits are a share of it.
/// Items Wowhead doesn't know (WoW Forever additions) have no price; items without "Sell Price" sell for 0.
/// </summary>
public sealed partial class ItemVendorStore(HttpClient http, string cacheDirectory) : IDisposable
{
    private const int MaxBytes = 262144;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private readonly ConcurrentDictionary<int, Lazy<Task<long?>>> pending = new();
    private readonly SemaphoreSlim downloads = new(4);

    public Task<long?> ReadAsync(int itemId, CancellationToken ct)
    {
        if (itemId <= 0) return Task.FromResult<long?>(null);
        if (cache.TryGetValue(itemId, out long? price)) return Task.FromResult(price);
        return pending.GetOrAdd(itemId, id => new(() => LoadAsync(id))).Value.WaitAsync(ct);
    }

    /// <summary>Reads the per-unit "Sell Price" money spans from tooltip HTML; 0 when the item has none.</summary>
    public static long ParseSellPrice(string tooltip)
    {
        var start = tooltip.IndexOf("Sell Price:", StringComparison.Ordinal);
        if (start < 0) return 0;
        var end = tooltip.IndexOf("</div>", start, StringComparison.Ordinal);
        var section = end < 0 ? tooltip[start..] : tooltip[start..end];
        long copper = 0;
        foreach (Match match in MoneySpan().Matches(section))
        {
            var amount = long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            copper += match.Groups[1].Value switch { "gold" => amount * 10000, "silver" => amount * 100, _ => amount };
        }
        return copper;
    }

    private async Task<long?> LoadAsync(int itemId)
    {
        long? price = null;
        try
        {
            if (cache.TryGetValue(itemId, out price)) return price;
            var file = Path.Combine(cacheDirectory, $"classic-item-{itemId}.sell");
            try
            {
                if (File.Exists(file) && long.TryParse(await File.ReadAllTextAsync(file), NumberStyles.None, CultureInfo.InvariantCulture, out var cached))
                    return price = cached;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            await downloads.WaitAsync();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var response = await http.GetAsync($"https://nether.wowhead.com/classic/tooltip/item/{itemId}",
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentType?.MediaType != "application/json")
                    throw new InvalidDataException("Unexpected tooltip response.");
                await response.Content.LoadIntoBufferAsync(MaxBytes, timeout.Token);
                using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("tooltip", out var tooltip) || tooltip.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Tooltip not available.");

                price = ParseSellPrice(tooltip.GetString()!);
                try
                {
                    Directory.CreateDirectory(cacheDirectory);
                    await File.WriteAllTextAsync(file, price.Value.ToString(CultureInfo.InvariantCulture), timeout.Token);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException) { }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
            {
                price = null;
            }
            finally
            {
                downloads.Release();
            }
            return price;
        }
        finally
        {
            cache.Set(itemId, price, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = price is null ? TimeSpan.FromMinutes(15) : TimeSpan.FromDays(1)
            });
            pending.TryRemove(itemId, out _);
        }
    }

    [GeneratedRegex("""money(gold|silver|copper)">(\d{1,9})<""")]
    private static partial Regex MoneySpan();

    public void Dispose()
    {
        http.Dispose();
        cache.Dispose();
        downloads.Dispose();
    }
}
