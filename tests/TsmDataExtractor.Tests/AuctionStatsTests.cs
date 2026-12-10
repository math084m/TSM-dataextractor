using System.Text;
using Npgsql;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

[Collection("Database")]
public class AuctionStatsTests
{
    private static AuctionListing Listing(long id, int item, int quantity, long price, string left = "LONG") => new(id, item, quantity, price, left);

    [Fact]
    public async Task Parses_regular_and_commodity_listings_and_skips_variants_and_bid_only()
    {
        var regular = await BlizzardAuctionClient.ParseAsync(Stream("""
            {"auctions":[
              {"id":1,"item":{"id":10},"buyout":301,"quantity":2,"time_left":"SHORT"},
              {"id":2,"item":{"id":10,"bonus_lists":[12725]},"buyout":50,"quantity":1,"time_left":"LONG"},
              {"id":3,"item":{"id":11},"bid":40,"quantity":1,"time_left":"LONG"}]}
            """), TestContext.Current.CancellationToken);
        var commodities = await BlizzardAuctionClient.ParseAsync(Stream("""
            {"auctions":[{"id":4,"item":{"id":20},"quantity":7,"unit_price":50,"time_left":"VERY_LONG"}]}
            """), TestContext.Current.CancellationToken);
        var empty = await BlizzardAuctionClient.ParseAsync(Stream("""{"id":112}"""), TestContext.Current.CancellationToken);

        Assert.Equal([new AuctionListing(1, 10, 2, 151, "SHORT")], regular);
        Assert.Equal([new AuctionListing(4, 20, 7, 50, "VERY_LONG")], commodities);
        Assert.Empty(empty);
    }

    [Fact]
    public void Stats_measure_depth_and_quantity_weighted_median_and_diff_listings()
    {
        AuctionListing[] previous = [Listing(1, 10, 5, 100), Listing(2, 10, 3, 104, "SHORT"), Listing(3, 30, 4, 9)];
        AuctionListing[] current = [Listing(1, 10, 5, 100), Listing(4, 10, 10, 120), Listing(5, 10, 1, 200, "SHORT")];

        var first = Assert.Single(AuctionStats.Compute(current, null));
        Assert.Equal(new AuctionItemStats(10, 3, 16, 100, 120, 5, 5, 15, 1, null, null, null), first);

        var stats = AuctionStats.Compute(current, previous);
        Assert.Equal(new AuctionItemStats(10, 3, 16, 100, 120, 5, 5, 15, 1, 11, 3, 0), stats[0]);
        Assert.Equal(new AuctionItemStats(30, 0, 0, null, null, 0, 0, 0, 0, 0, 4, 4), stats[1]);
    }

    [Fact]
    public async Task Imports_newer_snapshots_once_diffs_against_the_previous_and_honors_the_whitelist()
    {
        var connectionString = Environment.GetEnvironmentVariable("TSM_TEST_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), "TSM_TEST_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        PriceImporter.Migrate(connectionString!);
        await using var database = NpgsqlDataSource.Create(connectionString!);
        var target = new AuctionTarget("test", "eu", $"ah-{Guid.NewGuid():N}", 111);
        var importer = new AuctionImporter(database, useWhitelist: false);
        var at = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);

        Assert.Null(await importer.ReadLatestAsync(target, ct));
        var first = await importer.ImportAsync(target, new AuctionSnapshot(at, [Listing(1, 10, 5, 100), Listing(2, 20, 1, 7)]), ct);
        Assert.Equal((ImportOutcome.Imported, 2, 2), (first.Outcome, first.Listings, first.Items));
        Assert.Equal(ImportOutcome.AlreadyImported,
            (await importer.ImportAsync(target, new AuctionSnapshot(at.AddHours(-1), [Listing(9, 10, 1, 1)]), ct)).Outcome);

        await importer.ImportAsync(target, new AuctionSnapshot(at.AddHours(1), [Listing(3, 10, 2, 90)]), ct);
        Assert.Equal(at.AddHours(1), await importer.ReadLatestAsync(target, ct));
        await using (var connection = await database.OpenConnectionAsync(ct))
        await using (var command = new NpgsqlCommand("""
            SELECT a.item_id, a.listings, a.min_unit_price, a.new_quantity, a.gone_quantity, s.previous_last_modified
            FROM ah_item_stats a JOIN ah_snapshots s ON s.id = a.snapshot_id
            WHERE s.realm = @realm AND s.last_modified = @at ORDER BY a.item_id
            """, connection))
        {
            command.Parameters.AddWithValue("realm", target.Realm);
            command.Parameters.AddWithValue("at", at.AddHours(1).UtcDateTime);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<(int, int, long?, int, int, DateTime)>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add((reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.GetInt32(3), reader.GetInt32(4), reader.GetDateTime(5)));
            }

            Assert.Equal([(10, 1, 90L, 2, 5, at.UtcDateTime), (20, 0, null, 0, 1, at.UtcDateTime)], rows);
        }

        var whitelisted = 800_000_000 + Random.Shared.Next(1_000_000);
        await using (var add = database.CreateCommand("INSERT INTO item_whitelist (item_id) VALUES (@id) ON CONFLICT DO NOTHING"))
        {
            add.Parameters.AddWithValue("id", whitelisted);
            await add.ExecuteNonQueryAsync(ct);
        }

        var filtered = await new AuctionImporter(database, useWhitelist: true).ImportAsync(target,
            new AuctionSnapshot(at.AddHours(2), [Listing(4, whitelisted, 1, 5), Listing(5, 10, 1, 5)]), ct);
        Assert.Equal((1, true), (filtered.Listings, filtered.WhitelistApplied));
    }

    private static MemoryStream Stream(string json) => new(Encoding.UTF8.GetBytes(json));
}
