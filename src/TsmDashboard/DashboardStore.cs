using System.Data;
using Npgsql;
using TsmDataExtractor.Data;

namespace TsmDashboard;

public sealed record StockItem(string ItemString, string? EntityType, long? EntityId, int Quantity);
public sealed record StockLocation(string Character, string Location, DateTime SavedAt, IReadOnlyList<StockItem> Items);
public sealed record CharacterGold(string Character, long Copper, DateTime SavedAt);
public sealed record ItemPrice(string EntityType, long EntityId, string? Name, long? MarketValue, long? MinBuyout, DateTime? UpdatedAt,
    string? PriceSource = null, bool Whitelisted = false)
{
    public decimal? SoldPerDay { get; init; }
    public decimal? SaleRate { get; init; }

    /// <summary>Realm min buyout change from the first to the latest scan in the last 48 hours (tracked items only).</summary>
    public decimal? TrendChange { get; init; }

    public SellAdvice? Advice { get; init; }
}
public sealed record WhitelistItem(int ItemId, string? Name, string? Note, DateTime AddedAt, long? RealmMarketValue, long? RealmMinBuyout,
    long? RegionMarketValue, decimal? SoldPerDay, decimal? SaleRate)
{
    /// <summary>Realm min buyout of each scan in the last 48 hours, oldest first.</summary>
    public IReadOnlyList<long> Trend { get; init; } = [];

    /// <summary>Time of the first scan in <see cref="Trend"/>.</summary>
    public DateTime? TrendStart { get; init; }

    /// <summary>TSM realm "recent" value (shorter window than market value).</summary>
    public long? RealmRecent { get; init; }

    /// <summary>EU average price items actually sold for.</summary>
    public long? RegionAvgSale { get; init; }

    /// <summary>When the realm scan was taken.</summary>
    public DateTime? ScannedAt { get; init; }

    /// <summary>Min buyout change over 24h and 48h (median of the last 3 scans vs scans around then). Null without enough history.</summary>
    public decimal? Change24h { get; init; }
    public decimal? TrendChange { get; init; }
}
public sealed record WhitelistData(bool Enabled, DateTime UpdatedAt, IReadOnlyList<WhitelistItem> Items);
public sealed record MarketItem(int ItemId, string? Name, long? RealmMarketValue, long? RealmMinBuyout, long? RegionMarketValue,
    decimal? SoldPerDay, decimal? SaleRate, long GoldPerDay);
