using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TsmDataExtractor.Csv;

namespace TsmDataExtractor.Data;

/// <summary>Price data source the ledger belongs to, so ledger rows can be joined to auction prices.</summary>
public sealed record LedgerTarget(string GameType, string Region, string Realm);

/// <summary>Imports TSM accounting rows into the private ledger database. Rows already imported are skipped.</summary>
public sealed class LedgerImporter(NpgsqlDataSource database)
{
    public static void Migrate(string ledgerConnectionString)
    {
        var migrationsPath = Path.Combine(AppContext.BaseDirectory, "LedgerMigrations");
        Migr8.Database.Migrate(ledgerConnectionString, Migr8.Migrations.FromFilesIn(migrationsPath));
    }

    /// <summary>
    /// Points the postgres_fdw server price_db (foreign tables in schema "prices") at the price database.
    /// The price host must be reachable from the ledger database server.
    /// </summary>
    public async Task LinkPricesAsync(string priceConnectionString, CancellationToken cancellationToken = default)
    {
        var price = new NpgsqlConnectionStringBuilder(priceConnectionString);
        var serverOptions = new Dictionary<string, string?>
        {
            ["host"] = price.Host,
            ["port"] = price.Port.ToString(CultureInfo.InvariantCulture),
            ["dbname"] = price.Database,
            ["sslmode"] = price.SslMode switch
            {
                SslMode.Disable => "disable",
                SslMode.Allow => "allow",
                SslMode.Require => "require",
                SslMode.VerifyCA => "verify-ca",
                SslMode.VerifyFull => "verify-full",
                _ => "prefer"
            }
        };
        var userOptions = new Dictionary<string, string?> { ["user"] = price.Username, ["password"] = price.Password };

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, "CREATE USER MAPPING IF NOT EXISTS FOR CURRENT_USER SERVER price_db", cancellationToken);
        var currentServer = await ReadOptionsAsync(connection,
            "SELECT srvoptions FROM pg_foreign_server WHERE srvname = 'price_db'", cancellationToken);
        var currentUser = await ReadOptionsAsync(connection,
            "SELECT umoptions FROM pg_user_mappings WHERE srvname = 'price_db' AND usename = CURRENT_USER", cancellationToken);
        if (AlterOptions(currentServer, serverOptions) is { } serverChanges)
        {
            await ExecuteAsync(connection, $"ALTER SERVER price_db OPTIONS ({serverChanges})", cancellationToken);
        }

