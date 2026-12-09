using Npgsql;
using TsmDashboard;
using TsmDataExtractor.Csv;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

[Collection("Database")]
public class DashboardTests
{
    [Fact]
    public async Task Dashboard_preserves_empty_locations_variants_and_unknown_items()
    {
        var (priceConnection, ledgerConnection) = Connections();
        var ct = TestContext.Current.CancellationToken;
        var realm = $"dashboard-{Guid.NewGuid():N}";
        var game = $"dashboard-{Guid.NewGuid():N}";
        PriceImporter.Migrate(priceConnection);
        LedgerImporter.Migrate(ledgerConnection);
        await using var priceDb = NpgsqlDataSource.Create(priceConnection);
        await using var ledgerDb = NpgsqlDataSource.Create(ledgerConnection);
        var source = new DataSource(game, "eu", realm, PriceScope.Realm, EntityType.Item);
        await new PriceImporter(priceDb).ImportAsync(source, PriceFileParser.Parse(new StringReader("""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            6373,Elixir of Fire Power,400,390,400,380,2026-12-09T10:00:00Z
            """)), "test", ct);
        var saved = DateTime.UtcNow;
        await new LedgerImporter(ledgerDb).ImportInventoryAsync(new LedgerTarget(game, "eu", realm), saved,
        [
            new("Alt", "bags", new Dictionary<string, int> { ["i:6373"] = 60, ["i:6373:7"] = 2, ["i:999999"] = 3 }),
            new("Alt", "bank", new Dictionary<string, int>()),
            new("Main", "mail", new Dictionary<string, int> { ["i:6373"] = 4 }),
        ], ct);
        await new LedgerImporter(ledgerDb).ImportCharacterMoneyAsync(new LedgerTarget(game, "eu", realm), saved,
            [new("Alt", 1234567), new("Gold Only", 50)], ct);
        await using var store = new DashboardStore(priceConnection, ledgerConnection, game, "eu", realm);
        var dashboard = await store.ReadAsync(ct);
        Assert.Equal([("Alt", 1234567L), ("Gold Only", 50L)], dashboard.Gold.Select(g => (g.Character, g.Copper)));
        Assert.True(dashboard.PricesAvailable);
        Assert.Equal(3, dashboard.Locations.Count);
        Assert.Empty(Assert.Single(dashboard.Locations, l => l.Location == "bank").Items);
        var bags = Assert.Single(dashboard.Locations, l => l.Location == "bags");
        Assert.Equal(60, Assert.Single(bags.Items, i => i.ItemString == "i:6373").Quantity);
        Assert.Equal(2, Assert.Single(bags.Items, i => i.ItemString == "i:6373:7").Quantity);
        Assert.Equal(3, Assert.Single(bags.Items, i => i.ItemString == "i:999999").Quantity);
        var price = Assert.Single(dashboard.Prices);
        Assert.Equal(("Elixir of Fire Power", 400L), (price.Name, price.MarketValue));
        Assert.Equal(["Alt", "Gold Only", "Main"], dashboard.Characters);
        Assert.Equal(new ItemCost("i:6373", 64, 0, 0m, 0, 0m, 64), Assert.Single(dashboard.Costs, c => c.ItemString == "i:6373"));

        var lotId = await store.AddLotAsync(new NewCostLot("i:6373", 10, 350, new DateOnly(2026, 12, 1), "Bought before TSM"), ct);
        var withLot = await store.ReadAsync(ct);
        Assert.Equal(new ItemCost("i:6373", 64, 0, 0m, 10, 3500m, 54) { HeldSince = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) },
            Assert.Single(withLot.Costs, c => c.ItemString == "i:6373"));
        var lot = Assert.Single(withLot.Lots);
        Assert.Equal((lotId, 10, 350L, new DateOnly(2026, 12, 1), "Bought before TSM"), (lot.Id, lot.Quantity, lot.UnitPrice, lot.AcquiredOn, lot.Note));
        await using var otherRealm = new DashboardStore(priceConnection, ledgerConnection, game, "eu", realm + "-other");
        Assert.False(await otherRealm.DeleteLotAsync(lotId, ct));
        Assert.True(await store.DeleteLotAsync(lotId, ct));
        Assert.Empty((await store.ReadAsync(ct)).Lots);

