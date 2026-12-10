using TsmDataExtractor.Csv;
using TsmDataExtractor.Data;

namespace TsmDataExtractor.Tests;

public class PriceFileParserTests
{
    [Fact]
    public void Parses_realm_items_with_quoted_and_empty_names()
    {
        var file = PriceFileParser.Parse(new StringReader(""""
            itemId,name,marketValue,minBuyout,recent,historical,updatedAt
            3041,"""Mage-Eye"" Blunderbuss",3875,3880,3888,3919,2026-12-08T15:18:09Z
            3899,"Legends of the Gurubashi, Volume 3",694,80,80,190,2026-12-08T15:18:09Z
            284574,,3200,0,0,2800,2026-12-08T15:18:09Z
            """"));

        Assert.Equal(EntityType.Item, file.EntityType);
        Assert.Equal(PriceFileFormat.Auction, file.Format);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 15, 18, 9, TimeSpan.Zero), file.UpdatedAt);
        Assert.Equal(3, file.Rows.Count);
        Assert.Equal("\"Mage-Eye\" Blunderbuss", file.Rows[0].Name);
        Assert.Equal("Legends of the Gurubashi, Volume 3", file.Rows[1].Name);
        Assert.Equal(new PriceRow(284574, null, 3200, 0, 0, 2800, null, null, null), file.Rows[2]);
    }

    [Fact]
    public void Parses_region_pets_with_prices_beyond_int32()
    {
        var file = PriceFileParser.Parse(new StringReader(
            "petSpeciesId,name,marketValue,historical,avgSalePrice,saleRate,soldPerDay,updatedAt\r\n" +
            "115,Land Shark,4384761308,1163588300,474990500,0.016,12.5,2026-12-08T08:37:05Z\r\n"));

        Assert.Equal(EntityType.Pet, file.EntityType);
        Assert.Equal(PriceFileFormat.Region, file.Format);
        Assert.Equal(new PriceRow(115, "Land Shark", 4384761308, null, null, 1163588300, 474990500, 0.016m, 12.5m), file.Rows.Single());
    }

    [Fact]
    public void Header_only_file_has_no_scan_time()
    {
        var file = PriceFileParser.Parse(new StringReader("itemId,name,marketValue,minBuyout,recent,historical,updatedAt\n"));

        Assert.Empty(file.Rows);
        Assert.Null(file.UpdatedAt);
    }

    [Theory]
    [InlineData("foo,bar\n1,2\n")]
    [InlineData("itemId,name,marketValue,minBuyout,recent,historical,updatedAt\n1,a,1,1,1\n")]
    [InlineData("itemId,name,marketValue,minBuyout,recent,historical,updatedAt\n1,a,1,1,1,1,2026-12-08T15:18:09Z\n2,b,1,1,1,1,2026-12-09T15:18:09Z\n")]
    [InlineData("itemId,name,marketValue,minBuyout,recent,historical,updatedAt\n1,a,1,1,1,1,2026-12-08T15:18:09Z\n1,b,1,1,1,1,2026-12-08T15:18:09Z\n")]
    [InlineData("itemId,name,marketValue,minBuyout,recent,historical,updatedAt\n1,\"a,1,1,1,1,2026-12-08T15:18:09Z\n")]
    public void Rejects_invalid_files(string csv)
    {
        Assert.Throws<InvalidDataException>(() => PriceFileParser.Parse(new StringReader(csv)));
    }
}

public class ConnectionStringsTests
{
    [Fact]
    public void Converts_neon_url_to_npgsql_connection_string()
    {
        var result = new Npgsql.NpgsqlConnectionStringBuilder(ConnectionStrings.Normalize(
            "postgresql://neondb_owner:p%40ss@ep-x.eu-central-1.aws.neon.tech/neondb?sslmode=require&channel_binding=require"));

        Assert.Equal("ep-x.eu-central-1.aws.neon.tech", result.Host);
        Assert.Equal(5432, result.Port);
        Assert.Equal("neondb_owner", result.Username);
        Assert.Equal("p@ss", result.Password);
        Assert.Equal("neondb", result.Database);
        Assert.Equal(Npgsql.SslMode.Require, result.SslMode);
        Assert.Equal(Npgsql.ChannelBinding.Require, result.ChannelBinding);
    }

    [Fact]
    public void Gives_npgsql_connection_strings_a_cold_start_timeout()
    {
        const string value = "Host=localhost;Database=tsm;Username=tsm;Password=x";

        var result = new Npgsql.NpgsqlConnectionStringBuilder(ConnectionStrings.Normalize(value));

        Assert.Equal(60, result.Timeout);
        result.Remove("Timeout");
        Assert.Equal(value, result.ConnectionString);
    }

    [Theory]
    [InlineData("postgresql://user:pass@localhost/db", 60)]
    [InlineData("postgres://user:pass@localhost/db?connect_timeout=90", 90)]
    [InlineData("postgresql://user:pass@localhost/db?sslmode=require&connect_timeout=0", 0)]
    [InlineData("Host=localhost;Timeout=90", 90)]
    [InlineData("Host=localhost;Timeout=15", 15)]
    [InlineData("Host=localhost;Timeout=0", 0)]
    public void Preserves_explicit_connection_timeouts_and_defaults_urls(string value, int expected)
    {
        var result = new Npgsql.NpgsqlConnectionStringBuilder(ConnectionStrings.Normalize(value));

        Assert.Equal(expected, result.Timeout);
    }
}

public class DataSourceTests
{
    private static PriceFile File(EntityType type, PriceFileFormat format) => new(type, format, DateTimeOffset.UnixEpoch, []);

    [Theory]
    [InlineData("/retail/us/realm/area-52/items.csv", EntityType.Item, PriceFileFormat.Auction, "retail", "us", "area-52", PriceScope.Realm)]
    [InlineData("/retail/eu/realm/silvermoon/pets.csv", EntityType.Pet, PriceFileFormat.Auction, "retail", "eu", "silvermoon", PriceScope.Realm)]
    [InlineData("/retail/us/commodities.csv", EntityType.Item, PriceFileFormat.Auction, "retail", "us", null, PriceScope.Commodities)]
    [InlineData("/classic/eu/region/items.csv", EntityType.Item, PriceFileFormat.Region, "classic", "eu", null, PriceScope.Region)]
    public void Resolves_source_from_public_url_path(
        string path, EntityType type, PriceFileFormat format, string game, string region, string? realm, PriceScope scope)
    {
        var source = DataSource.Resolve(SourceLocation.FromPath(path), File(type, format));

        Assert.Equal(new DataSource(game, region, realm, scope, type), source);
    }

    [Fact]
    public void Options_override_path_segments()
    {
        var location = SourceLocation.FromPath(@"C:\data\items.csv")
            .OverrideWith(new SourceLocation("Classic", "EU", "Firemaw"));

        var source = DataSource.Resolve(location, File(EntityType.Item, PriceFileFormat.Auction));

        Assert.Equal(new DataSource("classic", "eu", "firemaw", PriceScope.Realm, EntityType.Item), source);
    }

    [Fact]
    public void Requires_game_and_region()
    {
        Assert.Throws<ArgumentException>(() =>
            DataSource.Resolve(SourceLocation.FromPath("items.csv"), File(EntityType.Item, PriceFileFormat.Auction)));
    }

    [Fact]
    public void Rejects_region_file_for_realm()
    {
        Assert.Throws<ArgumentException>(() =>
            DataSource.Resolve(new SourceLocation("retail", "us", "area-52"), File(EntityType.Item, PriceFileFormat.Region)));
    }
}