        if (AlterOptions(currentUser, userOptions) is { } userChanges)
        {
            await ExecuteAsync(connection, $"ALTER USER MAPPING FOR CURRENT_USER SERVER price_db OPTIONS ({userChanges})", cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> ReadOptionsAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        var options = await command.ExecuteScalarAsync(cancellationToken) as string[] ?? [];
        return options.Select(option => option.Split('=', 2)[0]).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Builds ADD/SET/DROP clauses that make the existing options equal to <paramref name="wanted"/>.</summary>
    private static string? AlterOptions(HashSet<string> existing, Dictionary<string, string?> wanted)
    {
        var clauses = wanted
            .Where(option => option.Value is not null || existing.Contains(option.Key))
            .Select(option => option.Value is null
                ? $"DROP {option.Key}"
                : $"{(existing.Contains(option.Key) ? "SET" : "ADD")} {option.Key} '{option.Value.Replace("'", "''")}'")
            .ToList();
        return clauses.Count > 0 ? string.Join(", ", clauses) : null;
    }

    /// <summary>Returns the number of new rows stored.</summary>
    public async Task<int> ImportAsync(LedgerTarget target, LedgerFile file, CancellationToken cancellationToken = default)
    {
        if (file.RowCount == 0)
        {
            return 0;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var inserted = file.Kind is LedgerKind.Income or LedgerKind.Expense
            ? await ImportMoneyAsync(connection, target, file, cancellationToken)
            : await ImportItemsAsync(connection, target, file, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return inserted;
    }

    public async Task<int> ImportInventoryAsync(
        LedgerTarget target, DateTime savedAt, IReadOnlyList<InventoryLocation> locations, CancellationToken cancellationToken = default)
    {
        if (locations.Count == 0)
        {
            return 0;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection);
        foreach (var location in locations)
        {
            var command = new NpgsqlBatchCommand("""
                INSERT INTO inventory_locations (game_type, region, realm, character_name, location, saved_at, items)
                VALUES ($1, $2, $3, $4, $5, $6, $7)
                ON CONFLICT (game_type, region, realm, character_name, location)
                DO UPDATE SET saved_at = EXCLUDED.saved_at, items = EXCLUDED.items
                WHERE inventory_locations.saved_at < EXCLUDED.saved_at
                """);
            command.Parameters.Add(new NpgsqlParameter { Value = target.GameType });
            command.Parameters.Add(new NpgsqlParameter { Value = target.Region });
            command.Parameters.Add(new NpgsqlParameter { Value = target.Realm });
            command.Parameters.Add(new NpgsqlParameter { Value = location.Character });
            command.Parameters.Add(new NpgsqlParameter { Value = location.Location });
            command.Parameters.Add(new NpgsqlParameter { Value = savedAt });
            command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = JsonSerializer.Serialize(location.Items) });
            batch.BatchCommands.Add(command);
        }

        return await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Stores each character's current gold; older saves never overwrite newer ones.</summary>
    public async Task<int> ImportCharacterMoneyAsync(
        LedgerTarget target, DateTime savedAt, IReadOnlyList<CharacterMoney> balances, CancellationToken cancellationToken = default)
    {
        if (balances.Count == 0)
        {
            return 0;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection);
        foreach (var balance in balances)
        {
            var command = new NpgsqlBatchCommand("""
                INSERT INTO character_money (game_type, region, realm, character_name, saved_at, copper)
                VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (game_type, region, realm, character_name)
                DO UPDATE SET saved_at = EXCLUDED.saved_at, copper = EXCLUDED.copper
                WHERE character_money.saved_at < EXCLUDED.saved_at
                """);
            command.Parameters.Add(new NpgsqlParameter { Value = target.GameType });
            command.Parameters.Add(new NpgsqlParameter { Value = target.Region });
            command.Parameters.Add(new NpgsqlParameter { Value = target.Realm });
            command.Parameters.Add(new NpgsqlParameter { Value = balance.Character });
            command.Parameters.Add(new NpgsqlParameter { Value = savedAt });
            command.Parameters.Add(new NpgsqlParameter { Value = balance.Copper });
            batch.BatchCommands.Add(command);
        }

        return await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<int> ImportItemsAsync(
        NpgsqlConnection connection, LedgerTarget target, LedgerFile file, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TEMP TABLE ledger_staging (
                item_string text, entity_type text, entity_id integer, stack_size integer, quantity integer,
                price bigint, other_player text, player text, occurred_at timestamptz, source text, occurrence integer
            ) ON COMMIT DROP
            """, cancellationToken);

        await using (var writer = await connection.BeginBinaryImportAsync("""
            COPY ledger_staging (item_string, entity_type, entity_id, stack_size, quantity, price, other_player, player,
                                 occurred_at, source, occurrence) FROM STDIN (FORMAT BINARY)
            """, cancellationToken))
        {
            foreach (var row in file.ItemRows)
            {
                await writer.StartRowAsync(cancellationToken);
                await writer.WriteAsync(row.ItemString, NpgsqlDbType.Text, cancellationToken);
                await WriteAsync(writer, row.EntityType?.ToString().ToLowerInvariant(), NpgsqlDbType.Text, cancellationToken);
                await WriteAsync(writer, row.EntityId, NpgsqlDbType.Integer, cancellationToken);
                await WriteAsync(writer, row.StackSize, NpgsqlDbType.Integer, cancellationToken);
                await writer.WriteAsync(row.Quantity, NpgsqlDbType.Integer, cancellationToken);
                await WriteAsync(writer, row.Price, NpgsqlDbType.Bigint, cancellationToken);
                await WriteAsync(writer, row.OtherPlayer, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(row.Player, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(row.OccurredAt.UtcDateTime, NpgsqlDbType.TimestampTz, cancellationToken);
                await WriteAsync(writer, row.Source, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(row.Occurrence, NpgsqlDbType.Integer, cancellationToken);
            }

            await writer.CompleteAsync(cancellationToken);
        }

        return await ExecuteAsync(connection, """
            INSERT INTO ledger_item_events (
                kind, game_type, region, realm, tsm_realm, item_string, entity_type, entity_id, stack_size, quantity,
                price, other_player, player, occurred_at, source, occurrence)
            SELECT @kind, @game_type, @region, @realm, @tsm_realm, item_string, entity_type, entity_id, stack_size, quantity,
                   price, other_player, player, occurred_at, source, occurrence
            FROM ledger_staging
            ON CONFLICT ON CONSTRAINT uq_ledger_item_events DO NOTHING
            """, cancellationToken, Parameters(target, file));
    }

    private static async Task<int> ImportMoneyAsync(
        NpgsqlConnection connection, LedgerTarget target, LedgerFile file, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TEMP TABLE ledger_staging (
                type text, amount bigint, other_player text, player text, occurred_at timestamptz, occurrence integer
            ) ON COMMIT DROP
            """, cancellationToken);

        await using (var writer = await connection.BeginBinaryImportAsync(
            "COPY ledger_staging (type, amount, other_player, player, occurred_at, occurrence) FROM STDIN (FORMAT BINARY)",
            cancellationToken))
        {
            foreach (var row in file.MoneyRows)
            {
                await writer.StartRowAsync(cancellationToken);
                await writer.WriteAsync(row.Type, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(row.Amount, NpgsqlDbType.Bigint, cancellationToken);
                await WriteAsync(writer, row.OtherPlayer, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(row.Player, NpgsqlDbType.Text, cancellationToken);
                await writer.WriteAsync(row.OccurredAt.UtcDateTime, NpgsqlDbType.TimestampTz, cancellationToken);
                await writer.WriteAsync(row.Occurrence, NpgsqlDbType.Integer, cancellationToken);
            }

            await writer.CompleteAsync(cancellationToken);
        }

        return await ExecuteAsync(connection, """
            INSERT INTO ledger_money_events (
                kind, game_type, region, realm, tsm_realm, type, amount, other_player, player, occurred_at, occurrence)
            SELECT @kind, @game_type, @region, @realm, @tsm_realm, type, amount, other_player, player, occurred_at, occurrence
            FROM ledger_staging
            ON CONFLICT ON CONSTRAINT uq_ledger_money_events DO NOTHING
            """, cancellationToken, Parameters(target, file));
    }

    private static (string, object)[] Parameters(LedgerTarget target, LedgerFile file) =>
    [
        ("kind", file.Kind.ToString().ToLowerInvariant()),
        ("game_type", target.GameType),
        ("region", target.Region),
        ("realm", target.Realm),
        ("tsm_realm", file.TsmRealm)
    ];

    private static Task WriteAsync<T>(NpgsqlBinaryImporter writer, T? value, NpgsqlDbType type, CancellationToken cancellationToken) where T : struct =>
        value is { } v ? writer.WriteAsync(v, type, cancellationToken) : writer.WriteNullAsync(cancellationToken);

    private static Task WriteAsync(NpgsqlBinaryImporter writer, string? value, NpgsqlDbType type, CancellationToken cancellationToken) =>
        value is not null ? writer.WriteAsync(value, type, cancellationToken) : writer.WriteNullAsync(cancellationToken);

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
}
