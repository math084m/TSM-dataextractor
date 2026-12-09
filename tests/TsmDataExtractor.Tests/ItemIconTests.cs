using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using TsmDashboard;

namespace TsmDataExtractor.Tests;

public sealed class ItemIconTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"gilded-icons-{Guid.NewGuid():N}");
    private static readonly byte[] Jpeg = [0xff, 0xd8, 0xff, 0xe0, 0xff, 0xd9];

    [Fact]
    public async Task Icons_share_downloads_and_survive_restart_without_network()
    {
        var ct = TestContext.Current.CancellationToken;
        var requests = new ConcurrentQueue<string>();
        using (var store = new ItemIconStore(new HttpClient(new Handler(async (request, token) =>
        {
            requests.Enqueue(request.RequestUri!.AbsoluteUri);
            await Task.Delay(20, token);
            return request.RequestUri.Host == "nether.wowhead.com"
                ? Response("""{"icon":"inv_potion_33","tooltip":"Ignored HTML"}""")
                : Image(Jpeg);
        })), directory))
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.ReadAsync(6373, ct)));
            Assert.All(results, image => Assert.Equal(Jpeg, image));
            Assert.Equal(
                ["https://nether.wowhead.com/classic/tooltip/item/6373", "https://wow.zamimg.com/images/wow/icons/large/inv_potion_33.jpg"],
                requests.ToArray());
            Assert.Equal(Jpeg, await store.ReadAsync(6373, ct));
            Assert.Equal(2, requests.Count);
        }

        using var offline = new ItemIconStore(new HttpClient(new Handler((request, token) =>
        {
            requests.Enqueue(request.RequestUri!.AbsoluteUri);
            throw new HttpRequestException("Offline.");
        })), directory);
        Assert.Equal(Jpeg, await offline.ReadAsync(6373, ct));
        Assert.Equal(2, requests.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"icon":"../private"}""")]
    [InlineData("""{"icon":"https://other.example/image"}""")]
    [InlineData("""{"icon":42}""")]
    [InlineData("not json")]
    public async Task Invalid_metadata_keeps_fallback_and_suppresses_repeated_lookups(string metadata)
    {
        var calls = 0;
        using var store = new ItemIconStore(new HttpClient(new Handler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Response(metadata));
        })), directory);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await store.ReadAsync(6373, ct));
        Assert.Null(await store.ReadAsync(6373, ct));
        Assert.Null(await store.ReadAsync(0, ct));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_or_invalid_images_preserve_fallback(bool missing)
    {
        var calls = 0;
        using var store = new ItemIconStore(new HttpClient(new Handler((_, _) =>
        {
            var call = Interlocked.Increment(ref calls);
            return Task.FromResult(call == 1
                ? Response("""{"icon":"inv_potion_33"}""")
                : missing ? new HttpResponseMessage(HttpStatusCode.NotFound) : Image([1, 2, 3]));
        })), directory);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await store.ReadAsync(6373, ct));
        Assert.Null(await store.ReadAsync(6373, ct));
        Assert.Equal(2, calls);
        Assert.False(File.Exists(Path.Combine(directory, "classic-item-6373.jpg")));
    }

    [Fact]
    public async Task Invalid_disk_cache_is_replaced_and_read_only_cache_does_not_hide_icons()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "classic-item-6373.jpg");
        await File.WriteAllBytesAsync(file, [1, 2, 3], ct);
        HttpClient Client() => new(new Handler((request, _) => Task.FromResult(
            request.RequestUri!.Host == "nether.wowhead.com" ? Response("""{"icon":"inv_potion_33"}""") : Image(Jpeg))));
        using var store = new ItemIconStore(Client(), directory);
        Assert.Equal(Jpeg, await store.ReadAsync(6373, ct));
        Assert.Equal(Jpeg, await File.ReadAllBytesAsync(file, ct));

        // A file in place of the cache directory makes persistence unavailable.
        using var unavailable = new ItemIconStore(Client(), file);
        Assert.Equal(Jpeg, await unavailable.ReadAsync(6373, ct));
    }

    [Theory]
    [InlineData("""Sell Price: <span class="moneysilver">4</span></div>""", 400)]
    [InlineData("""Sell Price: <span class="moneygold">1</span> <span class="moneysilver">2</span> <span class="moneycopper">3</span></div><span class="moneygold">9</span>""", 10203)]
    [InlineData("""<b>Quest Item</b>""", 0)]
    public void Parses_vendor_sell_price_from_tooltip(string tooltip, long copper) =>
        Assert.Equal(copper, ItemVendorStore.ParseSellPrice(tooltip));

    [Fact]
    public async Task Vendor_prices_are_cached_on_disk_and_unknown_items_stay_unknown()
    {
        var ct = TestContext.Current.CancellationToken;
        var calls = 0;
        using (var store = new ItemVendorStore(new HttpClient(new Handler((request, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/14047")
                ? Response("""{"tooltip":"Sell Price: <span class=\"moneysilver\">4</span></div>"}""")
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        })), directory))
        {
            Assert.Equal(400, await store.ReadAsync(14047, ct));
            Assert.Null(await store.ReadAsync(249391, ct));
            Assert.Null(await store.ReadAsync(249391, ct));
            Assert.Equal(2, calls);
        }

        using var offline = new ItemVendorStore(new HttpClient(new Handler((_, _) => throw new HttpRequestException("Offline."))), directory);
        Assert.Equal(400, await offline.ReadAsync(14047, ct));
    }

    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage Image(byte[] bytes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
