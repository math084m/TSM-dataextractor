# TSM-dataextractor

.NET 10 console tool that imports [TradeSkillMaster public pricing data](https://tradeskillmaster.com/public-data)
CSV files into PostgreSQL. Pricing data from TradeSkillMaster — see their terms of use (credit TSM, download each file at most once per update).

## Quick start

```powershell
docker compose up -d --wait          # PostgreSQL 17 on localhost:5432 (db/user: tsm, password: tsm-local)
dotnet run --project src/TsmDataExtractor -- import
```

The tool targets the `forever` EU realm **normal-alliance**: `import` without arguments downloads
`https://public-data.tradeskillmaster.com/forever/eu/realm/normal-alliance/items.csv`. TSM updates realm files a few times a day.

`import` also accepts multiple local files and/or URLs. Game type, region and realm are read from paths shaped like the public URLs
(`{game}/{region}/realm/{realm}/items.csv`, `{game}/{region}/commodities.csv`, `{game}/{region}/region/items.csv`);
`--game`, `--region` and `--realm` override them. The file format (realm/commodity vs region, items vs pets) is detected from the CSV header.
Realm-format item files without a realm are stored as commodities.

Pending SQL migrations (`src/TsmDataExtractor/Migrations`, applied with Migr8) run automatically; `migrate` runs them alone.
Connection string (Npgsql format or `postgresql://` URL): `--connection`, else `TSM_CONNECTION_STRING`, else the docker-compose database.

## Scheduled import (GitHub Actions)

`.github/workflows/import-prices.yml` runs hourly. It imports only when the UTC hour is a multiple of `IMPORT_INTERVAL_HOURS`,
so the default runs at 00, 02, 04 … UTC. It can also be started manually from the Actions tab.

| Setting (repo → Settings → Secrets and variables → Actions) | Kind | Default | Purpose |
| --- | --- | --- | --- |
| `TSM_CONNECTION_STRING` | secret | — (required) | Npgsql connection string of the hosted database. |
| `IMPORT_INTERVAL_HOURS` | variable | `2` | Import every N hours (1–24). |
| `TSM_RETENTION_DAYS` | variable | `14` | Days of full 2-hour detail to keep before rolling up to daily rows (`0` = keep everything). |
| `TSM_USE_WHITELIST` | variable | `false` | `true` = only store prices for item ids in `item_whitelist`. |

GitHub may delay scheduled runs at busy times, and disables schedules in public repositories after 60 days without repository activity.

## Hosting (free): Neon

[Neon](https://neon.tech)'s free plan (no credit card) includes 1 GB of storage per project. Postgres is reachable from anywhere over TLS,
and compute scales to zero when idle, which is fine for a job that runs every 2 hours.

1. Create a Neon project (pick an EU region, e.g. Frankfurt), or run `neon init` in the repo root. It writes `DATABASE_URL` and
   `DATABASE_URL_UNPOOLED` to the git-ignored `.env.local`.
2. Add the repository secret `TSM_CONNECTION_STRING` with the **unpooled** URL (no `-pooler` in the host). `postgresql://` URLs
   and Npgsql strings both work:
   `gh secret set TSM_CONNECTION_STRING` and paste the `DATABASE_URL_UNPOOLED` value.
3. Run the workflow once manually. Migrations create the schema automatically.

Measured size: one snapshot ≈ 7,700 rows × ~135 bytes, including indexes. With the default 14-day retention, detail stays at about
1.3M rows (~180 MB). Rolled-up daily rows add about 1 MB a day (~375 MB a year), so 1 GB lasts roughly two years.
Lower `TSM_RETENTION_DAYS` to stretch it further.

## Item whitelist

The whitelist is maintained by hand in the `item_whitelist` table. It is used only when `TSM_USE_WHITELIST` is `true`
(CLI: `--use-whitelist true`); the default imports every item. Item names (`entities`) are still stored for all items,
so ids can be found by name:

```sql
SELECT entity_id, name FROM entities WHERE name ILIKE '%copper%';
INSERT INTO item_whitelist (item_id, note) VALUES (2770, 'Copper Ore');
SELECT * FROM item_whitelist_named;
```

Enabling the whitelist with an empty table fails the import instead of storing nothing. Turning it on does not delete
previously stored prices for other items. `snapshots.whitelist_applied` shows which snapshots were filtered, and
`snapshots.row_count` is the number of rows stored.

## Schema

| Table / view | Contents |
| --- | --- |
| `data_sources` | One row per file location: game type, region, realm (NULL unless scope `realm`), scope (`realm`/`commodities`/`region`), entity type (`item`/`pet`). |
| `snapshots` | One row per imported file, keyed by source + `updated_at` (TSM scan time). Re-importing the same scan is skipped. |
| `entities` | Item / pet species names per game type (trigram index for `ILIKE '%text%'` searches). |
| `auction_prices` | Realm and commodity prices per snapshot: `market_value`, `min_buyout`, `recent`, `historical`. |
| `auction_prices_daily` | Rolled-up days: `samples`, `market_value_avg/min/max`, `min_buyout_min` (ignores 0 = no listing), `recent_avg`, `historical_avg`. |
| `item_whitelist` | Item ids to keep when `TSM_USE_WHITELIST` is on (`item_id`, `note`, `added_at`); `item_whitelist_named` adds names. |
| `region_prices` | Region prices: `market_value`, `historical`, `avg_sale_price`, `sale_rate`, `sold_per_day` (not rolled up). |
| `latest_auction_prices`, `latest_region_prices` | Prices from the newest snapshot of each source, with names. |
| `auction_prices_by_day` | One row per item per day across rolled-up and recent data, with names. |

All prices are in copper (1 gold = 10,000 copper). After each import, snapshots from UTC days older than the retention period
are aggregated into `auction_prices_daily` and deleted. `rollup` runs this step on its own.

Indexes cover the common queries; each runs in under 1 ms at 1.3M rows:

```sql
-- Current prices by name
SELECT name, market_value / 10000.0 AS gold FROM latest_auction_prices WHERE name ILIKE '%copper%';
-- Intraday history of one item (last retention period)
SELECT s.updated_at, p.market_value FROM auction_prices p JOIN snapshots s ON s.id = p.snapshot_id
WHERE p.entity_id = 2770 ORDER BY s.updated_at;
-- Long-term daily history
SELECT day, market_value_avg, market_value_min, market_value_max FROM auction_prices_by_day WHERE entity_id = 2770 ORDER BY day;
```

## Tests

```powershell
dotnet test
```

The database tests run only when `TSM_TEST_CONNECTION_STRING` points to a disposable PostgreSQL database.
