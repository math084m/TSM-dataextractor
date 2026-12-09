using System.Data;
using Npgsql;

namespace TsmDashboard;

public sealed record StockItem(string ItemString, string? EntityType, long? EntityId, int Quantity);
public sealed record StockLocation(string Character, string Location, DateTime SavedAt, IReadOnlyList<StockItem> Items);
public sealed record CharacterGold(string Character, long Copper, DateTime SavedAt);
public sealed record ItemPrice(string EntityType, long EntityId, string? Name, long? MarketValue, long? MinBuyout, DateTime? UpdatedAt);
public sealed record DashboardData(DateTime ReadAt, string Realm, IReadOnlyList<StockLocation> Locations, IReadOnlyList<CharacterGold> Gold,
    IReadOnlyList<ItemPrice> Prices, bool PricesAvailable, IReadOnlyList<string> Characters,
    IReadOnlyList<ItemCost> Costs, IReadOnlyList<CostLot> Lots, IReadOnlyList<SoulboundItem> Soulbound);
public sealed record NewCostLot(string ItemString, int Quantity, long UnitPrice, DateOnly? AcquiredOn, string? Note);
public sealed record SoulboundItem(string ItemString, int BoundUnits);
public sealed record TradeEvent(string Kind, string? ItemString, string? Name, string? EntityType, long? EntityId,
    long? Quantity, decimal? UnitPrice, decimal Amount, string Character, string? OtherPlayer, string? Source, DateTime OccurredAt);
public sealed record TradeSummary(long Events, decimal Bought, decimal Sold, decimal Income, decimal Expense, long Expired, long Cancelled);
public sealed record TradeDay(DateTime Day, decimal Bought, decimal Sold);
public sealed record TradePage(int Page, int PageSize, TradeSummary Summary, IReadOnlyList<TradeDay> Days, IReadOnlyList<TradeEvent> Events);

public sealed class DashboardStore : IAsyncDisposable
{
    private readonly NpgsqlDataSource prices;
    private readonly NpgsqlDataSource ledger;
    private readonly string game;
    private readonly string region;
    private readonly string realm;

    public DashboardStore(string priceConnection, string ledgerConnection,
        string game = "forever", string region = "eu", string realm = "normal-alliance")
    {
        prices = NpgsqlDataSource.Create(priceConnection);
        ledger = NpgsqlDataSource.Create(ledgerConnection);
        this.game = game;
        this.region = region;
        this.realm = realm;
    }

