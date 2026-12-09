using Npgsql;
using TsmDataExtractor.Csv;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

[Collection("Database")]
public class LedgerTests
{
    private static readonly string? ConnectionString = Environment.GetEnvironmentVariable("TSM_TEST_CONNECTION_STRING");

    private const string Buys = """
        itemString,stackSize,quantity,price,otherPlayer,player,time,source
        i:6373,60,60,325,Multiple Sellers,Pepe Max,1796772201,Auction
        i:6373,60,60,325,Multiple Sellers,Pepe Max,1796772201,Auction
        p:39:1:3,1,1,5000,Seller,Pepe Max,1796772300,Auction
        """;

    [Fact]
    public void Parses_raw_buys_and_numbers_identical_rows()
    {
        Assert.True(LedgerFileParser.TryParseFileName(@"C:\x\_raw\Normal_Buys.csv", out var realm, out var kind));
        Assert.Equal(("Normal", LedgerKind.Buy), (realm, kind));
        Assert.False(LedgerFileParser.TryParseFileName("export.log", out _, out _));

        var file = LedgerFileParser.Parse(new StringReader(Buys), realm, kind);

        Assert.Equal([1, 2, 1], file.ItemRows.Select(r => r.Occurrence));
        var first = file.ItemRows[0];
        Assert.Equal((EntityType.Item, 6373, 60, 325L), (first.EntityType!.Value, first.EntityId!.Value, first.Quantity, first.Price!.Value));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796772201), first.OccurredAt);
        Assert.Equal((EntityType.Pet, 39), (file.ItemRows[2].EntityType!.Value, file.ItemRows[2].EntityId!.Value));
    }

    [Fact]
    public void Parses_money_rows_and_rejects_missing_columns()
    {
        var file = LedgerFileParser.Parse(new StringReader("""
            type,amount,otherPlayer,player,time
            Money Transfer,150000,Alt,Pepe Max,1796772201
            """), "Normal", LedgerKind.Income);
        Assert.Equal(("Money Transfer", 150000L), (file.MoneyRows[0].Type, file.MoneyRows[0].Amount));

        Assert.Throws<InvalidDataException>(() =>
            LedgerFileParser.Parse(new StringReader("itemString,quantity,player\ni:1,1,X"), "Normal", LedgerKind.Sale));
    }

    [Fact]
    public async Task Reimporting_the_archive_only_adds_new_rows()
    {
        var ledgerConnectionString = Environment.GetEnvironmentVariable("TSM_TEST_LEDGER_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ConnectionString) || string.IsNullOrWhiteSpace(ledgerConnectionString),
            "TSM_TEST_CONNECTION_STRING and TSM_TEST_LEDGER_CONNECTION_STRING are not set.");
        var ct = TestContext.Current.CancellationToken;
        PriceImporter.Migrate(ConnectionString!);
        LedgerImporter.Migrate(ledgerConnectionString!);
        await using var database = NpgsqlDataSource.Create(ledgerConnectionString!);
        var importer = new LedgerImporter(database);
        await importer.LinkPricesAsync(ConnectionString!, ct);
        await importer.LinkPricesAsync(ConnectionString!, ct);
        var target = new LedgerTarget("test", "us", $"test-{Guid.NewGuid():N}");
        await using (var priceDatabase = NpgsqlDataSource.Create(ConnectionString!))
        {
            await new PriceImporter(priceDatabase).ImportAsync(
                new DataSource(target.GameType, target.Region, target.Realm, PriceScope.Realm, EntityType.Item),
                PriceFileParser.Parse(new StringReader("""
                    itemId,name,marketValue,minBuyout,recent,historical,updatedAt
                    6373,Elixir of Firepower,400,390,400,380,2026-12-09T10:00:00Z
                    """)), "test", ct);
        }

        var file = LedgerFileParser.Parse(new StringReader(Buys), "Normal", LedgerKind.Buy);
        Assert.Equal(3, await importer.ImportAsync(target, file, ct));
        Assert.Equal(0, await importer.ImportAsync(target, file, ct));

        var grown = LedgerFileParser.Parse(new StringReader(Buys + "\ni:6373,60,60,325,Multiple Sellers,Pepe Max,1796772201,Auction"), "Normal", LedgerKind.Buy);
        Assert.Equal(1, await importer.ImportAsync(target, grown, ct));

        await using var command = database.CreateCommand("""
            SELECT bought_quantity, bought_copper, avg_buy_price, name, market_value FROM ledger_item_summary
            WHERE realm = @realm AND entity_type = 'item' AND entity_id = 6373
            """);
        command.Parameters.AddWithValue("realm", target.Realm);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal((180L, 58500L, 325L, "Elixir of Firepower", 400L),
            (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), reader.GetInt64(4)));
    }
}
