using Npgsql;
using TsmDashboard;
using TsmDataExtractor.Csv;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

[Collection("Database")]
public class RealmScansTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Blizzard_snapshots_replace_tsm_scans_carry_market_value_and_mark_missing_items_unlisted()
    {
        var tsm = new Dictionary<int, List<ScanPoint>>
        {
            [1] = [new(T0, 100, 120), new(T0.AddHours(3), 90, 110), new(T0.AddHours(6), 80, 105)],
            [2] = [new(T0, 50, 60)],
        };
        (DateTime, DateTime, bool)[] snapshots = [(T0.AddHours(5), T0.AddHours(5), true), (T0.AddHours(7), T0.AddHours(7), true)];
        AhPoint[] blizzard = [new(T0.AddHours(5), 1, 95), new(T0.AddHours(7), 1, 85), new(T0.AddHours(5), 2, 55)];

        var series = RealmScans.Merge([1, 2], tsm, snapshots, blizzard);

        Assert.Equal([new(T0, 100, 120), new(T0.AddHours(3), 90, 110), new(T0.AddHours(5), 95, 110), new(T0.AddHours(7), 85, 105)], series[1]);
        Assert.Equal([new(T0, 50, 60), new(T0.AddHours(5), 55, 60), new(T0.AddHours(7), null, 60)], series[2]);
    }

    [Fact]
    public void Whitelisted_snapshots_from_before_an_item_was_tracked_do_not_cover_it()
    {
        var tsm = new Dictionary<int, List<ScanPoint>> { [1] = [new(T0, 100, 120), new(T0.AddHours(3), 90, 110)] };
        (DateTime, DateTime, bool)[] snapshots = [(T0.AddHours(1), T0.AddHours(1), true), (T0.AddHours(4), T0.AddHours(4), true)];

        var series = RealmScans.Merge([1], tsm, snapshots, [new(T0.AddHours(4), 1, 70)],
            new Dictionary<int, DateTime> { [1] = T0.AddHours(2) });

        Assert.Equal([new(T0, 100, 120), new(T0.AddHours(3), 90, 110), new(T0.AddHours(4), 70, 110)], series[1]);
    }

    [Fact]
    public void Fresh_tsm_prices_are_kept_when_the_latest_blizzard_snapshot_is_older()
    {
        var tsm = new Dictionary<int, List<ScanPoint>> { [1] = [new(T0, 100, 120), new(T0.AddHours(2), 90, 110)] };
        (DateTime, DateTime, bool)[] snapshots = [(T0.AddHours(1), T0.AddHours(1), true)];

        var series = RealmScans.Merge([1], tsm, snapshots, [new(T0.AddHours(1), 1, 80)]);

        Assert.Equal([new(T0, 100, 120), new(T0.AddHours(1), 80, 120), new(T0.AddHours(2), 90, 110)], series[1]);
    }

    [Fact]
    public async Task Dashboard_uses_only_the_configured_blizzard_house_and_keeps_the_tsm_market_value()
    {
        var configured = Environment.GetEnvironmentVariable("TSM_TEST_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(configured), "TSM_TEST_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        var connectionString = ConnectionStrings.Normalize(configured!);
        PriceImporter.Migrate(connectionString);
        await using var database = NpgsqlDataSource.Create(connectionString);
        var game = $"test-{Guid.NewGuid():N}";
        const string realm = "normal-alliance";
        var item = Random.Shared.Next(800_000_000, 900_000_000);
        var at = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var target = new AuctionTarget(game, "eu", realm, 111);
        var tsm = PriceFileParser.Parse(new StringReader($"""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            {item},Test item,120,100,100,120,{at.AddHours(-2):O}
            """));
        await new PriceImporter(database, useWhitelist: false).ImportAsync(
            new DataSource(game, "eu", realm, PriceScope.Realm, EntityType.Item), tsm, "test", ct);
        await using var store = new DashboardStore(connectionString, connectionString, game, "eu", realm, houseId: 111);
        Assert.True(await store.AddWhitelistItemAsync(item, null, ct));
        var importer = new AuctionImporter(database, useWhitelist: true);
        await importer.ImportAsync(target, new AuctionSnapshot(at, [new(1, item, 1, 80, "LONG")]), ct);
        await importer.ImportAsync(target with { HouseId = 110 }, new AuctionSnapshot(at, [new(2, item, 1, 1, "LONG")]), ct);

        var tracked = Assert.Single((await store.ReadWhitelistAsync(ct)).Items, i => i.ItemId == item);
        Assert.Equal((80L, 120L, at.UtcDateTime), (tracked.RealmMinBuyout, tracked.RealmMarketValue, tracked.ScannedAt));
        var (items, _) = await store.ReadTradingSeriesAsync(ct);
        Assert.Equal(new ScanPoint(at.UtcDateTime, 80, 120), Assert.Single(items, i => i.ItemId == item).Scans[^1]);
    }
}