    public async Task<DashboardData> ReadAsync(CancellationToken ct)
    {
        var locations = new List<StockLocation>();
        await using var connection = await ledger.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection))
        {
            await readOnly.ExecuteNonQueryAsync(ct);
        }

        await using (var command = Scoped(connection, """
            SELECT s.character_name, s.location, s.saved_at, i.item_string, i.entity_type, i.entity_id, i.quantity
            FROM inventory_locations s
            LEFT JOIN current_inventory i USING (game_type, region, realm, character_name, location)
            WHERE s.game_type = @game AND s.region = @region AND s.realm = @realm
            ORDER BY s.character_name, s.location, i.item_string
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            List<StockItem>? items = null;
            while (await reader.ReadAsync(ct))
            {
                var character = reader.GetString(0);
                var location = reader.GetString(1);
                if (locations.Count == 0 || locations[^1].Character != character || locations[^1].Location != location)
                {
                    items = [];
                    locations.Add(new StockLocation(character, location, reader.GetDateTime(2), items));
                }

                if (!reader.IsDBNull(3))
                {
                    items!.Add(new StockItem(reader.GetString(3), NullableString(reader, 4), NullableLong(reader, 5), reader.GetInt32(6)));
                }
            }
        }

        var gold = new List<CharacterGold>();
        await using (var command = Scoped(connection, """
            SELECT character_name, copper, saved_at FROM character_money
            WHERE game_type=@game AND region=@region AND realm=@realm ORDER BY character_name
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) gold.Add(new CharacterGold(reader.GetString(0), reader.GetInt64(1), reader.GetDateTime(2)));
        }

        var characters = new List<string>();
        await using (var command = Scoped(connection, """
            SELECT character_name FROM inventory_locations WHERE game_type=@game AND region=@region AND realm=@realm
            UNION
            SELECT character_name FROM character_money WHERE game_type=@game AND region=@region AND realm=@realm
            UNION
            SELECT player FROM ledger_item_events WHERE game_type=@game AND region=@region AND realm=@realm
            UNION
            SELECT player FROM ledger_money_events WHERE game_type=@game AND region=@region AND realm=@realm
            ORDER BY 1
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) characters.Add(reader.GetString(0));
        }

        var held = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in locations.SelectMany(l => l.Items))
        {
            held[item.ItemString] = held.GetValueOrDefault(item.ItemString) + item.Quantity;
        }

        var buys = new List<TrackedBuy>();
        await using (var command = Scoped(connection, """
            SELECT item_string, quantity, price, occurred_at FROM ledger_item_events
            WHERE game_type=@game AND region=@region AND realm=@realm AND kind='buy'
              AND price IS NOT NULL AND quantity > 0 AND item_string = ANY(@items)
            """))
        {
            command.Parameters.AddWithValue("items", held.Keys.ToArray());
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                buys.Add(new TrackedBuy(reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetDateTime(3)));
            }
        }

        var lots = new List<CostLot>();
        await using (var command = Scoped(connection, """
            SELECT id, item_string, quantity, unit_price, acquired_on, note, created_at FROM cost_lots
            WHERE game_type=@game AND region=@region AND realm=@realm ORDER BY item_string, id
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                lots.Add(new CostLot(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4), NullableString(reader, 5), reader.GetDateTime(6)));
            }
        }

        var soulbound = new List<SoulboundItem>();
        await using (var command = Scoped(connection, """
            SELECT item_string, bound_units FROM soulbound_items
            WHERE game_type=@game AND region=@region AND realm=@realm ORDER BY item_string
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct)) soulbound.Add(new SoulboundItem(reader.GetString(0), reader.GetInt32(1)));
        }

        await transaction.CommitAsync(ct);
        var keys = locations.SelectMany(l => l.Items).Where(i => i.EntityType is not null && i.EntityId is > 0 and <= int.MaxValue)
            .Select(i => (i.EntityType!, i.EntityId!.Value)).ToArray();
        var (itemPrices, available) = await ReadPricesAsync(keys, ct);
        return new DashboardData(DateTime.UtcNow, realm, locations, gold, itemPrices, available, characters,
            CostBasis.Calculate(held, buys, lots), lots, soulbound);
    }

    /// <summary>Sets how many units of an item are soulbound; 0 clears the status.</summary>
    public async Task SetSoulboundAsync(string itemString, int boundUnits, CancellationToken ct)
    {
        await using var connection = await ledger.OpenConnectionAsync(ct);
        await using var command = Scoped(connection, boundUnits == 0
            ? "DELETE FROM soulbound_items WHERE game_type=@game AND region=@region AND realm=@realm AND item_string=@item"
            : """
              INSERT INTO soulbound_items (game_type, region, realm, item_string, bound_units) VALUES (@game, @region, @realm, @item, @units)
              ON CONFLICT (game_type, region, realm, item_string) DO UPDATE SET bound_units = EXCLUDED.bound_units, updated_at = now()
              """);
        command.Parameters.AddWithValue("item", itemString);
        command.Parameters.AddWithValue("units", boundUnits);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> AddLotAsync(NewCostLot lot, CancellationToken ct)
    {
        await using var connection = await ledger.OpenConnectionAsync(ct);
        await using var command = Scoped(connection, """
            INSERT INTO cost_lots (game_type, region, realm, item_string, quantity, unit_price, acquired_on, note)
            VALUES (@game, @region, @realm, @item, @quantity, @price, @acquired, @note) RETURNING id
            """);
        command.Parameters.AddWithValue("item", lot.ItemString);
        command.Parameters.AddWithValue("quantity", lot.Quantity);
        command.Parameters.AddWithValue("price", lot.UnitPrice);
        command.Parameters.Add(new NpgsqlParameter("acquired", NpgsqlTypes.NpgsqlDbType.Date) { Value = (object?)lot.AcquiredOn ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("note", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)lot.Note ?? DBNull.Value });
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<bool> DeleteLotAsync(long id, CancellationToken ct)
    {
        await using var connection = await ledger.OpenConnectionAsync(ct);
        await using var command = Scoped(connection,
            "DELETE FROM cost_lots WHERE id=@id AND game_type=@game AND region=@region AND realm=@realm");
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<TradePage> ReadTradesAsync(int days, string? character, string? kind, int page, CancellationToken ct)
    {
        await using var connection = await ledger.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection))
        {
            await readOnly.ExecuteNonQueryAsync(ct);
        }

        const string Events = """
            WITH events AS (
                SELECT id, kind, item_string, entity_type, entity_id::bigint, quantity::bigint, price::numeric AS unit_price,
                       coalesce(price::numeric * quantity, 0) AS amount, player, other_player, source, occurred_at
                FROM ledger_item_events
                WHERE game_type=@game AND region=@region AND realm=@realm
                UNION ALL
                SELECT id, kind, type, NULL, NULL, NULL, NULL, amount::numeric, player, other_player, NULL, occurred_at
                FROM ledger_money_events
                WHERE game_type=@game AND region=@region AND realm=@realm
            ), filtered AS (
                SELECT * FROM events
                WHERE (@days=0 OR occurred_at >= now() - make_interval(days => @days))
                  AND (@character='' OR player=@character) AND (@kind='' OR kind=@kind)
            )
            """;

        NpgsqlCommand Query(string sql)
        {
            var command = Scoped(connection, Events + sql);
            command.Parameters.AddWithValue("days", days);
            command.Parameters.AddWithValue("character", character ?? "");
            command.Parameters.AddWithValue("kind", kind ?? "");
            return command;
        }

        TradeSummary summary;
        await using (var command = Query("""
            SELECT count(*),
                coalesce(sum(amount) FILTER (WHERE kind='buy'),0),
                coalesce(sum(amount) FILTER (WHERE kind='sale'),0),
                coalesce(sum(amount) FILTER (WHERE kind='income'),0),
                coalesce(sum(amount) FILTER (WHERE kind='expense'),0),
                coalesce(sum(quantity) FILTER (WHERE kind='expired'),0)::bigint,
                coalesce(sum(quantity) FILTER (WHERE kind='cancelled'),0)::bigint
            FROM filtered
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            summary = new TradeSummary(reader.GetInt64(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3),
                reader.GetDecimal(4), reader.GetInt64(5), reader.GetInt64(6));
        }

        var chart = new List<TradeDay>();
        await using (var command = Query("""
            SELECT date_trunc('day',occurred_at AT TIME ZONE 'UTC'),
                coalesce(sum(amount) FILTER (WHERE kind='buy'),0),
                coalesce(sum(amount) FILTER (WHERE kind='sale'),0)
            FROM filtered WHERE occurred_at >= now() - interval '30 days' AND kind IN ('buy','sale')
            GROUP BY 1 ORDER BY 1
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                chart.Add(new TradeDay(DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc), reader.GetDecimal(1), reader.GetDecimal(2)));
            }
        }

        var events = new List<TradeEvent>();
        await using (var command = Query("""
            SELECT kind,item_string,entity_type,entity_id,quantity,unit_price,amount,player,other_player,source,occurred_at
            FROM filtered ORDER BY occurred_at DESC,kind,id DESC LIMIT 50 OFFSET @offset
            """))
        {
            command.Parameters.AddWithValue("offset", (page - 1) * 50);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                events.Add(new TradeEvent(reader.GetString(0), NullableString(reader, 1), null, NullableString(reader, 2),
                    NullableLong(reader, 3), NullableLong(reader, 4), reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                    reader.GetDecimal(6), reader.GetString(7), NullableString(reader, 8), NullableString(reader, 9), reader.GetDateTime(10)));
            }
        }

        await transaction.CommitAsync(ct);
        var keys = events.Where(e => e.EntityType is not null && e.EntityId is > 0 and <= int.MaxValue)
            .Select(e => (e.EntityType!, e.EntityId!.Value)).ToArray();
        var (names, _) = await ReadPricesAsync(keys, ct);
        var byId = names.ToDictionary(n => (n.EntityType, n.EntityId));
        return new TradePage(page, 50, summary, chart, events.Select(e => e with
        {
            Name = e.EntityType is not null && e.EntityId is { } id && byId.TryGetValue((e.EntityType, id), out var name) ? name.Name : null
        }).ToArray());
    }

    private async Task<(IReadOnlyList<ItemPrice> Prices, bool Available)> ReadPricesAsync((string Type, long Id)[] keys, CancellationToken ct)
    {
        if (keys.Length == 0)
        {
            return ([], true);
        }

        try
        {
            await using var connection = await prices.OpenConnectionAsync(ct);
            await using var command = Scoped(connection, """
                SELECT e.entity_type,e.entity_id::bigint,e.name,p.market_value,p.min_buyout,p.updated_at
                FROM entities e
                LEFT JOIN latest_auction_prices p ON p.game_type=e.game_type AND p.entity_type=e.entity_type
                    AND p.entity_id=e.entity_id AND p.region=@region AND p.realm=@realm AND p.scope='realm'
                WHERE e.game_type=@game AND e.entity_id=ANY(@ids)
                """);
            command.Parameters.AddWithValue("ids", keys.Select(k => (int)k.Id).Distinct().ToArray());
            await using var reader = await command.ExecuteReaderAsync(ct);
            var result = new List<ItemPrice>();
            while (await reader.ReadAsync(ct))
            {
                result.Add(new ItemPrice(reader.GetString(0), reader.GetInt64(1), NullableString(reader, 2),
                    NullableLong(reader, 3), NullableLong(reader, 4), reader.IsDBNull(5) ? null : reader.GetDateTime(5)));
            }

            return (result, true);
        }
        catch (NpgsqlException) when (!ct.IsCancellationRequested)
        {
            return ([], false);
        }
    }

    private NpgsqlCommand Scoped(NpgsqlConnection connection, string sql)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("game", game);
        command.Parameters.AddWithValue("region", region);
        command.Parameters.AddWithValue("realm", realm);
        return command;
    }

    private static string? NullableString(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static long? NullableLong(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);

    public async ValueTask DisposeAsync()
    {
        await prices.DisposeAsync();
        await ledger.DisposeAsync();
    }
}
