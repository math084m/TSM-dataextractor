using System.Globalization;

namespace TsmDataExtractor.Csv;

public enum LedgerKind
{
    Sale,
    Buy,
    Cancelled,
    Expired,
    Income,
    Expense
}

/// <summary>A sale, buy, cancelled or expired auction. Price is copper per item (null for cancelled/expired).</summary>
public sealed record LedgerItemRow(
    string ItemString,
    EntityType? EntityType,
    int? EntityId,
    int? StackSize,
    int Quantity,
    long? Price,
    string? OtherPlayer,
    string Player,
    DateTimeOffset OccurredAt,
    string? Source,
    int Occurrence);

/// <summary>Gold income or expense. Amount is copper.</summary>
public sealed record LedgerMoneyRow(
    string Type,
    long Amount,
    string? OtherPlayer,
    string Player,
    DateTimeOffset OccurredAt,
    int Occurrence);

public sealed record LedgerFile(
    LedgerKind Kind,
    string TsmRealm,
    IReadOnlyList<LedgerItemRow> ItemRows,
    IReadOnlyList<LedgerMoneyRow> MoneyRows)
{
    public int RowCount => ItemRows.Count + MoneyRows.Count;
}

/// <summary>
/// Parses the raw TSM accounting CSVs archived by export_ledger.py as {tsmRealm}_{Kind}.csv
/// (e.g. Normal_Buys.csv). Times are Unix seconds and money is copper, exactly as stored by TSM.
/// </summary>
public static class LedgerFileParser
{
    private static readonly Dictionary<string, LedgerKind> KindsByFileSuffix = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Sales"] = LedgerKind.Sale,
        ["Buys"] = LedgerKind.Buy,
        ["Cancelled"] = LedgerKind.Cancelled,
        ["Expired"] = LedgerKind.Expired,
        ["Income"] = LedgerKind.Income,
        ["Expense"] = LedgerKind.Expense
    };

    /// <summary>Reads realm and kind from a file name like Normal_Buys.csv; false for other files.</summary>
    public static bool TryParseFileName(string path, out string tsmRealm, out LedgerKind kind)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var separator = name.LastIndexOf('_');
        tsmRealm = separator > 0 ? name[..separator] : "";
        kind = default;
        return separator > 0 && KindsByFileSuffix.TryGetValue(name[(separator + 1)..], out kind);
    }

    public static LedgerFile Parse(TextReader reader, string tsmRealm, LedgerKind kind)
    {
        using var records = CsvReader.ReadRecords(reader).GetEnumerator();
        if (!records.MoveNext())
        {
            return new LedgerFile(kind, tsmRealm, [], []);
        }

        var header = records.Current
            .Select((name, index) => (name: name.Trim(), index))
            .ToDictionary(column => column.name, column => column.index, StringComparer.OrdinalIgnoreCase);
        var isMoney = kind is LedgerKind.Income or LedgerKind.Expense;
        string[] required = isMoney
            ? ["type", "amount", "player", "time"]
            : kind is LedgerKind.Sale or LedgerKind.Buy
                ? ["itemString", "quantity", "price", "player", "time"]
                : ["itemString", "quantity", "player", "time"];
        var missing = required.Where(column => !header.ContainsKey(column)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDataException($"Ledger CSV for {kind} is missing column(s): {string.Join(", ", missing)}.");
        }

        var items = new List<LedgerItemRow>();
        var money = new List<LedgerMoneyRow>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var line = 1;
        while (records.MoveNext())
        {
            line++;
            var record = records.Current;
            var key = string.Join('\u001f', record);
            var occurrence = seen[key] = seen.GetValueOrDefault(key) + 1;
            string? Field(string column) =>
                header.TryGetValue(column, out var index) && index < record.Count && record[index].Trim() is { Length: > 0 } value
                    ? value
                    : null;
            string Required(string column) =>
                Field(column) ?? throw new InvalidDataException($"Line {line}: '{column}' is empty.");

            var occurredAt = DateTimeOffset.FromUnixTimeSeconds(ParseLong(Required("time"), "time", line));
            if (isMoney)
            {
                money.Add(new LedgerMoneyRow(
                    Required("type"), ParseLong(Required("amount"), "amount", line), Field("otherPlayer"),
                    Required("player"), occurredAt, occurrence));
                continue;
            }

            var itemString = Required("itemString");
            var (entityType, entityId) = ParseItemString(itemString);
            var price = Field("price") is { } priceText ? ParseLong(priceText, "price", line) : (long?)null;
            items.Add(new LedgerItemRow(
                itemString, entityType, entityId,
                Field("stackSize") is { } stack ? (int)ParseLong(stack, "stackSize", line) : null,
                (int)ParseLong(Required("quantity"), "quantity", line),
                price, Field("otherPlayer"), Required("player"), occurredAt, Field("source"), occurrence));
        }

        return new LedgerFile(kind, tsmRealm, items, money);
    }

    /// <summary>TSM item strings: "i:6373" or "i:6373::..." (items), "p:39:1:3" (battle pets).</summary>
    public static (EntityType? Type, int? Id) ParseItemString(string itemString)
    {
        var parts = itemString.Split(':');
        EntityType? type = parts[0] switch
        {
            "i" => EntityType.Item,
            "p" => EntityType.Pet,
            _ => null
        };
        return type is not null && parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? (type, id)
            : (null, null);
    }

    private static long ParseLong(string text, string column, int line) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidDataException($"Line {line}: '{column}' is not a whole number ('{text}').");
}
