using NpgsqlTypes;
using Npgsql;
using TsmDataExtractor.Csv;

namespace TsmDataExtractor.Data;

public enum ImportOutcome
{
    Imported,
    AlreadyImported,
    Empty
}

/// <summary>RowCount is the number of rows in the file; StoredCount the number stored after whitelist filtering.</summary>
public sealed record ImportResult(
    ImportOutcome Outcome, DataSource Source, DateTimeOffset? UpdatedAt, int RowCount, int StoredCount, bool WhitelistApplied);

/// <param name="useWhitelist">
/// Only store realm/commodity item prices and names whose id is in item_whitelist. Null reads import_settings.
/// Region data is never filtered.
/// </param>
public sealed class PriceImporter(NpgsqlDataSource database, bool? useWhitelist = null)
{
    public static void Migrate(string connectionString)
    {
        var migrationsPath = Path.Combine(AppContext.BaseDirectory, "Migrations");
        Migr8.Database.Migrate(connectionString, Migr8.Migrations.FromFilesIn(migrationsPath));
    }

    /// <summary>Imports one file as a snapshot. A file whose scan time was already imported is skipped.</summary>
    public async Task<ImportResult> ImportAsync(DataSource source, PriceFile file, string origin, CancellationToken cancellationToken = default)
    {
        if (file.UpdatedAt is not { } updatedAt)
        {
            return new ImportResult(ImportOutcome.Empty, source, null, 0, 0, false);
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var applyWhitelist = source.EntityType == EntityType.Item && source.Scope != PriceScope.Region
            && (useWhitelist ?? await ReadUseWhitelistAsync(connection, cancellationToken));
        if (applyWhitelist && !await HasWhitelistedItemsAsync(connection, cancellationToken))
        {
            throw new InvalidOperationException(
                "The whitelist is enabled but item_whitelist is empty; add item ids or turn whitelist filtering off in Gilded.");
        }

        var dataSourceId = await UpsertDataSourceAsync(connection, source, cancellationToken);
        var snapshotId = await InsertSnapshotAsync(connection, dataSourceId, updatedAt, file.Rows.Count, origin, cancellationToken);
        if (snapshotId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new ImportResult(ImportOutcome.AlreadyImported, source, updatedAt, file.Rows.Count, 0, applyWhitelist);
        }

        await StageRowsAsync(connection, file.Rows, cancellationToken);
        await ExecuteAsync(connection, """
            INSERT INTO entities (game_type, entity_type, entity_id, name)
            SELECT @game_type, @entity_type, entity_id, name FROM staging
            ON CONFLICT (game_type, entity_type, entity_id) DO UPDATE
                SET name = EXCLUDED.name
                WHERE EXCLUDED.name IS NOT NULL AND EXCLUDED.name IS DISTINCT FROM entities.name
            """, cancellationToken,
            ("game_type", source.GameType),
            ("entity_type", ToDb(source.EntityType)));

        if (file.Format == PriceFileFormat.Auction)
        {
            await ReplaceCurrentPricesAsync(connection, dataSourceId, updatedAt, cancellationToken);
        }

        if (applyWhitelist)
        {
            await ExecuteAsync(connection, """
                DELETE FROM staging s WHERE NOT EXISTS (SELECT 1 FROM item_whitelist w WHERE w.item_id = s.entity_id)
                """, cancellationToken);
        }

        var insertPrices = file.Format == PriceFileFormat.Auction
            ? """
              INSERT INTO auction_prices (snapshot_id, entity_id, market_value, min_buyout, recent, historical)
              SELECT @snapshot_id, entity_id, market_value, min_buyout, recent, historical FROM staging
              """
            : """
              INSERT INTO region_prices (snapshot_id, entity_id, market_value, historical, avg_sale_price, sale_rate, sold_per_day)
              SELECT @snapshot_id, entity_id, market_value, historical, avg_sale_price, sale_rate, sold_per_day FROM staging
              """;
        var stored = await ExecuteAsync(connection, insertPrices, cancellationToken, ("snapshot_id", snapshotId.Value));
        await ExecuteAsync(connection, """
            UPDATE snapshots SET row_count = @row_count, whitelist_applied = @whitelist_applied WHERE id = @snapshot_id
            """, cancellationToken,
            ("row_count", stored), ("whitelist_applied", applyWhitelist), ("snapshot_id", snapshotId.Value));

        await transaction.CommitAsync(cancellationToken);
        return new ImportResult(ImportOutcome.Imported, source, updatedAt, file.Rows.Count, stored, applyWhitelist);
    }

    /// <summary>
    /// Rolls realm/commodity snapshots from UTC days before <paramref name="cutoffDay"/> into
    /// auction_prices_daily and auction_price_profile, then deletes them. Returns the number of snapshots rolled up.
    /// </summary>
    public async Task<int> RollUpAsync(DateOnly cutoffDay, CancellationToken cancellationToken = default)
    {
        const string Expired = """
            SELECT s.id FROM snapshots s
            JOIN data_sources ds ON ds.id = s.data_source_id
            WHERE ds.scope <> 'region' AND s.updated_at < @cutoff
            """;
        var cutoff = cutoffDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, $"""
            INSERT INTO auction_prices_daily AS d (
                data_source_id, entity_id, day, samples,
                market_value_avg, market_value_min, market_value_max, min_buyout_min, recent_avg, historical_avg)
            SELECT s.data_source_id, p.entity_id, (s.updated_at AT TIME ZONE 'UTC')::date, count(*)::integer,
                   round(avg(p.market_value))::bigint, min(p.market_value), max(p.market_value),
                   min(NULLIF(p.min_buyout, 0)), round(avg(p.recent))::bigint, round(avg(p.historical))::bigint
            FROM snapshots s
            JOIN auction_prices p ON p.snapshot_id = s.id
            WHERE s.id IN ({Expired})
            GROUP BY s.data_source_id, p.entity_id, (s.updated_at AT TIME ZONE 'UTC')::date
            ON CONFLICT (data_source_id, entity_id, day) DO UPDATE SET
                samples = d.samples + EXCLUDED.samples,
                market_value_avg = merge_avg(d.market_value_avg, d.samples, EXCLUDED.market_value_avg, EXCLUDED.samples),
                market_value_min = LEAST(d.market_value_min, EXCLUDED.market_value_min),
                market_value_max = GREATEST(d.market_value_max, EXCLUDED.market_value_max),
                min_buyout_min = LEAST(d.min_buyout_min, EXCLUDED.min_buyout_min),
                recent_avg = merge_avg(d.recent_avg, d.samples, EXCLUDED.recent_avg, EXCLUDED.samples),
                historical_avg = merge_avg(d.historical_avg, d.samples, EXCLUDED.historical_avg, EXCLUDED.samples)
            """, cancellationToken, ("cutoff", cutoff));
        await ExecuteAsync(connection, $"""
            INSERT INTO auction_price_profile AS f (
                data_source_id, entity_id, bucket, samples, listed, log_ratio_sum, log_ratio_sq_sum)
            SELECT data_source_id, entity_id, bucket, count(*)::integer, count(log_ratio)::integer,
                   coalesce(sum(log_ratio), 0), coalesce(sum(log_ratio * log_ratio), 0)
            FROM (
                SELECT s.data_source_id, p.entity_id,
                       ((extract(isodow FROM s.updated_at AT TIME ZONE 'UTC') - 1) * 12
                        + extract(hour FROM s.updated_at AT TIME ZONE 'UTC')::integer / 2)::smallint AS bucket,
                       CASE WHEN p.min_buyout > 0 AND p.market_value > 0
                            THEN ln(p.min_buyout::double precision / p.market_value) END AS log_ratio
                FROM snapshots s
                JOIN auction_prices p ON p.snapshot_id = s.id
                WHERE s.id IN ({Expired})
            ) expired
            GROUP BY data_source_id, entity_id, bucket
            ON CONFLICT (data_source_id, entity_id, bucket) DO UPDATE SET
                samples = f.samples + EXCLUDED.samples,
                listed = f.listed + EXCLUDED.listed,
                log_ratio_sum = f.log_ratio_sum + EXCLUDED.log_ratio_sum,
                log_ratio_sq_sum = f.log_ratio_sq_sum + EXCLUDED.log_ratio_sq_sum
            """, cancellationToken, ("cutoff", cutoff));

        await using var delete = new NpgsqlCommand($"DELETE FROM snapshots WHERE id IN ({Expired})", connection);
        delete.Parameters.AddWithValue("cutoff", cutoff);
        var deleted = await delete.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return deleted;
    }

