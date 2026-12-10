using Npgsql;
using NpgsqlTypes;

namespace TsmDataExtractor.Data;

/// <summary>A Blizzard auction house mapped to the TSM price source it trades on (e.g. forever/eu/normal-alliance = house 111).</summary>
public sealed record AuctionTarget(string GameType, string Region, string Realm, int HouseId)
{
    public const int DefaultHouseId = 111;
}

/// <summary>Per-item supply in one snapshot. New/Gone are null when there is no earlier snapshot to compare with.</summary>
public sealed record AuctionItemStats(int ItemId, int Listings, int Quantity, long? MinUnitPrice, long? MedianUnitPrice,
    int Depth5, int Depth10, int Depth25, int ShortQuantity, int? NewQuantity, int? GoneQuantity, int? GoneLongQuantity);

public sealed record AuctionImportResult(ImportOutcome Outcome, DateTimeOffset LastModified, int Listings, int Items, bool WhitelistApplied);

public static class AuctionStats
{
    /// <summary>Aggregates listings per item; <paramref name="previous"/> (the prior snapshot's listings) adds new/gone counts.</summary>
    public static IReadOnlyList<AuctionItemStats> Compute(IReadOnlyList<AuctionListing> current, IReadOnlyList<AuctionListing>? previous)
    {
        var currentIds = current.Select(l => l.AuctionId).ToHashSet();
        var previousIds = previous?.Select(l => l.AuctionId).ToHashSet();
        var gone = (previous ?? []).Where(l => !currentIds.Contains(l.AuctionId)).GroupBy(l => l.ItemId)
            .ToDictionary(g => g.Key, g => (All: g.Sum(l => l.Quantity), Long: g.Where(l => l.TimeLeft is "LONG" or "VERY_LONG").Sum(l => l.Quantity)));
        var stats = new List<AuctionItemStats>();
        foreach (var item in current.GroupBy(l => l.ItemId))
        {
            var sorted = item.OrderBy(l => l.UnitPrice).ToList();
            var quantity = sorted.Sum(l => l.Quantity);
            var min = sorted[0].UnitPrice;
            long median = 0;
            for (int i = 0, seen = 0; i < sorted.Count; i++)
            {
                seen += sorted[i].Quantity;
                if (seen * 2 >= quantity) { median = sorted[i].UnitPrice; break; }
            }

            int Depth(decimal above) => sorted.Where(l => l.UnitPrice <= min * (1 + above)).Sum(l => l.Quantity);
            var itemGone = gone.GetValueOrDefault(item.Key);
            stats.Add(new AuctionItemStats(item.Key, sorted.Count, quantity, min, median, Depth(0.05m), Depth(0.10m), Depth(0.25m),
                sorted.Where(l => l.TimeLeft == "SHORT").Sum(l => l.Quantity),
                previousIds is null ? null : sorted.Where(l => !previousIds.Contains(l.AuctionId)).Sum(l => l.Quantity),
                previous is null ? null : itemGone.All, previous is null ? null : itemGone.Long));
        }

        var listed = stats.Select(s => s.ItemId).ToHashSet();
        foreach (var (itemId, (all, longGone)) in gone.Where(g => !listed.Contains(g.Key)))
        {
            stats.Add(new AuctionItemStats(itemId, 0, 0, null, null, 0, 0, 0, 0, 0, all, longGone));
        }

        return [.. stats.OrderBy(s => s.ItemId)];
    }
}

/// <param name="useWhitelist">Only store items in item_whitelist. Null reads import_settings.use_whitelist.</param>
public sealed class AuctionImporter(NpgsqlDataSource database, bool? useWhitelist = null)
{
    public async Task<DateTimeOffset?> ReadLatestAsync(AuctionTarget target, CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = Command(connection, """
            SELECT max(last_modified) FROM ah_snapshots
            WHERE game_type=@game AND region=@region AND realm=@realm AND house_id=@house
            """, target);
        return await command.ExecuteScalarAsync(ct) is DateTime latest ? new DateTimeOffset(latest, TimeSpan.Zero) : null;
    }

    /// <summary>Stores one snapshot's per-item stats and replaces the house's current listings. Older or repeated snapshots are skipped.</summary>
    public async Task<AuctionImportResult> ImportAsync(AuctionTarget target, AuctionSnapshot snapshot, CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var lockHouse = Command(connection, "SELECT pg_advisory_xact_lock(hashtext('ah_snapshots'), @house)", target))
        {
            await lockHouse.ExecuteNonQueryAsync(ct);
        }

        bool applyWhitelist;
        await using (var setting = new NpgsqlCommand("SELECT coalesce((SELECT use_whitelist FROM import_settings), false)", connection))
        {
            applyWhitelist = useWhitelist ?? (bool)(await setting.ExecuteScalarAsync(ct))!;
        }