public sealed record MarketItemPage(int Page, int PageSize, long Total, IReadOnlyList<MarketItem> Items);
public sealed record PricePoint(DateTime At, long? MarketValue, long? MinBuyout);
public sealed record RegionPoint(DateTime At, long? MarketValue, long? AvgSalePrice, decimal? SoldPerDay, decimal? SaleRate);
public sealed record TradePoint(DateTime At, string Kind, long Quantity, long UnitPrice);
/// <summary>Scans are 2-hour realm scans; Days are rolled-up daily averages with the day's lowest buyout (older than retention).</summary>
public sealed record ItemHistory(int ItemId, IReadOnlyList<PricePoint> Scans, IReadOnlyList<PricePoint> Days,
    IReadOnlyList<RegionPoint> Region, IReadOnlyList<TradePoint> Trades, bool PricesAvailable);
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
    private readonly int houseId;

    public DashboardStore(string priceConnection, string ledgerConnection,
        string game = "forever", string region = "eu", string realm = "normal-alliance", int houseId = AuctionTarget.DefaultHouseId)
    {
        prices = NpgsqlDataSource.Create(priceConnection);
        ledger = NpgsqlDataSource.Create(ledgerConnection);
        this.game = game;
        this.region = region;
        this.realm = realm;
        this.houseId = houseId;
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

    /// <summary>Allowed trade sort keys and their (constant) SQL columns; anything else falls back to newest first.</summary>
    public static readonly IReadOnlyDictionary<string, string> TradeSortColumns = new Dictionary<string, string>
    {
        ["when"] = "occurred_at", ["kind"] = "kind", ["item"] = "item_string", ["character"] = "player",
        ["quantity"] = "quantity", ["price"] = "unit_price", ["amount"] = "amount"
    };

    /// <summary>Allowed untracked-item sort keys and their (constant) SQL columns.</summary>
    public static readonly IReadOnlyDictionary<string, string> UntrackedSortColumns = new Dictionary<string, string>
    {
        ["name"] = "name", ["realm"] = "realm_market", ["min"] = "realm_min", ["region"] = "region_market",
        ["sold"] = "sold_per_day", ["rate"] = "sale_rate", ["gold"] = "gold_per_day"
    };

    public async Task<TradePage> ReadTradesAsync(int days, string? character, string? kind, int page, CancellationToken ct,
        string? sort = null, bool ascending = false)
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
        var orderBy = TradeSortColumns.TryGetValue(sort ?? "", out var column) ? column : "occurred_at";
        await using (var command = Query($"""
            SELECT kind,item_string,entity_type,entity_id,quantity,unit_price,amount,player,other_player,source,occurred_at
            FROM filtered ORDER BY {orderBy} {(ascending ? "ASC" : "DESC")} NULLS LAST,occurred_at DESC,kind,id DESC LIMIT 50 OFFSET @offset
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
            // Realm scan first; items missing from it fall back to the region-wide market value.
            await using var command = Scoped(connection, """
                SELECT e.entity_type,e.entity_id::bigint,e.name,
                       coalesce(NULLIF(p.market_value,0),NULLIF(r.market_value,0)),p.min_buyout,
                       CASE WHEN NULLIF(p.market_value,0) IS NOT NULL THEN p.updated_at ELSE r.updated_at END,
                       CASE WHEN NULLIF(p.market_value,0) IS NOT NULL THEN 'realm' WHEN NULLIF(r.market_value,0) IS NOT NULL THEN 'region' END,
                       e.entity_type='item' AND EXISTS (SELECT 1 FROM item_whitelist w WHERE w.item_id=e.entity_id),
                       NULLIF(p.market_value,0), NULLIF(p.recent,0), NULLIF(r.avg_sale_price,0), r.sold_per_day, r.sale_rate,
                       (SELECT round(last_value::numeric / first_value - 1, 4) FROM (
                            SELECT (array_agg(ap.min_buyout ORDER BY s.updated_at))[1] AS first_value,
                                   (array_agg(ap.min_buyout ORDER BY s.updated_at DESC))[1] AS last_value, count(*) AS scans
                            FROM snapshots s
                            JOIN data_sources ds ON ds.id=s.data_source_id
                            JOIN auction_prices ap ON ap.snapshot_id=s.id AND ap.entity_id=e.entity_id
                            WHERE e.entity_type='item' AND ds.game_type=@game AND ds.region=@region AND ds.realm=@realm
                              AND ds.scope='realm' AND ds.entity_type='item'
                              AND s.updated_at >= now() - interval '48 hours' AND ap.min_buyout > 0) t
                        WHERE scans >= 2)
                FROM entities e
                LEFT JOIN latest_auction_prices p ON p.game_type=e.game_type AND p.entity_type=e.entity_type
                    AND p.entity_id=e.entity_id AND p.region=@region AND p.realm=@realm AND p.scope='realm'
                LEFT JOIN latest_region_prices r ON r.game_type=e.game_type AND r.entity_type=e.entity_type
                    AND r.entity_id=e.entity_id AND r.region=@region
                WHERE e.game_type=@game AND e.entity_id=ANY(@ids)
                """);
            command.Parameters.AddWithValue("ids", keys.Select(k => (int)k.Id).Distinct().ToArray());
            await using var reader = await command.ExecuteReaderAsync(ct);
            var result = new List<ItemPrice>();
            while (await reader.ReadAsync(ct))
            {
                result.Add(new ItemPrice(reader.GetString(0), reader.GetInt64(1), NullableString(reader, 2),
                    NullableLong(reader, 3), NullableLong(reader, 4), reader.IsDBNull(5) ? null : reader.GetDateTime(5),
                    NullableString(reader, 6), reader.GetBoolean(7))
                {
                    SoldPerDay = reader.IsDBNull(11) ? null : reader.GetDecimal(11),
                    SaleRate = reader.IsDBNull(12) ? null : reader.GetDecimal(12),
                    TrendChange = reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                    Advice = SellAdvisor.Advise(NullableLong(reader, 8), NullableLong(reader, 9), NullableLong(reader, 10), NullableLong(reader, 4))
                });
            }

            return (result, true);
        }
        catch (NpgsqlException) when (!ct.IsCancellationRequested)
        {
            return ([], false);
        }
    }

    /// <summary>Price history for one item: realm scans and rolled-up days, region days, and your own buys and sales.</summary>
    public async Task<ItemHistory> ReadItemHistoryAsync(int itemId, CancellationToken ct)
    {
        var trades = new List<TradePoint>();
        await using (var connection = await ledger.OpenConnectionAsync(ct))
        await using (var command = Scoped(connection, """
            SELECT occurred_at, kind, quantity::bigint, price FROM ledger_item_events
            WHERE game_type=@game AND region=@region AND realm=@realm AND entity_type='item' AND entity_id=@id
              AND kind IN ('buy','sale') AND price IS NOT NULL AND quantity > 0
            ORDER BY occurred_at
            """))
        {
            command.Parameters.AddWithValue("id", itemId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                trades.Add(new TradePoint(reader.GetDateTime(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
            }
        }

        var scans = new List<PricePoint>();
        var days = new List<PricePoint>();
        var regionPoints = new List<RegionPoint>();
        try
        {
            await using var connection = await prices.OpenConnectionAsync(ct);
            // Stored scans plus the always-complete current scan (the only realm point for untracked items).
            await using (var command = Scoped(connection, """
                SELECT s.updated_at, NULLIF(p.market_value,0), NULLIF(p.min_buyout,0)
                FROM snapshots s
                JOIN data_sources ds ON ds.id=s.data_source_id
                JOIN auction_prices p ON p.snapshot_id=s.id AND p.entity_id=@id
                WHERE ds.game_type=@game AND ds.region=@region AND ds.realm=@realm AND ds.scope='realm' AND ds.entity_type='item'
                UNION
                SELECT c.updated_at, NULLIF(c.market_value,0), NULLIF(c.min_buyout,0)
                FROM current_auction_prices c
                JOIN data_sources ds ON ds.id=c.data_source_id
                WHERE c.entity_id=@id AND ds.game_type=@game AND ds.region=@region AND ds.realm=@realm
                  AND ds.scope='realm' AND ds.entity_type='item'
                ORDER BY 1
                """))
            {
                command.Parameters.AddWithValue("id", itemId);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) scans.Add(new PricePoint(reader.GetDateTime(0), NullableLong(reader, 1), NullableLong(reader, 2)));
            }

            await using (var command = Scoped(connection, """
                SELECT d.day, NULLIF(d.market_value_avg,0), d.min_buyout_min
                FROM auction_prices_daily d
                JOIN data_sources ds ON ds.id=d.data_source_id
                WHERE d.entity_id=@id AND ds.game_type=@game AND ds.region=@region AND ds.realm=@realm
                  AND ds.scope='realm' AND ds.entity_type='item'
                ORDER BY d.day
                """))
            {
                command.Parameters.AddWithValue("id", itemId);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    days.Add(new PricePoint(DateTime.SpecifyKind(reader.GetFieldValue<DateOnly>(0).ToDateTime(new TimeOnly(12, 0)), DateTimeKind.Utc),
                        NullableLong(reader, 1), NullableLong(reader, 2)));
                }
            }

            await using (var command = Scoped(connection, """
                SELECT s.updated_at, NULLIF(r.market_value,0), NULLIF(r.avg_sale_price,0), r.sold_per_day, r.sale_rate
                FROM snapshots s
                JOIN data_sources ds ON ds.id=s.data_source_id
                JOIN region_prices r ON r.snapshot_id=s.id AND r.entity_id=@id
                WHERE ds.game_type=@game AND ds.region=@region AND ds.scope='region' AND ds.entity_type='item'
                ORDER BY s.updated_at
                """))
            {
                command.Parameters.AddWithValue("id", itemId);
                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    regionPoints.Add(new RegionPoint(reader.GetDateTime(0), NullableLong(reader, 1), NullableLong(reader, 2),
                        reader.IsDBNull(3) ? null : reader.GetDecimal(3), reader.IsDBNull(4) ? null : reader.GetDecimal(4)));
                }
            }
        }
        catch (NpgsqlException) when (!ct.IsCancellationRequested)
        {
            return new ItemHistory(itemId, [], [], [], trades, false);
        }

        return new ItemHistory(itemId, scans, days, regionPoints, trades, true);
    }

    /// <summary>
    /// Items in the current realm scan or region data that aren't tracked, by EU gold traded per day
    /// (sold per day × average sale price). Search matches name or exact item id.
    /// </summary>
    public async Task<MarketItemPage> ReadUntrackedAsync(string? search, int page, CancellationToken ct,
        string? sort = null, bool ascending = false)
    {
        const int PageSize = 50;
        search = search?.Trim() ?? "";
        var orderBy = UntrackedSortColumns.TryGetValue(sort ?? "", out var column) ? column : "gold_per_day";
        await using var connection = await prices.OpenConnectionAsync(ct);
        await using var command = Scoped(connection, $$"""
            WITH items AS (
                SELECT e.entity_id, e.name, NULLIF(p.market_value,0) AS realm_market, NULLIF(p.min_buyout,0) AS realm_min,
                       NULLIF(r.market_value,0) AS region_market, r.sold_per_day, r.sale_rate,
                       round(coalesce(r.sold_per_day,0) * coalesce(NULLIF(r.avg_sale_price,0), r.market_value, 0))::bigint AS gold_per_day
                FROM entities e
                LEFT JOIN latest_auction_prices p ON p.game_type=e.game_type AND p.entity_type='item' AND p.entity_id=e.entity_id
                    AND p.region=@region AND p.realm=@realm AND p.scope='realm'
                LEFT JOIN latest_region_prices r ON r.game_type=e.game_type AND r.entity_type='item' AND r.entity_id=e.entity_id
                    AND r.region=@region
                WHERE e.game_type=@game AND e.entity_type='item'
                  AND (p.entity_id IS NOT NULL OR r.entity_id IS NOT NULL)
                  AND NOT EXISTS (SELECT 1 FROM item_whitelist w WHERE w.item_id=e.entity_id)
                  AND (@search='' OR e.name ILIKE '%' || @pattern || '%' ESCAPE '\' OR e.entity_id::text=@search)
            )
            SELECT entity_id, name, realm_market, realm_min, region_market, sold_per_day, sale_rate, gold_per_day, count(*) OVER ()
            FROM items ORDER BY {{orderBy}} {{(ascending ? "ASC" : "DESC")}} NULLS LAST, gold_per_day DESC, name, entity_id LIMIT @limit OFFSET @offset
            """);
        command.Parameters.AddWithValue("search", search);
        command.Parameters.AddWithValue("pattern", search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_"));
        command.Parameters.AddWithValue("limit", PageSize);
        command.Parameters.AddWithValue("offset", (page - 1) * PageSize);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var items = new List<MarketItem>();
        long total = 0;
        while (await reader.ReadAsync(ct))
        {
            items.Add(new MarketItem(reader.GetInt32(0), NullableString(reader, 1), NullableLong(reader, 2), NullableLong(reader, 3),
                NullableLong(reader, 4), reader.IsDBNull(5) ? null : reader.GetDecimal(5), reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                reader.GetInt64(7)));
            total = reader.GetInt64(8);
        }

        return new MarketItemPage(page, PageSize, total, items);
    }

    /// <summary>
    /// Last 7 days of realm scans plus the EU anchor for every tracked item, for <see cref="TradingEngine"/>.
    /// </summary>
    public async Task<(IReadOnlyList<MarketSeries> Items, DateTime? ScannedAt)> ReadTradingSeriesAsync(CancellationToken ct)
    {
        var (data, scans) = await ReadWhitelistCoreAsync(ct);
        return ([.. data.Items.Select(item => new MarketSeries(item.ItemId, item.Name, item.Note, scans.GetValueOrDefault(item.ItemId) ?? [],
            item.RegionAvgSale, item.SoldPerDay, item.SaleRate))], data.Items.Max(item => item.ScannedAt));
    }

    /// <summary>Whitelist switch and tracked items with their current realm and region prices.</summary>
    public async Task<WhitelistData> ReadWhitelistAsync(CancellationToken ct) => (await ReadWhitelistCoreAsync(ct)).Data;

    private async Task<(WhitelistData Data, Dictionary<int, List<ScanPoint>> Scans)> ReadWhitelistCoreAsync(CancellationToken ct)
    {
        await using var connection = await prices.OpenConnectionAsync(ct);
        bool enabled;
        DateTime updatedAt;
        await using (var command = new NpgsqlCommand("SELECT use_whitelist, updated_at FROM import_settings", connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("import_settings is empty.");
            (enabled, updatedAt) = (reader.GetBoolean(0), reader.GetDateTime(1));
        }

        var items = new List<WhitelistItem>();
        await using (var command = Scoped(connection, """
            SELECT w.item_id, e.name, w.note, w.added_at, NULLIF(p.market_value,0), NULLIF(p.min_buyout,0),
                   NULLIF(r.market_value,0), r.sold_per_day, r.sale_rate, NULLIF(p.recent,0), NULLIF(r.avg_sale_price,0), p.updated_at
            FROM item_whitelist w
            LEFT JOIN entities e ON e.game_type=@game AND e.entity_type='item' AND e.entity_id=w.item_id
            LEFT JOIN latest_auction_prices p ON p.game_type=@game AND p.entity_type='item' AND p.entity_id=w.item_id
                AND p.region=@region AND p.realm=@realm AND p.scope='realm'
            LEFT JOIN latest_region_prices r ON r.game_type=@game AND r.entity_type='item' AND r.entity_id=w.item_id AND r.region=@region
            ORDER BY e.name NULLS LAST, w.item_id
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                items.Add(new WhitelistItem(reader.GetInt32(0), NullableString(reader, 1), NullableString(reader, 2), reader.GetDateTime(3),
                    NullableLong(reader, 4), NullableLong(reader, 5), NullableLong(reader, 6),
                    reader.IsDBNull(7) ? null : reader.GetDecimal(7), reader.IsDBNull(8) ? null : reader.GetDecimal(8))
                {
                    RealmRecent = NullableLong(reader, 9),
                    RegionAvgSale = NullableLong(reader, 10),
                    ScannedAt = reader.IsDBNull(11) ? null : reader.GetDateTime(11)
                });
            }
        }

        var tsm = new Dictionary<int, List<ScanPoint>>();
        await using (var command = Scoped(connection, """
            SELECT p.entity_id, s.updated_at, NULLIF(p.min_buyout,0), NULLIF(p.market_value,0)
            FROM snapshots s
            JOIN data_sources ds ON ds.id=s.data_source_id
            JOIN auction_prices p ON p.snapshot_id=s.id
            WHERE ds.game_type=@game AND ds.region=@region AND ds.realm=@realm AND ds.scope='realm' AND ds.entity_type='item'
              AND s.updated_at >= now() - interval '7 days'
              AND p.entity_id IN (SELECT item_id FROM item_whitelist)
            ORDER BY p.entity_id, s.updated_at
            """))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt32(0);
                if (!tsm.TryGetValue(id, out var points)) tsm[id] = points = [];
                points.Add(new ScanPoint(reader.GetDateTime(1), NullableLong(reader, 2), NullableLong(reader, 3)));
            }
        }

        foreach (var item in items)
        {
            if (item.ScannedAt is not { } at) continue;
            if (!tsm.TryGetValue(item.ItemId, out var points)) tsm[item.ItemId] = points = [];
            if (points.Count == 0 || points[^1].At < at)
                points.Add(new ScanPoint(at, item.RealmMinBuyout, item.RealmMarketValue));
        }

        var snapshots = new Dictionary<DateTime, (DateTime At, DateTime FetchedAt, bool Whitelisted)>();
        var blizzard = new List<AhPoint>();
        try
        {
            await using var command = Scoped(connection, """
                SELECT s.last_modified, s.fetched_at, s.whitelist_applied, a.item_id, a.min_unit_price
                FROM ah_snapshots s
                LEFT JOIN ah_item_stats a ON a.snapshot_id=s.id AND a.item_id IN (SELECT item_id FROM item_whitelist)
                WHERE s.game_type=@game AND s.region=@region AND s.realm=@realm AND s.house_id=@house
                  AND s.last_modified >= now() - interval '7 days'
                """);
            command.Parameters.AddWithValue("house", houseId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var at = reader.GetDateTime(0);
                snapshots.TryAdd(at, (at, reader.GetDateTime(1), reader.GetBoolean(2)));
                if (!reader.IsDBNull(3)) blizzard.Add(new AhPoint(at, reader.GetInt32(3), NullableLong(reader, 4)));
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // Older price databases continue to serve TSM until the extractor applies the auction schema.
        }

        var trends = RealmScans.Merge(items.Select(i => i.ItemId), tsm, snapshots.Values.ToArray(), blizzard,
            items.ToDictionary(i => i.ItemId, i => i.AddedAt));
        var trendCutoff = DateTime.UtcNow.AddHours(-51);
        items = items.Select(item =>
        {
            if (!trends.TryGetValue(item.ItemId, out var series)) return item;
            var latest = series[^1];
            if (snapshots.ContainsKey(latest.At) && (item.ScannedAt is null || latest.At >= item.ScannedAt))
                item = item with { RealmMinBuyout = latest.MinBuyout, ScannedAt = latest.At };
            var points = series.Where(p => p.MinBuyout > 0 && p.At >= trendCutoff).ToList();
            if (points.Count == 0) return item;
            var shown = points.Where(p => p.At >= points[^1].At.AddHours(-48)).ToList();
            return item with
            {
                Trend = [.. shown.Select(p => p.MinBuyout!.Value)], TrendStart = shown[0].At,
                Change24h = TradingEngine.Change(points, TimeSpan.FromHours(24)), TrendChange = TradingEngine.Change(points, TimeSpan.FromHours(48))
            };
        }).ToList();
        return (new WhitelistData(enabled, updatedAt, items), trends);
    }

    /// <summary>Turns realm whitelist filtering on or off. Turning it on with no tracked items is refused.</summary>
    public async Task<bool> SetWhitelistEnabledAsync(bool enabled, CancellationToken ct)
    {
        await using var connection = await prices.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            UPDATE import_settings SET use_whitelist=@enabled, updated_at=now()
            WHERE NOT @enabled OR EXISTS (SELECT 1 FROM item_whitelist)
            """, connection);
        command.Parameters.AddWithValue("enabled", enabled);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>Tracks an item known to the price data. Returns false for unknown item ids.</summary>
    public async Task<bool> AddWhitelistItemAsync(int itemId, string? note, CancellationToken ct)
    {
        await using var connection = await prices.OpenConnectionAsync(ct);
        await using var command = Scoped(connection, """
            INSERT INTO item_whitelist (item_id, note)
            SELECT @id, @note WHERE EXISTS (SELECT 1 FROM entities WHERE game_type=@game AND entity_type='item' AND entity_id=@id)
            ON CONFLICT (item_id) DO UPDATE SET note = coalesce(EXCLUDED.note, item_whitelist.note)
            """);
        command.Parameters.AddWithValue("id", itemId);
        command.Parameters.Add(new NpgsqlParameter("note", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)note ?? DBNull.Value });
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>Stops tracking an item. The last item can't be removed while filtering is on (imports would fail).</summary>
    public async Task<bool> RemoveWhitelistItemAsync(int itemId, CancellationToken ct)
    {
        await using var connection = await prices.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand("""
            DELETE FROM item_whitelist WHERE item_id=@id
              AND (NOT coalesce((SELECT use_whitelist FROM import_settings), false) OR (SELECT count(*) FROM item_whitelist) > 1)
            """, connection);
        command.Parameters.AddWithValue("id", itemId);
        return await command.ExecuteNonQueryAsync(ct) == 1;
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
