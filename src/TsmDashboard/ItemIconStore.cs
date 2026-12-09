using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace TsmDashboard;

public sealed class ItemIconStore(HttpClient http, string cacheDirectory) : IDisposable
{
    private const int MaxBytes = 65536;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 512 });
    private readonly ConcurrentDictionary<int, Lazy<Task<byte[]?>>> pending = new();
    private readonly SemaphoreSlim downloads = new(4);

    public Task<byte[]?> ReadAsync(int itemId, CancellationToken ct)
    {
        if (itemId <= 0) return Task.FromResult<byte[]?>(null);
        if (cache.TryGetValue(itemId, out byte[]? image)) return Task.FromResult(image);

        // A cancelled browser request must not cancel another view's shared download.
        return pending.GetOrAdd(itemId, id => new(() => LoadAsync(id))).Value.WaitAsync(ct);
    }

    private async Task<byte[]?> LoadAsync(int itemId)
    {
        byte[]? image = null;
        try
        {
            if (cache.TryGetValue(itemId, out image)) return image;
            var file = Path.Combine(cacheDirectory, $"classic-item-{itemId}.jpg");
            try
            {
                var info = new FileInfo(file);
                if (info.Exists && info.Length <= MaxBytes)
                    image = await File.ReadAllBytesAsync(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            if (IsJpeg(image)) return image;
            image = null;
            await downloads.WaitAsync();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var ct = timeout.Token;
                var metadata = await DownloadAsync($"https://nether.wowhead.com/classic/tooltip/item/{itemId}", "application/json", ct);
                using var document = JsonDocument.Parse(metadata);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("icon", out var iconProperty)
                    || iconProperty.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Item icon not available.");

                var icon = iconProperty.GetString()!;
                if (icon.Length is 0 or > 100 || !icon.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                    throw new InvalidDataException("Invalid icon name.");

                image = await DownloadAsync($"https://wow.zamimg.com/images/wow/icons/large/{icon}.jpg", "image/jpeg", ct);
                if (!IsJpeg(image)) throw new InvalidDataException("Invalid icon image.");
                try
                {
                    Directory.CreateDirectory(cacheDirectory);
                    await File.WriteAllBytesAsync(file, image, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    // A read-only or unavailable cache must not hide a downloaded icon.
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
            {
                image = null;
            }
            finally
            {
                downloads.Release();
            }
            return image;
        }
        finally
        {
            cache.Set(itemId, image, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = image is null ? TimeSpan.FromMinutes(15) : TimeSpan.FromDays(1)
            });
            pending.TryRemove(itemId, out _);
        }
    }

    private async Task<byte[]> DownloadAsync(string url, string contentType, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != contentType)
            throw new InvalidDataException("Unexpected icon response.");

        await response.Content.LoadIntoBufferAsync(MaxBytes, ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private static bool IsJpeg(byte[]? image) => image is { Length: >= 5 and <= MaxBytes }
        && image[0] == 0xff && image[1] == 0xd8 && image[2] == 0xff && image[^2] == 0xff && image[^1] == 0xd9;

    public void Dispose()
    {
        http.Dispose();
        cache.Dispose();
        downloads.Dispose();
    }
}
