using TsmDataExtractor.Csv;

namespace TsmDataExtractor.Data;

public enum PriceScope
{
    Realm,
    Commodities,
    Region
}

/// <summary>Game/region/realm segments of a TSM public data file location.</summary>
public sealed record SourceLocation(string? GameType, string? Region, string? Realm)
{
    public const string BaseUrl = "https://public-data.tradeskillmaster.com/";

    /// <summary>
    /// Reads segments from paths shaped like the public URLs:
    /// {game}/{region}/realm/{realm}/items.csv, {game}/{region}/commodities.csv, {game}/{region}/region/items.csv.
    /// </summary>
    public static SourceLocation FromPath(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var n = segments.Length;
        if (n >= 5 && segments[n - 3] == "realm")
        {
            return new SourceLocation(segments[n - 5], segments[n - 4], segments[n - 2]);
        }

        if (n >= 4 && segments[n - 2] == "region")
        {
            return new SourceLocation(segments[n - 4], segments[n - 3], null);
        }

        if (n >= 3 && segments[n - 1].Equals("commodities.csv", StringComparison.OrdinalIgnoreCase))
        {
            return new SourceLocation(segments[n - 3], segments[n - 2], null);
        }

        return new SourceLocation(null, null, null);
    }

    public SourceLocation OverrideWith(SourceLocation other) => new(
        other.GameType ?? GameType,
        other.Region ?? Region,
        other.Realm ?? Realm);
}

public sealed record DataSource(string GameType, string Region, string? Realm, PriceScope Scope, EntityType EntityType)
{
    public static DataSource Resolve(SourceLocation location, PriceFile file)
    {
        if (string.IsNullOrWhiteSpace(location.GameType) || string.IsNullOrWhiteSpace(location.Region))
        {
            throw new ArgumentException(
                "Game type and region are required (use --game and --region, or a TSM public data URL).");
        }

        var realm = string.IsNullOrWhiteSpace(location.Realm) ? null : location.Realm;
        PriceScope scope;
        if (file.Format == PriceFileFormat.Region)
        {
            if (realm is not null)
            {
                throw new ArgumentException("Region-wide files cannot be imported for a realm.");
            }

            scope = PriceScope.Region;
        }
        else if (realm is not null)
        {
            scope = PriceScope.Realm;
        }
        else if (file.EntityType == EntityType.Item)
        {
            scope = PriceScope.Commodities;
        }
        else
        {
            throw new ArgumentException("Realm pet files require a realm (use --realm).");
        }

        return new DataSource(
            location.GameType.ToLowerInvariant(),
            location.Region.ToLowerInvariant(),
            realm?.ToLowerInvariant(),
            scope,
            file.EntityType);
    }

    public override string ToString() =>
        $"{GameType}/{Region}/{(Realm is null ? Scope.ToString().ToLowerInvariant() : $"realm/{Realm}")}/{EntityType.ToString().ToLowerInvariant()}";
}
