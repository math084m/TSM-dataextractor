using Npgsql;
using TsmDataExtractor.Csv;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

/// <summary>Runs against a disposable PostgreSQL database set in TSM_TEST_CONNECTION_STRING; skipped otherwise.</summary>
[Collection("Database")]
public class PriceImporterTests
{
    private static readonly string? ConnectionString = Environment.GetEnvironmentVariable("TSM_TEST_CONNECTION_STRING");

    [Fact]
    public async Task Imports_snapshot_once_and_keeps_names_up_to_date()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ConnectionString), "TSM_TEST_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        PriceImporter.Migrate(ConnectionString!);
        await using var database = NpgsqlDataSource.Create(ConnectionString!);
        var importer = new PriceImporter(database);
        var realm = $"test-{Guid.NewGuid():N}";
        var source = new DataSource("test", "us", realm, PriceScope.Realm, EntityType.Item);

        var first = Parse("""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            1,Old Name,100,90,95,80,2026-12-08T15:18:09Z
            2,,4384761308,0,0,50,2026-12-08T15:18:09Z
            """);
        var second = Parse("""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            1,New Name,110,100,105,85,2026-12-08T18:18:09Z
            """);

        Assert.Equal(ImportOutcome.Imported, (await importer.ImportAsync(source, first, "test", ct)).Outcome);
        Assert.Equal(ImportOutcome.AlreadyImported, (await importer.ImportAsync(source, first, "test", ct)).Outcome);
        Assert.Equal(ImportOutcome.Imported, (await importer.ImportAsync(source, second, "test", ct)).Outcome);

        await using var command = database.CreateCommand("""
            SELECT entity_id, name, market_value FROM latest_auction_prices WHERE realm = @realm ORDER BY entity_id
            """);
        command.Parameters.AddWithValue("realm", realm);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal((1, "New Name", 110L), (reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2)));
        Assert.False(await reader.ReadAsync(ct));

        await using var history = database.CreateCommand("""
            SELECT count(*) FROM snapshots s JOIN data_sources ds ON ds.id = s.data_source_id WHERE ds.realm = @realm
            """);
        history.Parameters.AddWithValue("realm", realm);
        Assert.Equal(2L, await history.ExecuteScalarAsync(ct));
    }

    [Fact]
    public async Task Rolls_up_old_snapshots_into_daily_prices_and_merges_late_ones()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ConnectionString), "TSM_TEST_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        PriceImporter.Migrate(ConnectionString!);
        await using var database = NpgsqlDataSource.Create(ConnectionString!);
        var importer = new PriceImporter(database);
        var realm = $"test-{Guid.NewGuid():N}";
        var source = new DataSource("test", "us", realm, PriceScope.Realm, EntityType.Item);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var oldDay = today.AddDays(-20);

        PriceFile Snapshot(DateOnly day, int hour, long marketValue, long minBuyout) => Parse($"""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            1,Copper Ore,{marketValue},{minBuyout},{marketValue},100,{day:yyyy-MM-dd}T{hour:00}:00:00Z
            """);

        await importer.ImportAsync(source, Snapshot(oldDay, 2, 100, 0), "test", ct);
        await importer.ImportAsync(source, Snapshot(oldDay, 4, 200, 150), "test", ct);
        await importer.ImportAsync(source, Snapshot(today, 0, 500, 450), "test", ct);

        Assert.True(await importer.RollUpAsync(today.AddDays(-14), ct) >= 2);
        Assert.Equal((2, 150L, 100L, 200L, 150L), await ReadDailyAsync(database, realm, oldDay, ct));

        await importer.ImportAsync(source, Snapshot(oldDay, 6, 300, 120), "test", ct);
        await importer.RollUpAsync(today.AddDays(-14), ct);
        Assert.Equal((3, 200L, 100L, 300L, 120L), await ReadDailyAsync(database, realm, oldDay, ct));

        await using var remaining = database.CreateCommand("""
            SELECT count(*) FROM snapshots s JOIN data_sources ds ON ds.id = s.data_source_id WHERE ds.realm = @realm
            """);
        remaining.Parameters.AddWithValue("realm", realm);
        Assert.Equal(1L, await remaining.ExecuteScalarAsync(ct));

        await using var byDay = database.CreateCommand("""
            SELECT day, market_value_avg FROM auction_prices_by_day WHERE realm = @realm AND entity_id = 1 ORDER BY day
            """);
        byDay.Parameters.AddWithValue("realm", realm);
        await using var reader = await byDay.ExecuteReaderAsync(ct);
        var days = new List<(DateOnly, long)>();
        while (await reader.ReadAsync(ct))
        {
            days.Add((reader.GetFieldValue<DateOnly>(0), reader.GetInt64(1)));
        }

        Assert.Equal([(oldDay, 200L), (today, 500L)], days);
    }

    [Fact]
    public async Task Rollup_folds_snapshots_into_hour_of_week_profile()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ConnectionString), "TSM_TEST_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        PriceImporter.Migrate(ConnectionString!);
        await using var database = NpgsqlDataSource.Create(ConnectionString!);
        var importer = new PriceImporter(database);
        var realm = $"test-{Guid.NewGuid():N}";
        var source = new DataSource("test", "us", realm, PriceScope.Realm, EntityType.Item);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        PriceFile Snapshot(DateOnly day, int hour, long minBuyout) => Parse($"""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            1,Copper Ore,100,{minBuyout},100,100,{day:yyyy-MM-dd}T{hour:00}:00:00Z
            """);

        // Same weekday, 04:00 and 05:00 UTC share a bucket; 06:00 starts the next one.
        await importer.ImportAsync(source, Snapshot(today.AddDays(-28), 4, 50), "test", ct);
        await importer.ImportAsync(source, Snapshot(today.AddDays(-21), 5, 200), "test", ct);
        await importer.ImportAsync(source, Snapshot(today.AddDays(-21), 4, 0), "test", ct);
        await importer.ImportAsync(source, Snapshot(today.AddDays(-21), 6, 100), "test", ct);
        await importer.ImportAsync(source, Snapshot(today.AddDays(-7), 4, 100), "test", ct);
        await importer.RollUpAsync(today.AddDays(-14), ct);

        var bucket = ((int)today.DayOfWeek + 6) % 7 * 12 + 2;
        await using var command = database.CreateCommand("""
            SELECT bucket, samples, listed, listed_share, buyout_to_market, log_ratio_stddev
            FROM auction_price_profile_stats WHERE realm = @realm AND entity_id = 1 ORDER BY bucket
            """);
        command.Parameters.AddWithValue("realm", realm);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<(int Bucket, int Samples, int Listed, double Share, double Ratio, double? StdDev)>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add((reader.GetInt16(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetDouble(3), reader.GetDouble(4),
                reader.IsDBNull(5) ? null : reader.GetDouble(5)));
        }

        Assert.Equal([bucket, bucket + 1], rows.Select(r => r.Bucket));
        var main = rows[0];
        Assert.Equal((4, 3, 0.75), (main.Samples, main.Listed, main.Share));
        Assert.Equal(1.0, main.Ratio, 9);
        Assert.Equal(Math.Log(2), main.StdDev!.Value, 9);
        Assert.Equal((1, 1, 1.0, (double?)null), (rows[1].Samples, rows[1].Listed, rows[1].Ratio, rows[1].StdDev));
    }

    [Fact]
    public async Task Whitelist_stores_only_whitelisted_items()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ConnectionString), "TSM_TEST_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        PriceImporter.Migrate(ConnectionString!);
        await using var database = NpgsqlDataSource.Create(ConnectionString!);
        var gameType = $"wl-{Guid.NewGuid():N}";
        var source = new DataSource(gameType, "us", "realm", PriceScope.Realm, EntityType.Item);
        var first = 900_000_000 + Random.Shared.Next(1_000_000) * 2;
        var second = first + 1;
        var file = Parse($"""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            {first},Kept,100,90,95,80,2026-12-08T15:18:09Z
            {second},Dropped,200,190,195,180,2026-12-08T15:18:09Z
            """);

        await using (var clear = database.CreateCommand("DELETE FROM item_whitelist WHERE item_id IN (@a, @b)"))
        {
            clear.Parameters.AddWithValue("a", first);
            clear.Parameters.AddWithValue("b", second);
            await clear.ExecuteNonQueryAsync(ct);
        }

        await using (var add = database.CreateCommand("INSERT INTO item_whitelist (item_id) VALUES (@id)"))
        {
            add.Parameters.AddWithValue("id", first);
            await add.ExecuteNonQueryAsync(ct);
        }

        var result = await new PriceImporter(database, useWhitelist: true).ImportAsync(source, file, "test", ct);

        Assert.Equal((ImportOutcome.Imported, 2, 1, true), (result.Outcome, result.RowCount, result.StoredCount, result.WhitelistApplied));
        await using var prices = database.CreateCommand("""
            SELECT string_agg(p.entity_id::text, ','), max(s.row_count), bool_and(s.whitelist_applied),
                   (SELECT count(*) FROM entities WHERE game_type = @game_type),
                   (SELECT count(*) FROM latest_auction_prices WHERE game_type = @game_type)
            FROM auction_prices p JOIN snapshots s ON s.id = p.snapshot_id
            JOIN data_sources ds ON ds.id = s.data_source_id
            WHERE ds.game_type = @game_type
            """);
        prices.Parameters.AddWithValue("game_type", gameType);
        await using var reader = await prices.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        // History is whitelisted; names and the current scan keep every item.
        Assert.Equal((first.ToString(), 1, true, 2L, 2L),
            (reader.GetString(0), reader.GetInt32(1), reader.GetBoolean(2), reader.GetInt64(3), reader.GetInt64(4)));
    }

    [Fact]
    public async Task Whitelist_switch_in_database_filters_realm_history_but_not_region_and_region_is_pruned()
    {
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ConnectionString), "TSM_TEST_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        PriceImporter.Migrate(ConnectionString!);
        await using var database = NpgsqlDataSource.Create(ConnectionString!);
        var gameType = $"wl-{Guid.NewGuid():N}";
        var listed = 900_000_000 + Random.Shared.Next(1_000_000) * 2;
        var other = listed + 1;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var add = database.CreateCommand("INSERT INTO item_whitelist (item_id) VALUES (@id) ON CONFLICT DO NOTHING"))
        {
            add.Parameters.AddWithValue("id", listed);
            await add.ExecuteNonQueryAsync(ct);
        }

        PriceFile Region(DateOnly day) => Parse($"""
            itemId,name,marketValue,historical,avgSalePrice,saleRate,soldPerDay,updatedAt
            {listed},Kept,100,90,95,0.5,3,{day:yyyy-MM-dd}T03:00:00Z
            {other},Other,200,190,195,0.5,3,{day:yyyy-MM-dd}T03:00:00Z
            """);
        var realm = Parse($"""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            {listed},Kept,100,90,95,80,{today:yyyy-MM-dd}T03:00:00Z
            {other},Other,200,190,195,180,{today:yyyy-MM-dd}T03:00:00Z
            """);

        await SetUseWhitelistAsync(database, true, ct);
        try
        {
            var importer = new PriceImporter(database);
            var realmResult = await importer.ImportAsync(new DataSource(gameType, "us", "realm", PriceScope.Realm, EntityType.Item), realm, "test", ct);
            var regionSource = new DataSource(gameType, "us", null, PriceScope.Region, EntityType.Item);
            await importer.ImportAsync(regionSource, Region(today.AddDays(-40)), "test", ct);
            var regionResult = await importer.ImportAsync(regionSource, Region(today), "test", ct);

            Assert.Equal((1, true), (realmResult.StoredCount, realmResult.WhitelistApplied));
            Assert.Equal((2, false), (regionResult.StoredCount, regionResult.WhitelistApplied));
            Assert.True(await importer.PruneRegionAsync(today.AddDays(-30), ct) >= 1);
        }
        finally
        {
            await SetUseWhitelistAsync(database, false, ct);
        }

        await using var command = database.CreateCommand("""
            SELECT (SELECT count(*) FROM snapshots s JOIN data_sources ds ON ds.id = s.data_source_id
                    WHERE ds.game_type = @game_type AND ds.scope = 'region'),
                   (SELECT count(*) FROM latest_region_prices WHERE game_type = @game_type)
            """);
        command.Parameters.AddWithValue("game_type", gameType);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal((1L, 2L), (reader.GetInt64(0), reader.GetInt64(1)));
    }

    private static async Task SetUseWhitelistAsync(NpgsqlDataSource database, bool enabled, CancellationToken ct)
    {
        await using var command = database.CreateCommand("UPDATE import_settings SET use_whitelist = @enabled");
        command.Parameters.AddWithValue("enabled", enabled);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<(int Samples, long Avg, long Min, long Max, long MinBuyout)> ReadDailyAsync(
        NpgsqlDataSource database, string realm, DateOnly day, CancellationToken ct)
    {
        await using var command = database.CreateCommand("""
            SELECT d.samples, d.market_value_avg, d.market_value_min, d.market_value_max, d.min_buyout_min
            FROM auction_prices_daily d JOIN data_sources ds ON ds.id = d.data_source_id
            WHERE ds.realm = @realm AND d.entity_id = 1 AND d.day = @day
            """);
        command.Parameters.AddWithValue("realm", realm);
        command.Parameters.AddWithValue("day", day);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        return (reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    private static PriceFile Parse(string csv) => PriceFileParser.Parse(new StringReader(csv));
}
