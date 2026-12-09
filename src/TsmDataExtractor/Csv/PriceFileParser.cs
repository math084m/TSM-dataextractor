using System.Globalization;

namespace TsmDataExtractor.Csv;

public enum EntityType
{
    Item,
    Pet
}

public enum PriceFileFormat
{
    /// <summary>Realm items/pets and region commodities: marketValue, minBuyout, recent, historical.</summary>
    Auction,

    /// <summary>Region-wide items/pets: marketValue, historical, avgSalePrice, saleRate, soldPerDay.</summary>
    Region
}

public sealed record PriceRow(
    int EntityId,
    string? Name,
    long? MarketValue,
    long? MinBuyout,
    long? Recent,
    long? Historical,
    long? AvgSalePrice,
    decimal? SaleRate,
    decimal? SoldPerDay);

public sealed record PriceFile(
    EntityType EntityType,
    PriceFileFormat Format,
    DateTimeOffset? UpdatedAt,
    IReadOnlyList<PriceRow> Rows);

/// <summary>Parses the CSV files published at https://public-data.tradeskillmaster.com.</summary>
public static class PriceFileParser
{
    private static readonly string[] AuctionColumns = ["marketValue", "minBuyout", "recent", "historical"];
    private static readonly string[] RegionColumns = ["marketValue", "historical", "avgSalePrice", "saleRate", "soldPerDay"];

    public static PriceFile Parse(TextReader reader)
    {
        using var records = CsvReader.ReadRecords(reader).GetEnumerator();
        if (!records.MoveNext())
        {
            throw new InvalidDataException("CSV file is empty.");
        }

        var header = records.Current
            .Select((name, index) => (name: name.Trim(), index))
            .ToDictionary(column => column.name, column => column.index, StringComparer.OrdinalIgnoreCase);

        var entityType = header.ContainsKey("itemId") ? EntityType.Item
            : header.ContainsKey("petSpeciesId") ? EntityType.Pet
            : throw new InvalidDataException("CSV header must contain 'itemId' or 'petSpeciesId'.");
        var format = RegionColumns.All(header.ContainsKey) ? PriceFileFormat.Region
            : AuctionColumns.All(header.ContainsKey) ? PriceFileFormat.Auction
            : throw new InvalidDataException("CSV header does not match a known TSM price file format.");
        if (!header.ContainsKey("updatedAt"))
        {
            throw new InvalidDataException("CSV header must contain 'updatedAt'.");
        }

        var idColumn = header[entityType == EntityType.Item ? "itemId" : "petSpeciesId"];
        var hasName = header.TryGetValue("name", out var nameColumn);

        var rows = new List<PriceRow>();
        var seenIds = new HashSet<int>();
        DateTimeOffset? updatedAt = null;
        var line = 1;
        while (records.MoveNext())
        {
            line++;
            var fields = records.Current;
            if (fields.Count != header.Count)
            {
                throw new InvalidDataException($"Line {line}: expected {header.Count} fields but found {fields.Count}.");
            }

            string Field(string column) => fields[header[column]];

            var rowUpdatedAt = DateTimeOffset.Parse(
                Field("updatedAt"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            if (updatedAt is null)
            {
                updatedAt = rowUpdatedAt;
            }
            else if (updatedAt != rowUpdatedAt)
            {
                throw new InvalidDataException(
                    $"Line {line}: updatedAt {rowUpdatedAt:O} differs from {updatedAt:O}; a file must contain a single scan.");
            }

            var id = int.Parse(fields[idColumn], NumberStyles.None, CultureInfo.InvariantCulture);
            if (!seenIds.Add(id))
            {
                throw new InvalidDataException($"Line {line}: duplicate id {id}.");
            }

            var name = hasName && !string.IsNullOrWhiteSpace(fields[nameColumn]) ? fields[nameColumn] : null;
            rows.Add(format == PriceFileFormat.Auction
                ? new PriceRow(id, name,
                    ParseLong(Field("marketValue"), line),
                    ParseLong(Field("minBuyout"), line),
                    ParseLong(Field("recent"), line),
                    ParseLong(Field("historical"), line),
                    null, null, null)
                : new PriceRow(id, name,
                    ParseLong(Field("marketValue"), line),
                    null,
                    null,
                    ParseLong(Field("historical"), line),
                    ParseLong(Field("avgSalePrice"), line),
                    ParseDecimal(Field("saleRate"), line),
                    ParseDecimal(Field("soldPerDay"), line)));
        }

        return new PriceFile(entityType, format, updatedAt, rows);
    }

    private static long? ParseLong(string value, int line) =>
        string.IsNullOrWhiteSpace(value) ? null
        : long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : throw new InvalidDataException($"Line {line}: '{value}' is not an integer.");

    private static decimal? ParseDecimal(string value, int line) =>
        string.IsNullOrWhiteSpace(value) ? null
        : decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : throw new InvalidDataException($"Line {line}: '{value}' is not a number.");
}
