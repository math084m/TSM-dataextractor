using Npgsql;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

[Collection("Database")]
public class InventoryTests
{
    [Fact]
    public void Parses_empty_locations_and_keeps_full_item_strings_for_the_selected_faction()
    {
        var locations = TsmInventory.Parse("""
            TradeSkillMasterDB = {
                ["s@Alt - Alliance - Normal@internalData@bagQuantity"] = {
                    ["i:6373"] = 60,
                    ["p:39:1:3"] = 1,
                },
                ["s@Alt - Alliance - Normal@internalData@bankQuantity"] = {
                },
                ["s@Other - Horde - Normal@internalData@bagQuantity"] = { ["i:6373"] = 100, },
                ["s@Other - Alliance - Other Realm@internalData@bagQuantity"] = { ["i:6373"] = 100, },
            }
            """, "normal-alliance");

        Assert.Collection(locations,
            bags =>
            {
                Assert.Equal(("Alt", "bags"), (bags.Character, bags.Location));
                Assert.Equal(60, bags.Items["i:6373"]);
                Assert.Equal(1, bags.Items["p:39:1:3"]);
            },
            bank =>
            {
                Assert.Equal("bank", bank.Location);
                Assert.Empty(bank.Items);
            });
    }

    [Fact]
    public void Rejects_an_invalid_location_instead_of_clearing_it()
    {
        Assert.Throws<InvalidDataException>(() => TsmInventory.Parse("""
            TradeSkillMasterDB = {
                ["s@Alt - Alliance - Normal@internalData@bankQuantity"] = { ["i:6373"] = false, },
            }
            """, "normal-alliance"));
    }

    [Fact]
    public void Parses_character_gold_for_the_selected_faction_only()
    {
        var balances = TsmInventory.ParseMoney("""
            TradeSkillMasterDB = {
                ["s@Alt - Alliance - Normal@internalData@money"] = 1234567,
                ["s@Main - Alliance - Normal@internalData@money"] = 0,
                ["s@Other - Horde - Normal@internalData@money"] = 999,
                ["s@internalData@money"] = 5,
                ["g@ @internalData@warbankMoney"] = 7,
            }
            """, "normal-alliance");

        Assert.Equal([new CharacterMoney("Alt", 1234567), new CharacterMoney("Main", 0)], balances);
    }

    [Theory]
    [InlineData("""["s@Alt - Alliance - Normal@internalData@money"] = -5,""")]
    [InlineData("""["s@Alt - Alliance - Normal@internalData@money"] = "5",""")]
    [InlineData("""
        ["s@Alt - Alliance - Normal@internalData@money"] = 5,
        ["s@Alt - Alliance - Normal@internalData@money"] = 6,
        """)]
    public void Rejects_invalid_or_duplicate_character_gold(string entries)
    {
        Assert.Throws<InvalidDataException>(() => TsmInventory.ParseMoney($"TradeSkillMasterDB = {{\n{entries}\n}}", "normal-alliance"));
    }

    [Fact]
    public async Task Character_gold_keeps_only_the_newest_save()
    {
        var connectionString = Environment.GetEnvironmentVariable("TSM_TEST_LEDGER_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), "TSM_TEST_LEDGER_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        var normalized = ConnectionStrings.Normalize(connectionString!);
        LedgerImporter.Migrate(normalized);
        await using var database = NpgsqlDataSource.Create(normalized);
        var importer = new LedgerImporter(database);
        var target = new LedgerTarget("test", "eu", $"test-{Guid.NewGuid():N}");
        var saveTime = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(2, await importer.ImportCharacterMoneyAsync(target, saveTime, [new("Alt", 500), new("Main", 900)], ct));
        Assert.Equal(0, await importer.ImportCharacterMoneyAsync(target, saveTime, [new("Alt", 500)], ct));
        Assert.Equal(1, await importer.ImportCharacterMoneyAsync(target, saveTime.AddMinutes(1), [new("Alt", 0)], ct));
        Assert.Equal(0, await importer.ImportCharacterMoneyAsync(target, saveTime, [new("Alt", 500)], ct));

        await using var command = database.CreateCommand(
            "SELECT character_name, copper FROM character_money WHERE realm = $1 ORDER BY character_name");
        command.Parameters.Add(new NpgsqlParameter { Value = target.Realm });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var gold = new List<(string, long)>();
        while (await reader.ReadAsync(ct)) gold.Add((reader.GetString(0), reader.GetInt64(1)));
        Assert.Equal([("Alt", 0L), ("Main", 900L)], gold);
    }

    [Fact]
    public async Task Current_inventory_replaces_locations_and_ignores_replays()
    {
        var connectionString = Environment.GetEnvironmentVariable("TSM_TEST_LEDGER_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), "TSM_TEST_LEDGER_CONNECTION_STRING is not set.");
        var ct = TestContext.Current.CancellationToken;
        var normalizedConnectionString = ConnectionStrings.Normalize(connectionString!);
        LedgerImporter.Migrate(normalizedConnectionString);
        await using var database = NpgsqlDataSource.Create(normalizedConnectionString);
        var importer = new LedgerImporter(database);
        var target = new LedgerTarget("test", "eu", $"test-{Guid.NewGuid():N}");
        var saveTime = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var initial = new InventoryLocation[]
        {
            new("Alt", "bags", new Dictionary<string, int> { ["i:6373"] = 60, ["i:13463"] = 5 }),
            new("Alt", "bank", new Dictionary<string, int> { ["i:6373"] = 10 }),
            new("Main", "bags", new Dictionary<string, int> { ["p:39:1:3"] = 1 }),
        };

        Assert.Equal(3, await importer.ImportInventoryAsync(target, saveTime, initial, ct));
        Assert.Equal(0, await importer.ImportInventoryAsync(target, saveTime, initial, ct));
        Assert.Equal(2, await importer.ImportInventoryAsync(target, saveTime.AddMinutes(1),
        [
            new("Alt", "bags", new Dictionary<string, int>()),
            new("Alt", "bank", new Dictionary<string, int> { ["i:6373"] = 12 }),
        ], ct));
        Assert.Equal(0, await importer.ImportInventoryAsync(target, saveTime, initial, ct));

        await using var count = database.CreateCommand("SELECT count(*) FROM inventory_locations WHERE realm = $1");
        count.Parameters.Add(new NpgsqlParameter { Value = target.Realm });
        Assert.Equal(3L, await count.ExecuteScalarAsync(ct));

        await using var command = database.CreateCommand("""
            SELECT character_name, location, entity_type, entity_id, quantity
            FROM current_inventory WHERE realm = $1 ORDER BY character_name
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = target.Realm });
        await using var reader = await command.ExecuteReaderAsync(ct);
        var stock = new List<(string Character, string Location, string Type, long Id, int Quantity)>();
        while (await reader.ReadAsync(ct))
        {
            stock.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4)));
        }

        Assert.Equal([("Alt", "bank", "item", 6373L, 12), ("Main", "bags", "pet", 39L, 1)], stock);
    }
}