    private static async Task<int> UpsertDataSourceAsync(NpgsqlConnection connection, DataSource source, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO data_sources (game_type, region, realm, scope, entity_type)
            VALUES (@game_type, @region, @realm, @scope, @entity_type)
            ON CONFLICT ON CONSTRAINT uq_data_sources DO UPDATE SET game_type = EXCLUDED.game_type
            RETURNING id
            """, connection);
        command.Parameters.AddWithValue("game_type", source.GameType);
        command.Parameters.AddWithValue("region", source.Region);
        command.Parameters.AddWithValue("realm", NpgsqlDbType.Text, (object?)source.Realm ?? DBNull.Value);
        command.Parameters.AddWithValue("scope", source.Scope.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("entity_type", ToDb(source.EntityType));
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<int?> InsertSnapshotAsync(
        NpgsqlConnection connection, int dataSourceId, DateTimeOffset updatedAt, int rowCount, string origin, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO snapshots (data_source_id, updated_at, row_count, origin)
            VALUES (@data_source_id, @updated_at, @row_count, @origin)
            ON CONFLICT ON CONSTRAINT uq_snapshots DO NOTHING
            RETURNING id
            """, connection);
        command.Parameters.AddWithValue("data_source_id", dataSourceId);
        command.Parameters.AddWithValue("updated_at", updatedAt.UtcDateTime);
        command.Parameters.AddWithValue("row_count", rowCount);
        command.Parameters.AddWithValue("origin", origin);
        return await command.ExecuteScalarAsync(cancellationToken) as int?;
    }

    private static async Task StageRowsAsync(NpgsqlConnection connection, IReadOnlyList<PriceRow> rows, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TEMP TABLE staging (
                entity_id integer NOT NULL,
                name text,
                market_value bigint,
                min_buyout bigint,
                recent bigint,
                historical bigint,
                avg_sale_price bigint,
                sale_rate numeric,
                sold_per_day numeric
            ) ON COMMIT DROP
            """, cancellationToken);

        await using var writer = await connection.BeginBinaryImportAsync(
            "COPY staging (entity_id, name, market_value, min_buyout, recent, historical, avg_sale_price, sale_rate, sold_per_day) FROM STDIN (FORMAT BINARY)",
            cancellationToken);
        foreach (var row in rows)
        {
            await writer.StartRowAsync(cancellationToken);
            await writer.WriteAsync(row.EntityId, NpgsqlDbType.Integer, cancellationToken);
            await WriteNullableAsync(writer, row.Name, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(writer, row.MarketValue, NpgsqlDbType.Bigint, cancellationToken);
            await WriteNullableAsync(writer, row.MinBuyout, NpgsqlDbType.Bigint, cancellationToken);
            await WriteNullableAsync(writer, row.Recent, NpgsqlDbType.Bigint, cancellationToken);
            await WriteNullableAsync(writer, row.Historical, NpgsqlDbType.Bigint, cancellationToken);
            await WriteNullableAsync(writer, row.AvgSalePrice, NpgsqlDbType.Bigint, cancellationToken);
            await WriteNullableAsync(writer, row.SaleRate, NpgsqlDbType.Numeric, cancellationToken);
            await WriteNullableAsync(writer, row.SoldPerDay, NpgsqlDbType.Numeric, cancellationToken);
        }

        await writer.CompleteAsync(cancellationToken);
    }

    private static Task WriteNullableAsync<T>(NpgsqlBinaryImporter writer, T? value, NpgsqlDbType type, CancellationToken cancellationToken) where T : struct =>
        value is { } v ? writer.WriteAsync(v, type, cancellationToken) : writer.WriteNullAsync(cancellationToken);

    private static Task WriteNullableAsync(NpgsqlBinaryImporter writer, string? value, NpgsqlDbType type, CancellationToken cancellationToken) =>
        value is not null ? writer.WriteAsync(value, type, cancellationToken) : writer.WriteNullAsync(cancellationToken);

    /// <summary>
    /// Deletes region snapshots from UTC days before <paramref name="cutoffDay"/>, keeping each source's latest.
    /// Region files are daily aggregates, so they are not rolled up. Returns the number deleted.
    /// </summary>
    public async Task<int> PruneRegionAsync(DateOnly cutoffDay, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        return await ExecuteAsync(connection, """
            DELETE FROM snapshots s USING data_sources ds
            WHERE ds.id = s.data_source_id AND ds.scope = 'region' AND s.updated_at < @cutoff
              AND s.id NOT IN (SELECT id FROM latest_snapshots)
            """, cancellationToken, ("cutoff", cutoffDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)));
    }

    // Keeps the newest full scan per source; an older file imported late leaves it untouched.
    private static async Task ReplaceCurrentPricesAsync(
        NpgsqlConnection connection, int dataSourceId, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        await using (var newest = new NpgsqlCommand(
            "SELECT max(updated_at) FROM current_auction_prices WHERE data_source_id = @data_source_id", connection))
        {
            newest.Parameters.AddWithValue("data_source_id", dataSourceId);
            if (await newest.ExecuteScalarAsync(cancellationToken) is DateTime existing && existing >= updatedAt.UtcDateTime)
            {
                return;
            }
        }

        await ExecuteAsync(connection, "DELETE FROM current_auction_prices WHERE data_source_id = @data_source_id",
            cancellationToken, ("data_source_id", dataSourceId));
        await ExecuteAsync(connection, """
            INSERT INTO current_auction_prices (data_source_id, entity_id, market_value, min_buyout, recent, historical, updated_at)
            SELECT @data_source_id, entity_id, market_value, min_buyout, recent, historical, @updated_at FROM staging
            """, cancellationToken, ("data_source_id", dataSourceId), ("updated_at", updatedAt.UtcDateTime));
    }

    private static async Task<bool> ReadUseWhitelistAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT coalesce((SELECT use_whitelist FROM import_settings), false)", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<bool> HasWhitelistedItemsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM item_whitelist)", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ToDb(EntityType entityType) => entityType.ToString().ToLowerInvariant();
}