        await store.SetSoulboundAsync("i:6373", 1, ct);
        await store.SetSoulboundAsync("i:6373", 2, ct);
        Assert.Equal([new SoulboundItem("i:6373", 2)], (await store.ReadAsync(ct)).Soulbound);
        Assert.Empty((await otherRealm.ReadAsync(ct)).Soulbound);
        await store.SetSoulboundAsync("i:6373", 0, ct);
        Assert.Empty((await store.ReadAsync(ct)).Soulbound);

        await using var offline = new DashboardStore(
            "Host=127.0.0.1;Port=1;Database=missing;Username=test;Timeout=1;Pooling=false", ledgerConnection, game, "eu", realm);
        var withoutPrices = await offline.ReadAsync(ct);
        Assert.False(withoutPrices.PricesAvailable);
        Assert.Empty(withoutPrices.Prices);
        Assert.Equal(3, withoutPrices.Locations.Count);
    }

    [Fact]
    public async Task Trading_totals_cover_all_pages_and_honor_character_kind_and_time_filters()
    {
        var (priceConnection, ledgerConnection) = Connections();
        var ct = TestContext.Current.CancellationToken;
        LedgerImporter.Migrate(ledgerConnection);
        await using var ledgerDb = NpgsqlDataSource.Create(ledgerConnection);
        var realm = $"dashboard-{Guid.NewGuid():N}";
        var target = new LedgerTarget("test", "eu", realm);
        var importer = new LedgerImporter(ledgerDb);
        var now = DateTimeOffset.UtcNow;
        var buys = Enumerable.Range(1, 55).Select(index =>
            new LedgerItemRow("i:6373", EntityType.Item, 6373, 1, 2, 325, "Seller", "Main", now, "Auction", index)).ToList();
        buys.Add(new LedgerItemRow("i:6373", EntityType.Item, 6373, 1, 100, 325, "Seller", "Alt", now, "Auction", 1));
        buys.Add(new LedgerItemRow("i:6373", EntityType.Item, 6373, 1, 1000, 325, "Seller", "Main", now.AddDays(-40), "Auction", 1));
        await importer.ImportAsync(target, new LedgerFile(LedgerKind.Buy, "Normal", buys, []), ct);
        await importer.ImportAsync(target, new LedgerFile(LedgerKind.Sale, "Normal",
            [new("i:6373", EntityType.Item, 6373, 1, 3, 500, "Buyer", "Main", now, "Auction", 1)], []), ct);
        await importer.ImportAsync(target, new LedgerFile(LedgerKind.Expense, "Normal", [],
            [new("Repairs", 100, null, "Main", now, 1)]), ct);

        await using var store = new DashboardStore(priceConnection, ledgerConnection, "test", "eu", realm);
        var first = await store.ReadTradesAsync(30, "Main", "", 1, ct);
        Assert.Equal(57L, first.Summary.Events);
        Assert.Equal(35750m, first.Summary.Bought);
        Assert.Equal(1500m, first.Summary.Sold);
        Assert.Equal(100m, first.Summary.Expense);
        Assert.Equal(50, first.Events.Count);
        Assert.Equal(7, (await store.ReadTradesAsync(30, "Main", "", 2, ct)).Events.Count);
        Assert.Equal(55L, (await store.ReadTradesAsync(30, "Main", "buy", 1, ct)).Summary.Events);
        Assert.Equal(58L, (await store.ReadTradesAsync(0, "Main", "", 1, ct)).Summary.Events);
        Assert.Equal(0L, (await store.ReadTradesAsync(30, "Main' OR 1=1 --", "", 1, ct)).Summary.Events);
        Assert.Equal(35750m, Assert.Single(first.Days).Bought);
        Assert.Equal("sale", (await store.ReadTradesAsync(30, "Main", "", 1, ct, "amount")).Events[0].Kind);
        Assert.Equal("expense", (await store.ReadTradesAsync(30, "Main", "", 1, ct, "amount", ascending: true)).Events[0].Kind);
        Assert.Equal(7, (await store.ReadTradesAsync(30, "Main", "", 2, ct, "amount", ascending: true)).Events.Count);
        var dashboard = await store.ReadAsync(ct);
        Assert.Contains("Alt", dashboard.Characters);
        Assert.Contains("Main", dashboard.Characters);
    }

    [Fact]
    public async Task Prices_fall_back_to_region_and_whitelist_can_be_managed()
    {
        var (priceConnection, ledgerConnection) = Connections();
        var ct = TestContext.Current.CancellationToken;
        var realm = $"dashboard-{Guid.NewGuid():N}";
        var game = $"dashboard-{Guid.NewGuid():N}";
        PriceImporter.Migrate(priceConnection);
        LedgerImporter.Migrate(ledgerConnection);
        await using var priceDb = NpgsqlDataSource.Create(priceConnection);
        await using var ledgerDb = NpgsqlDataSource.Create(ledgerConnection);
        var onRealm = 800_000_000 + Random.Shared.Next(1_000_000) * 2;
        var regionOnly = onRealm + 1;
        var importer = new PriceImporter(priceDb, useWhitelist: false);
        await importer.ImportAsync(new DataSource(game, "eu", realm, PriceScope.Realm, EntityType.Item), PriceFileParser.Parse(new StringReader($"""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            {onRealm},Realm Item,400,390,400,380,2026-12-09T10:00:00Z
            """)), "test", ct);
        await importer.ImportAsync(new DataSource(game, "eu", null, PriceScope.Region, EntityType.Item), PriceFileParser.Parse(new StringReader($"""
            itemId,name,marketValue,historical,avgSalePrice,saleRate,soldPerDay,updatedAt
            {onRealm},Realm Item,999,999,999,0.5,2,2026-12-09T03:00:00Z
            {regionOnly},Region Item,700,700,650,0.25,4.5,2026-12-09T03:00:00Z
            """)), "test", ct);
        await new LedgerImporter(ledgerDb).ImportInventoryAsync(new LedgerTarget(game, "eu", realm), DateTime.UtcNow,
            [new("Alt", "bags", new Dictionary<string, int> { [$"i:{onRealm}"] = 1, [$"i:{regionOnly}"] = 1 })], ct);
        await using var store = new DashboardStore(priceConnection, ledgerConnection, game, "eu", realm);

        var prices = (await store.ReadAsync(ct)).Prices.ToDictionary(p => p.EntityId);
        Assert.Equal((400L, "realm", false), (prices[onRealm].MarketValue, prices[onRealm].PriceSource, prices[onRealm].Whitelisted));
        Assert.Equal((700L, "region"), (prices[regionOnly].MarketValue, prices[regionOnly].PriceSource));
        Assert.Equal(("post", 389L, 2m), (prices[onRealm].Advice!.Action, prices[onRealm].Advice!.PostAt, prices[onRealm].SoldPerDay));

        await new LedgerImporter(ledgerDb).ImportAsync(new LedgerTarget(game, "eu", realm), new LedgerFile(LedgerKind.Buy, "Normal",
            [new($"i:{onRealm}", EntityType.Item, onRealm, 1, 5, 350, "Seller", "Alt", DateTimeOffset.UtcNow, "Auction", 1)], []), ct);
        var history = await store.ReadItemHistoryAsync(onRealm, ct);
        Assert.True(history.PricesAvailable);
        Assert.Equal((400L, 390L), (Assert.Single(history.Scans).MarketValue, history.Scans[0].MinBuyout));
        Assert.Equal((999L, 2m), (Assert.Single(history.Region).AvgSalePrice, history.Region[0].SoldPerDay));
        Assert.Equal(("buy", 5L, 350L), (Assert.Single(history.Trades).Kind, history.Trades[0].Quantity, history.Trades[0].UnitPrice));

        Assert.False(await store.AddWhitelistItemAsync(regionOnly + 2_000_000, null, ct));
        Assert.True(await store.AddWhitelistItemAsync(regionOnly, "test note", ct));
        var untracked = await store.ReadUntrackedAsync("", 1, ct);
        Assert.Equal((1L, onRealm, 1998L), (untracked.Total, Assert.Single(untracked.Items).ItemId, untracked.Items[0].GoldPerDay));
        Assert.Equal(0L, (await store.ReadUntrackedAsync("Region", 1, ct)).Total);
        Assert.Equal(1L, (await store.ReadUntrackedAsync("realm_", 1, ct)).Total + (await store.ReadUntrackedAsync(onRealm.ToString(), 1, ct)).Total);
        Assert.True((await store.ReadAsync(ct)).Prices.Single(p => p.EntityId == regionOnly).Whitelisted);
        var tracked = Assert.Single((await store.ReadWhitelistAsync(ct)).Items, i => i.ItemId == regionOnly);
        Assert.Equal(("Region Item", "test note", 700L, 4.5m, (long?)null), (tracked.Name, tracked.Note, tracked.RegionMarketValue, tracked.SoldPerDay, tracked.RealmMarketValue));

        try
        {
            Assert.True(await store.SetWhitelistEnabledAsync(true, ct));
            Assert.True((await store.ReadWhitelistAsync(ct)).Enabled);
        }
        finally
        {
            Assert.True(await store.SetWhitelistEnabledAsync(false, ct));
        }

        Assert.True(await store.RemoveWhitelistItemAsync(regionOnly, ct));
        Assert.False(await store.RemoveWhitelistItemAsync(regionOnly, ct));

        var trending = onRealm + 4;
        foreach (var (value, at) in new[] { (300, DateTime.UtcNow.AddDays(-2)), (330, DateTime.UtcNow.AddMinutes(-5)) })
        {
            await importer.ImportAsync(new DataSource(game, "eu", realm, PriceScope.Realm, EntityType.Item), PriceFileParser.Parse(new StringReader($"""
                itemId,name,marketValue,minBuyout,recent,historical,updatedAt
                {trending},Trend Item,{value},{value},{value},{value},{at:yyyy-MM-ddTHH:mm:ssZ}
                """)), "test", ct);
        }
        Assert.True(await store.AddWhitelistItemAsync(trending, null, ct));
        var trend = Assert.Single((await store.ReadWhitelistAsync(ct)).Items, i => i.ItemId == trending);
        Assert.Equal([300L, 330L], trend.Trend);
        Assert.Equal(0.05m, trend.TrendChange);
        var series = Assert.Single((await store.ReadTradingSeriesAsync(ct)).Items, s => s.ItemId == trending);
        Assert.Equal([300L, 330L], series.Scans.Select(s => s.MinBuyout!.Value));
        Assert.True(await store.RemoveWhitelistItemAsync(trending, ct));
    }

    private static (string Prices, string Ledger) Connections()
    {
        var prices = Environment.GetEnvironmentVariable("TSM_TEST_CONNECTION_STRING");
        var ledger = Environment.GetEnvironmentVariable("TSM_TEST_LEDGER_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(prices) || string.IsNullOrWhiteSpace(ledger),
            "TSM_TEST_CONNECTION_STRING and TSM_TEST_LEDGER_CONNECTION_STRING are not set.");
        return (ConnectionStrings.Normalize(prices!), ConnectionStrings.Normalize(ledger!));
    }
}