        var listings = snapshot.Listings;
        HashSet<int>? whitelist = null;
        if (applyWhitelist)
        {
            whitelist = [];
            await using var command = new NpgsqlCommand("SELECT item_id FROM item_whitelist", connection);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) whitelist.Add(reader.GetInt32(0));
            listings = [.. listings.Where(l => whitelist.Contains(l.ItemId))];
        }

        DateTime? previousAt;
        await using (var latest = Command(connection, """
            SELECT max(last_modified) FROM ah_snapshots WHERE game_type=@game AND region=@region AND realm=@realm AND house_id=@house
            """, target))
        {
            previousAt = await latest.ExecuteScalarAsync(ct) as DateTime?;
        }

        if (previousAt >= snapshot.LastModified.UtcDateTime)
        {
            await transaction.RollbackAsync(ct);
            return new AuctionImportResult(ImportOutcome.AlreadyImported, snapshot.LastModified, 0, 0, applyWhitelist);
        }

        List<AuctionListing>? previous = null;
        if (previousAt is not null)
        {
            previous = [];
            await using var command = Command(connection, """
                SELECT auction_id, item_id, quantity, unit_price, time_left FROM ah_current_listings
                WHERE game_type=@game AND region=@region AND realm=@realm AND house_id=@house
                """, target);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var listing = new AuctionListing(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetString(4));
                if (whitelist is null || whitelist.Contains(listing.ItemId)) previous.Add(listing);
            }
        }

        var stats = AuctionStats.Compute(listings, previous);
        long snapshotId;
        await using (var insert = Command(connection, """
            INSERT INTO ah_snapshots (game_type, region, realm, house_id, last_modified, previous_last_modified, listings, items, whitelist_applied)
            VALUES (@game, @region, @realm, @house, @last_modified, @previous, @listings, @items, @whitelist)
            RETURNING id
            """, target))
        {
            insert.Parameters.AddWithValue("last_modified", snapshot.LastModified.UtcDateTime);
            insert.Parameters.AddWithValue("previous", NpgsqlDbType.TimestampTz, (object?)previousAt ?? DBNull.Value);
            insert.Parameters.AddWithValue("listings", listings.Count);
            insert.Parameters.AddWithValue("items", stats.Count(s => s.Listings > 0));
            insert.Parameters.AddWithValue("whitelist", applyWhitelist);
            snapshotId = (long)(await insert.ExecuteScalarAsync(ct))!;
        }

        await using (var writer = await connection.BeginBinaryImportAsync("""
            COPY ah_item_stats (snapshot_id, item_id, listings, quantity, min_unit_price, median_unit_price, depth_5, depth_10, depth_25,
                                short_quantity, new_quantity, gone_quantity, gone_long_quantity) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            foreach (var s in stats)
            {
                await writer.WriteRowAsync(ct, snapshotId, s.ItemId, s.Listings, s.Quantity, (object?)s.MinUnitPrice ?? DBNull.Value,
                    (object?)s.MedianUnitPrice ?? DBNull.Value, s.Depth5, s.Depth10, s.Depth25, s.ShortQuantity,
                    (object?)s.NewQuantity ?? DBNull.Value, (object?)s.GoneQuantity ?? DBNull.Value, (object?)s.GoneLongQuantity ?? DBNull.Value);
            }

            await writer.CompleteAsync(ct);
        }

        await using (var clear = Command(connection, """
            DELETE FROM ah_current_listings WHERE game_type=@game AND region=@region AND realm=@realm AND house_id=@house
            """, target))
        {
            await clear.ExecuteNonQueryAsync(ct);
        }

        await using (var writer = await connection.BeginBinaryImportAsync("""
            COPY ah_current_listings (game_type, region, realm, house_id, auction_id, item_id, quantity, unit_price, time_left) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            foreach (var l in listings)
            {
                await writer.WriteRowAsync(ct, target.GameType, target.Region, target.Realm, target.HouseId, l.AuctionId, l.ItemId,
                    l.Quantity, l.UnitPrice, l.TimeLeft);
            }

            await writer.CompleteAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return new AuctionImportResult(ImportOutcome.Imported, snapshot.LastModified, listings.Count, stats.Count(s => s.Listings > 0), applyWhitelist);
    }

    /// <summary>Deletes snapshots from UTC days before <paramref name="cutoffDay"/>, keeping each house's latest. Returns the number deleted.</summary>
    public async Task<int> PruneAsync(DateOnly cutoffDay, CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            DELETE FROM ah_snapshots s
            WHERE s.last_modified < @cutoff
              AND s.last_modified < (SELECT max(l.last_modified) FROM ah_snapshots l
                                     WHERE l.game_type=s.game_type AND l.region=s.region AND l.realm=s.realm AND l.house_id=s.house_id)
            """, connection);
        command.Parameters.AddWithValue("cutoff", cutoffDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, AuctionTarget target)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("game", target.GameType);
        command.Parameters.AddWithValue("region", target.Region);
        command.Parameters.AddWithValue("realm", target.Realm);
        command.Parameters.AddWithValue("house", target.HouseId);
        return command;
    }
}
