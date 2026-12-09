using Npgsql;
using TsmDataExtractor.Csv;
using TsmDataExtractor.Data;

const string DefaultSourceUrl = "https://public-data.tradeskillmaster.com/forever/eu/realm/normal-alliance/items.csv";
const int DefaultRetentionDays = 14;
const string DefaultConnectionString = "Host=localhost;Port=5432;Database=tsm;Username=tsm;Password=tsm-local";
var usage = $$"""
    TSM public pricing data extractor (https://tradeskillmaster.com/public-data)

    Usage:
      tsm-extractor migrate
      tsm-extractor rollup [--retention-days <days>]
      tsm-extractor import [<file-or-url>...] [--game <gameType>] [--region <regionSlug>] [--realm <realmSlug>]
                           [--use-whitelist true|false]

    Without inputs, import downloads {{DefaultSourceUrl}}.

    Game, region and realm are read from TSM URLs/paths shaped like
      {game}/{region}/realm/{realm}/items.csv, {game}/{region}/commodities.csv, {game}/{region}/region/items.csv
    and can be overridden with the options. Realm-format item files without a realm are imported as commodities.

    After importing, realm/commodity snapshots older than the retention period are rolled up into
    one row per item per day (auction_prices_daily) and deleted, to bound database size.

    Options:
      --connection <connectionString>  Npgsql string or postgresql:// URL. Defaults to
                                       $TSM_CONNECTION_STRING or the local docker-compose database.
      --retention-days <days>          Days of full snapshot detail to keep; 0 keeps everything.
                                       Defaults to $TSM_RETENTION_DAYS or {{DefaultRetentionDays}}.
      --use-whitelist true|false       Only store item prices for ids in the item_whitelist table.
                                       Defaults to $TSM_USE_WHITELIST or false.

    Examples:
      tsm-extractor import
      tsm-extractor import items.csv --game forever --region eu --realm normal-alliance
    """;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(usage);
    return args.Length == 0 ? 1 : 0;
}

var command = args[0];
var inputs = new List<string>();
var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
for (var i = 1; i < args.Length; i++)
{
    if (args[i].StartsWith("--", StringComparison.Ordinal))
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine($"Missing value for {args[i]}.");
            return 1;
        }

        options[args[i][2..]] = args[++i];
    }
    else
    {
        inputs.Add(args[i]);
    }
}

var unknown = options.Keys.Except(["connection", "game", "region", "realm", "retention-days", "use-whitelist"], StringComparer.OrdinalIgnoreCase).ToList();
if (unknown.Count > 0)
{
    Console.Error.WriteLine($"Unknown option(s): {string.Join(", ", unknown.Select(o => "--" + o))}");
    return 1;
}

var connectionString = ConnectionStrings.Normalize(options.GetValueOrDefault("connection")
    ?? Environment.GetEnvironmentVariable("TSM_CONNECTION_STRING")
    ?? DefaultConnectionString);

var retentionText = options.GetValueOrDefault("retention-days") ?? Environment.GetEnvironmentVariable("TSM_RETENTION_DAYS");
var retentionDays = DefaultRetentionDays;
if (!string.IsNullOrWhiteSpace(retentionText) && (!int.TryParse(retentionText, out retentionDays) || retentionDays < 0))
{
    Console.Error.WriteLine($"Retention days must be a whole number >= 0 (got '{retentionText}').");
    return 1;
}

var whitelistText = options.GetValueOrDefault("use-whitelist") ?? Environment.GetEnvironmentVariable("TSM_USE_WHITELIST");
bool useWhitelist;
switch (whitelistText?.Trim().ToLowerInvariant())
{
    case null or "" or "false" or "0" or "no":
        useWhitelist = false;
        break;
    case "true" or "1" or "yes":
        useWhitelist = true;
        break;
    default:
        Console.Error.WriteLine($"Use whitelist must be true or false (got '{whitelistText}').");
        return 1;
}

switch (command)
{
    case "migrate":
        PriceImporter.Migrate(connectionString);
        Console.WriteLine("Database is up to date.");
        return 0;

    case "import":
        if (inputs.Count == 0)
        {
            inputs.Add(DefaultSourceUrl);
        }

        PriceImporter.Migrate(connectionString);
        var importExitCode = await ImportAllAsync();
        await RollUpAsync();
        return importExitCode;

    case "rollup":
        PriceImporter.Migrate(connectionString);
        await RollUpAsync();
        return 0;

    default:
        Console.Error.WriteLine($"Unknown command '{command}'.");
        Console.WriteLine(usage);
        return 1;
}

async Task<int> ImportAllAsync()
{
    await using var database = NpgsqlDataSource.Create(connectionString);
    using var http = new HttpClient();
    http.DefaultRequestHeaders.UserAgent.ParseAdd("TsmDataExtractor/1.0");
    var importer = new PriceImporter(database, useWhitelist);
    var overrides = new SourceLocation(
        options.GetValueOrDefault("game"), options.GetValueOrDefault("region"), options.GetValueOrDefault("realm"));

    var failed = false;
    foreach (var input in inputs)
    {
        try
        {
            var isUrl = Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
            var origin = isUrl ? uri!.ToString() : Path.GetFullPath(input);
            PriceFile file;
            if (isUrl)
            {
                await using var stream = await http.GetStreamAsync(uri);
                using var reader = new StreamReader(stream);
                file = PriceFileParser.Parse(reader);
            }
            else
            {
                using var reader = new StreamReader(origin);
                file = PriceFileParser.Parse(reader);
            }

            var location = SourceLocation.FromPath(isUrl ? uri!.AbsolutePath : origin).OverrideWith(overrides);
            var source = DataSource.Resolve(location, file);
            var result = await importer.ImportAsync(source, file, origin);
            Console.WriteLine(result.Outcome switch
            {
                ImportOutcome.Imported when result.WhitelistApplied =>
                    $"Imported {result.StoredCount} of {result.RowCount} rows (whitelist) for {source} (scan {result.UpdatedAt:u}).",
                ImportOutcome.Imported => $"Imported {result.StoredCount} rows for {source} (scan {result.UpdatedAt:u}).",
                ImportOutcome.AlreadyImported => $"Skipped {source}: scan {result.UpdatedAt:u} already imported.",
                _ => $"Skipped {source}: file has no rows."
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or HttpRequestException or FormatException or OverflowException or InvalidOperationException)
        {
            failed = true;
            Console.Error.WriteLine($"Failed to import {input}: {ex.Message}");
        }
    }

    return failed ? 2 : 0;
}


async Task RollUpAsync()
{
    if (retentionDays == 0)
    {
        return;
    }

    await using var database = NpgsqlDataSource.Create(connectionString);
    var cutoffDay = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-retentionDays);
    var rolledUp = await new PriceImporter(database).RollUpAsync(cutoffDay);
    Console.WriteLine($"Rolled up {rolledUp} snapshot(s) from before {cutoffDay:yyyy-MM-dd} into daily prices.");
}