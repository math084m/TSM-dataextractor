using System.Net;
using TsmDashboard;
using TsmDataExtractor.Data;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(5080));
var local = ConnectionStrings.ReadLocalEnvironment();
string Connection(string key, string fallback) => ConnectionStrings.Normalize(
    Environment.GetEnvironmentVariable(key) ?? local.GetValueOrDefault(key) ?? fallback);
var houseSetting = Environment.GetEnvironmentVariable("TSM_AH_HOUSE") ?? local.GetValueOrDefault("TSM_AH_HOUSE");
var houseId = int.TryParse(houseSetting, out var configuredHouse) && configuredHouse > 0
    ? configuredHouse
    : AuctionTarget.DefaultHouseId;
builder.Services.AddSingleton(new DashboardStore(
    Connection("TSM_CONNECTION_STRING", local.GetValueOrDefault("DATABASE_URL_UNPOOLED")
        ?? "Host=localhost;Database=tsm;Username=tsm;Password=tsm-local"),
    Connection("TSM_LEDGER_CONNECTION_STRING", "Host=localhost;Database=tsm_ledger;Username=tsm;Password=tsm-local"),
    houseId: houseId));
builder.Services.AddHttpClient("item-icons", client => client.DefaultRequestHeaders.UserAgent.ParseAdd("Gilded/1.0"))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton(services => new ItemIconStore(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("item-icons"),
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gilded", "icons")));
builder.Services.AddSingleton(services => new ItemVendorStore(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("item-icons"),
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gilded", "vendor")));

builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(
    new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase)));

var app = builder.Build();
app.Use(async (context, next) =>
{
    var ip = context.Connection.RemoteIpAddress;
    var host = context.Request.Host.Host;
    if (ip is null || !IPAddress.IsLoopback(ip)
        || !(host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "[::1]" or "::1"))
    {
        context.Response.StatusCode = 403;
        return;
    }

    // Writes must come from this app's own page: a same-origin Origin header blocks cross-site requests.
    if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
        && !(Uri.TryCreate(context.Request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
             && origin.Scheme == "http" && origin.Port == 5080
             && (origin.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || origin.Host is "127.0.0.1" or "[::1]")))
    {
        context.Response.StatusCode = 403;
        return;
    }

    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    try
    {
        await next();
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        // Connection exceptions can embed credentials. Expose only the exception type.
        app.Logger.LogError("Dashboard request failed ({ExceptionType}).", ex.GetType().Name);
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 503;
            await context.Response.WriteAsJsonAsync(new { error = "Cannot read the databases. Check local configuration and connectivity, then retry." });
        }
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/icons/item/{itemId:int}", async (int itemId, ItemIconStore icons, HttpContext context, CancellationToken ct) =>
{
    if (itemId <= 0) return Results.BadRequest();
    var image = await icons.ReadAsync(itemId, ct);
    if (image is null) return Results.NotFound();

    context.Response.Headers.CacheControl = "private, max-age=86400";
    return Results.Bytes(image, "image/jpeg");
});
app.MapGet("/api/dashboard", (DashboardStore store, CancellationToken ct) => store.ReadAsync(ct));
app.MapGet("/api/items/{itemId:int}/vendor", async (int itemId, ItemVendorStore vendor, CancellationToken ct) =>
    itemId <= 0 ? Results.BadRequest() : Results.Ok(new { itemId, vendorSell = await vendor.ReadAsync(itemId, ct) }));
app.MapGet("/api/items/{itemId:int}/history", async (int itemId, DashboardStore store, CancellationToken ct) =>
    itemId <= 0 ? Results.BadRequest() : Results.Ok(await store.ReadItemHistoryAsync(itemId, ct)));
app.MapGet("/api/trades", async (DashboardStore store, int? days, string? character, string? kind, int? page, string? sort, string? dir,
    CancellationToken ct) =>
{
    if (days is not (null or 0 or 7 or 30 or 90) || page is < 1 or > 10000
        || character?.Length > 200 || kind is not (null or "" or "buy" or "sale" or "expired" or "cancelled" or "income" or "expense")
        || sort is not null && !DashboardStore.TradeSortColumns.ContainsKey(sort) || dir is not (null or "asc" or "desc"))
    {
        return Results.BadRequest(new { error = "Invalid trading filter." });
    }

    return Results.Ok(await store.ReadTradesAsync(days ?? 30, character, kind, page ?? 1, ct, sort, dir == "asc"));
});
app.MapPost("/api/lots", async (DashboardStore store, HttpContext context, CancellationToken ct) =>
{
    if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
    NewCostLot? lot;
    try
    {
        lot = await context.Request.ReadFromJsonAsync<NewCostLot>(ct);
    }
    catch (System.Text.Json.JsonException)
    {
        lot = null;
    }

    var note = string.IsNullOrWhiteSpace(lot?.Note) ? null : lot.Note.Trim();
    var today = DateOnly.FromDateTime(DateTime.UtcNow);
    if (lot is null || lot.ItemString is null || lot.ItemString.Length > 100
        || !System.Text.RegularExpressions.Regex.IsMatch(lot.ItemString, "^[ip]:[0-9]{1,10}(:[-0-9:]*)?$")
        || lot.Quantity is < 1 or > 1_000_000 || lot.UnitPrice is < 0 or > 100_000_000_000
        || lot.AcquiredOn is { } date && (date < new DateOnly(2004, 1, 1) || date > today.AddDays(1))
        || note?.Length > 200)
    {
        return Results.BadRequest(new { error = "Invalid lot. Check quantity, price, date and note." });
    }

    var id = await store.AddLotAsync(lot with { Note = note }, ct);
    return Results.Created($"/api/lots/{id}", new { id });
});
app.MapDelete("/api/lots/{id:long}", async (long id, DashboardStore store, CancellationToken ct) =>
    await store.DeleteLotAsync(id, ct) ? Results.NoContent() : Results.NotFound());
app.MapPut("/api/soulbound", async (DashboardStore store, HttpContext context, CancellationToken ct) =>
{
    if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
    SoulboundItem? item;
    try
    {
        item = await context.Request.ReadFromJsonAsync<SoulboundItem>(ct);
    }
    catch (System.Text.Json.JsonException)
    {
        item = null;
    }

    if (item?.ItemString is not { Length: <= 100 } itemString
        || !System.Text.RegularExpressions.Regex.IsMatch(itemString, "^[ip]:[0-9]{1,10}(:[-0-9:]*)?$")
        || item.BoundUnits is < 0 or > 1_000_000)
    {
        return Results.BadRequest(new { error = "Invalid soulbound status." });
    }

    await store.SetSoulboundAsync(itemString, item.BoundUnits, ct);
    return Results.NoContent();
});
app.MapGet("/api/whitelist", (DashboardStore store, CancellationToken ct) => store.ReadWhitelistAsync(ct));
app.MapGet("/api/trading", async (DashboardStore store, long? liquid, long? equity, long? reserve, CancellationToken ct) =>
{
    const long MaxGold = 100_000_000_000;
    if (liquid is not (>= 0 and <= MaxGold) || equity is not (>= 0 and <= MaxGold) || reserve is not (>= 0 and <= MaxGold))
    {
        return Results.BadRequest(new { error = "Invalid gold amounts." });
    }

    var settings = new TradingSettings();
    var budget = new TradingBudget(liquid.Value, Math.Max(equity.Value, liquid.Value), reserve.Value);
    var (items, scannedAt) = await store.ReadTradingSeriesAsync(ct);
    return Results.Ok(new TradingPage(settings, budget, budget.Spendable, scannedAt,
        TradingEngine.Evaluate(items, settings, budget), TradingEngine.Replay(items, settings, budget)));
});
app.MapGet("/api/items/untracked", async (DashboardStore store, string? search, int? page, string? sort, string? dir, CancellationToken ct) =>
    search?.Length > 100 || page is < 1 or > 10000
        || sort is not null && !DashboardStore.UntrackedSortColumns.ContainsKey(sort) || dir is not (null or "asc" or "desc")
        ? Results.BadRequest(new { error = "Invalid search." })
        : Results.Ok(await store.ReadUntrackedAsync(search, page ?? 1, ct, sort, dir == "asc")));
app.MapPut("/api/whitelist/settings", async (DashboardStore store, HttpContext context, CancellationToken ct) =>
{
    if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
    WhitelistSetting? setting;
    try
    {
        setting = await context.Request.ReadFromJsonAsync<WhitelistSetting>(ct);
    }
    catch (System.Text.Json.JsonException)
    {
        setting = null;
    }

    if (setting?.Enabled is not { } enabled) return Results.BadRequest(new { error = "Invalid whitelist setting." });
    return await store.SetWhitelistEnabledAsync(enabled, ct)
        ? Results.NoContent()
        : Results.Conflict(new { error = "Track at least one item before turning filtering on." });
});
app.MapPut("/api/whitelist/items/{itemId:int}", async (int itemId, DashboardStore store, HttpContext context, CancellationToken ct) =>
{
    string? note = null;
    if (context.Request.ContentLength is > 0)
    {
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(415);
        try
        {
            note = (await context.Request.ReadFromJsonAsync<WhitelistNote>(ct))?.Note?.Trim();
        }
        catch (System.Text.Json.JsonException)
        {
            return Results.BadRequest(new { error = "Invalid note." });
        }
    }

    if (itemId <= 0 || note?.Length > 200) return Results.BadRequest(new { error = "Invalid item or note." });
    return await store.AddWhitelistItemAsync(itemId, string.IsNullOrEmpty(note) ? null : note, ct)
        ? Results.NoContent()
        : Results.NotFound(new { error = "Unknown item id. Only items seen in TSM price data can be tracked." });
});
app.MapDelete("/api/whitelist/items/{itemId:int}", async (int itemId, DashboardStore store, CancellationToken ct) =>
    await store.RemoveWhitelistItemAsync(itemId, ct)
        ? Results.NoContent()
        : Results.Conflict(new { error = "Not removed: item isn't tracked, or it's the last one while filtering is on." }));
app.Run();

internal sealed record WhitelistSetting(bool? Enabled);
internal sealed record WhitelistNote(string? Note);
