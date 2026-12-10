using Npgsql;
using TsmDataExtractor.Csv;
using TsmDataExtractor.Data;

string[] DefaultSourceUrls =
[
    "https://public-data.tradeskillmaster.com/forever/eu/realm/normal-alliance/items.csv",
    "https://public-data.tradeskillmaster.com/forever/eu/region/items.csv"
];
const int DefaultRetentionDays = 30;
const string DefaultConnectionString = "Host=localhost;Port=5432;Database=tsm;Username=tsm;Password=tsm-local";
const string DefaultLedgerConnectionString = "Host=localhost;Port=5432;Database=tsm_ledger;Username=tsm;Password=tsm-local";
var DefaultLedgerFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "TSM_Ledger_Forever");
var usage = $$"""
    TSM public pricing data extractor (https://tradeskillmaster.com/public-data)

    Usage:
      tsm-extractor migrate
      tsm-extractor rollup [--retention-days <days>]
      tsm-extractor import [<file-or-url>...] [--game <gameType>] [--region <regionSlug>] [--realm <realmSlug>]
                           [--use-whitelist true|false]
      tsm-extractor ledger [<folder-or-file>...] [--game <gameType>] [--region <regionSlug>] [--realm <realmSlug>]
      tsm-extractor auctions [--house <houseId>] [--game <gameType>] [--region <regionSlug>] [--realm <realmSlug>]
                             [--use-whitelist true|false]

    Without inputs, import downloads the realm prices and the region sale rates:
      {{string.Join("\n      ", DefaultSourceUrls)}}

    Game, region and realm are read from TSM URLs/paths shaped like
      {game}/{region}/realm/{realm}/items.csv, {game}/{region}/commodities.csv, {game}/{region}/region/items.csv
    and can be overridden with the options. Realm-format item files without a realm are imported as commodities.

    After importing, realm/commodity snapshots older than the retention period are rolled up into
    one row per item per day (auction_prices_daily) plus an hour-of-week price profile
    (auction_price_profile) and deleted, to bound database size. Older region snapshots are deleted.

    ledger imports TSM accounting CSVs archived by export_ledger.py ({tsmRealm}_{Kind}.csv, e.g. Normal_Buys.csv)
    into the private ledger database, separate from the (shareable) price database.
    A folder is searched in its _raw subfolder when present. Without inputs it reads {{DefaultLedgerFolder}}.
    Pass TradeSkillMaster.lua files as additional inputs to refresh current bags, bank, mail, auctions and gold.
    Rows already imported are skipped. --game/--region/--realm name the price data the ledger is joined to
    (default forever/eu/normal-alliance). The ledger database reads prices from the price database
    (--connection) via postgres_fdw; the price host must be reachable from the ledger database server.

    auctions reads one WoW Forever auction house from the Blizzard Game Data API (BLIZZARD_CLIENT_ID and
    BLIZZARD_CLIENT_SECRET from the environment or .env.local) into ah_item_stats in the price database:
    listings, quantity, min/median unit price, depth and new/gone quantities per item. --house defaults to
    $TSM_AH_HOUSE or {{AuctionTarget.DefaultHouseId}} (EU Normal Alliance); --game/--region/--realm label the TSM source it matches.

    Options:
      --connection <connectionString>  Price database: Npgsql string or postgresql:// URL. Defaults to
                                       $TSM_CONNECTION_STRING or the local docker-compose database.
      --ledger-connection <connectionString>
                                       Private ledger database. Defaults to $TSM_LEDGER_CONNECTION_STRING
                                       or the tsm_ledger database in the local docker-compose server.
      --retention-days <days>          Days of full snapshot detail to keep; 0 keeps everything.
                                       Defaults to $TSM_RETENTION_DAYS or {{DefaultRetentionDays}}.
      --use-whitelist true|false       Only store realm prices for items in item_whitelist (region data is
                                       always stored in full). Overrides the import_settings.use_whitelist
                                       switch in the price database (toggled from Gilded). Defaults to
                                       $TSM_USE_WHITELIST, else that setting.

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

var unknown = options.Keys.Except(["connection", "ledger-connection", "game", "region", "realm", "retention-days", "use-whitelist", "house"], StringComparer.OrdinalIgnoreCase).ToList();
if (unknown.Count > 0)
{
    Console.Error.WriteLine($"Unknown option(s): {string.Join(", ", unknown.Select(o => "--" + o))}");
    return 1;
}

var localEnvironment = ConnectionStrings.ReadLocalEnvironment();
var connectionString = ConnectionStrings.Normalize(options.GetValueOrDefault("connection")
    ?? Environment.GetEnvironmentVariable("TSM_CONNECTION_STRING")
    ?? localEnvironment.GetValueOrDefault("TSM_CONNECTION_STRING")
    ?? localEnvironment.GetValueOrDefault("DATABASE_URL_UNPOOLED")
    ?? DefaultConnectionString);
var ledgerConnectionString = ConnectionStrings.Normalize(options.GetValueOrDefault("ledger-connection")
    ?? Environment.GetEnvironmentVariable("TSM_LEDGER_CONNECTION_STRING")
    ?? localEnvironment.GetValueOrDefault("TSM_LEDGER_CONNECTION_STRING")
    ?? DefaultLedgerConnectionString);

var retentionText = options.GetValueOrDefault("retention-days") ?? Environment.GetEnvironmentVariable("TSM_RETENTION_DAYS");
var retentionDays = DefaultRetentionDays;
if (!string.IsNullOrWhiteSpace(retentionText) && (!int.TryParse(retentionText, out retentionDays) || retentionDays < 0))
{
    Console.Error.WriteLine($"Retention days must be a whole number >= 0 (got '{retentionText}').");
    return 1;
}

var whitelistText = options.GetValueOrDefault("use-whitelist") ?? Environment.GetEnvironmentVariable("TSM_USE_WHITELIST");
bool? useWhitelist;
switch (whitelistText?.Trim().ToLowerInvariant())
{
    case null or "":
        useWhitelist = null;
        break;
    case "false" or "0" or "no":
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
        await DatabaseStartup.WaitUntilReadyAsync(connectionString);
        PriceImporter.Migrate(connectionString);
        Console.WriteLine("Database is up to date.");
        return 0;

    case "import":
        if (inputs.Count == 0)
        {
            inputs.AddRange(DefaultSourceUrls);
        }

        await DatabaseStartup.WaitUntilReadyAsync(connectionString);
        PriceImporter.Migrate(connectionString);
        var importExitCode = await ImportAllAsync();
        await RollUpAsync();
        return importExitCode;

    case "rollup":
        await DatabaseStartup.WaitUntilReadyAsync(connectionString);
        PriceImporter.Migrate(connectionString);
        await RollUpAsync();
        return 0;

    case "auctions":
        return await ImportAuctionsAsync();

    case "ledger":
        if (inputs.Count == 0)
        {
            inputs.Add(DefaultLedgerFolder);
        }

        await DatabaseStartup.WaitUntilReadyAsync(ledgerConnectionString);
        LedgerImporter.Migrate(ledgerConnectionString);
        return await ImportLedgerAsync();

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


async Task<int> ImportLedgerAsync()
{
    var target = new LedgerTarget(
        options.GetValueOrDefault("game") ?? "forever",
        options.GetValueOrDefault("region") ?? "eu",
        options.GetValueOrDefault("realm") ?? "normal-alliance");
    var files = new List<string>();
    foreach (var input in inputs.Select(Path.GetFullPath))
    {
        if (Directory.Exists(input))
        {
            var folder = Directory.Exists(Path.Combine(input, "_raw")) ? Path.Combine(input, "_raw") : input;
            files.AddRange(Directory.GetFiles(folder, "*_*.csv").Where(f => LedgerFileParser.TryParseFileName(f, out _, out _)).Order());
        }
        else if (File.Exists(input))
        {
            files.Add(input);
        }
        else
        {
            Console.Error.WriteLine($"Ledger input not found: {input}");
            return 1;
        }
    }

    if (files.Count == 0)
    {
        Console.Error.WriteLine("No ledger CSV or TradeSkillMaster.lua files found.");
        return 1;
    }

    await using var database = NpgsqlDataSource.Create(ledgerConnectionString);
    var importer = new LedgerImporter(database);
    if (files.Any(path => !IsSavedVariables(path)))
    {
        await importer.LinkPricesAsync(connectionString);
    }

    var failed = false;
    foreach (var path in files)
    {
        try
        {
            if (IsSavedVariables(path))
            {
                var info = new FileInfo(path);
                var savedAt = info.LastWriteTimeUtc;
                var size = info.Length;
                var text = await File.ReadAllTextAsync(path);
                var inventory = TsmInventory.Parse(text, target.Realm);
                var balances = TsmInventory.ParseMoney(text, target.Realm);
                info.Refresh();
                if (info.LastWriteTimeUtc != savedAt || info.Length != size)
                {
                    throw new IOException("SavedVariables changed during the read; retry after WoW finishes saving.");
                }

                var updated = await importer.ImportInventoryAsync(target, savedAt, inventory);
                var money = await importer.ImportCharacterMoneyAsync(target, savedAt, balances);
                Console.WriteLine($"{info.Name}: {updated} new of {inventory.Count} inventory location snapshots, " +
                                  $"{money} new of {balances.Count} character gold balances.");
                continue;
            }

            if (!LedgerFileParser.TryParseFileName(path, out var tsmRealm, out var kind))
            {
                throw new InvalidDataException("Expected {tsmRealm}_{Kind}.csv or TradeSkillMaster.lua.");
            }

            using var reader = new StreamReader(path);
            var file = LedgerFileParser.Parse(reader, tsmRealm, kind);
            var stored = await importer.ImportAsync(target, file);
            Console.WriteLine($"{Path.GetFileName(path)}: {stored} new of {file.RowCount} rows.");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NpgsqlException)
        {
            failed = true;
            Console.Error.WriteLine($"Failed to import {path}: {ex.Message}");
        }
    }

    return failed ? 2 : 0;
}

static bool IsSavedVariables(string path) =>
    Path.GetFileName(path).Equals("TradeSkillMaster.lua", StringComparison.OrdinalIgnoreCase);

async Task<int> ImportAuctionsAsync()
{
    string? Setting(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : localEnvironment.GetValueOrDefault(name);
    var clientId = Setting("BLIZZARD_CLIENT_ID");
    var clientSecret = Setting("BLIZZARD_CLIENT_SECRET");
    if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
    {
        Console.Error.WriteLine("BLIZZARD_CLIENT_ID and BLIZZARD_CLIENT_SECRET must be set (environment or .env.local).");
        return 1;
    }

    var houseText = options.GetValueOrDefault("house") ?? Setting("TSM_AH_HOUSE") ?? AuctionTarget.DefaultHouseId.ToString();
    if (!int.TryParse(houseText, out var houseId) || houseId <= 0)
    {
        Console.Error.WriteLine($"House must be a positive auction house id (got '{houseText}').");
        return 1;
    }

    var target = new AuctionTarget(options.GetValueOrDefault("game") ?? "forever", options.GetValueOrDefault("region") ?? "eu",
        options.GetValueOrDefault("realm") ?? "normal-alliance", houseId);
    await DatabaseStartup.WaitUntilReadyAsync(connectionString);
    PriceImporter.Migrate(connectionString);
    await using var database = NpgsqlDataSource.Create(connectionString);
    var importer = new AuctionImporter(database, useWhitelist);
    using var http = BlizzardAuctionClient.CreateHttpClient();
    var client = new BlizzardAuctionClient(http, clientId, clientSecret, target.Region);
    var snapshot = await client.FetchAsync(houseId, await importer.ReadLatestAsync(target));
    if (snapshot is null)
    {
        Console.WriteLine($"Auction house {houseId}: no newer snapshot.");
    }
    else
    {
        var result = await importer.ImportAsync(target, snapshot);
        Console.WriteLine($"Auction house {houseId} snapshot {result.LastModified:u}: {result.Outcome}, {result.Listings} listing(s) " +
                          $"of {result.Items} item(s) stored{(result.WhitelistApplied ? " (whitelist)" : "")}.");
    }

    if (retentionDays > 0)
    {
        var cutoffDay = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-retentionDays);
        Console.WriteLine($"Deleted {await importer.PruneAsync(cutoffDay)} auction snapshot(s) from before {cutoffDay:yyyy-MM-dd}.");
    }

    return 0;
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
    var pruned = await new PriceImporter(database).PruneRegionAsync(cutoffDay);
    Console.WriteLine($"Rolled up {rolledUp} snapshot(s) from before {cutoffDay:yyyy-MM-dd} into daily prices; " +
                      $"deleted {pruned} older region snapshot(s).");
}