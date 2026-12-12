# TSM-dataextractor

.NET 10 console tool that imports [TradeSkillMaster public pricing data](https://tradeskillmaster.com/public-data)
CSV files into PostgreSQL. Pricing data from TradeSkillMaster — see their terms of use (credit TSM, download each file at most once per update).

## Quick start

```powershell
docker compose up -d --wait          # PostgreSQL 17 on localhost:5432 (db/user: tsm, password: tsm-local)
dotnet run --project src/TsmDataExtractor -- import
```

The tool targets the `forever` EU realm **normal-alliance**: `import` without arguments downloads the realm prices
`https://public-data.tradeskillmaster.com/forever/eu/realm/normal-alliance/items.csv` (updated about hourly) and the region sale
statistics `https://public-data.tradeskillmaster.com/forever/eu/region/items.csv` (`avgSalePrice`, `saleRate`, `soldPerDay`; updated daily,
so most runs skip it as already imported).

`import` also accepts multiple local files and/or URLs. Game type, region and realm are read from paths shaped like the public URLs
(`{game}/{region}/realm/{realm}/items.csv`, `{game}/{region}/commodities.csv`, `{game}/{region}/region/items.csv`);
`--game`, `--region` and `--realm` override them. The file format (realm/commodity vs region, items vs pets) is detected from the CSV header.
Realm-format item files without a realm are stored as commodities.

Pending SQL migrations (`src/TsmDataExtractor/Migrations`, applied with Migr8) run automatically; `migrate` runs them alone.
Connection string (Npgsql format or `postgresql://` URL): `--connection`, else `TSM_CONNECTION_STRING`, else the docker-compose database.

## Scheduled import (GitHub Actions + Cloudflare)

`.github/workflows/import-prices.yml` runs the import. It has no GitHub cron (GitHub never fired it); the Cloudflare
Worker below starts it every two hours. It can also be started manually from the Actions tab.

| Setting (repo → Settings → Secrets and variables → Actions) | Kind | Default | Purpose |
| --- | --- | --- | --- |
| `TSM_CONNECTION_STRING` | secret | — (required) | Npgsql connection string of the hosted database. |
| `TSM_RETENTION_DAYS` | variable | `30` | Days of full 2-hour detail to keep before rolling up to daily rows (`0` = keep everything). |
| `TSM_USE_WHITELIST` | variable | unset | Optional override of the whitelist switch (`true`/`false`). Unset = use the switch in Gilded (`import_settings`). |
| `TSM_IMPORT_BLIZZARD` | variable | unset (off) | Set to `true` to enable the Blizzard auction import. TSM imports run regardless. |

### Scheduler (Cloudflare Workers, free)

The Worker in `scheduler` dispatches the workflow on `main` at 00:00, 02:00, 04:00, and so on (UTC)
(`0 */2 * * *`). The poll checks for a newer snapshot.
Publishing `{ "body": { "action": "import-prices" } }`
to `trigger-queue` also dispatches an immediate run. GitHub runs importer on its free standard runner; database
connection string stays in GitHub. No public Worker endpoint is needed.

1. Create a [fine-grained GitHub token](https://github.com/settings/personal-access-tokens/new) limited to this repository,
   with repository permission **Actions: Read and write**. Do not use your regular CLI token.
2. From the repository root, run the commands below. Paste the token only at Wrangler's secret prompt. On first setup,
   accept the prompt to create the Worker.

   ```powershell
   npx --yes wrangler@4 login
   npx --yes wrangler@4 secret put GITHUB_DISPATCH_TOKEN --config scheduler\wrangler.json
   npx --yes wrangler@4 deploy --config scheduler\wrangler.json
   ```

3. Allow up to 15 minutes for the trigger to propagate. After the next slot, check the Worker's logs for the run ID and
   confirm that run succeeded in GitHub Actions. Cloudflare-triggered runs appear as `workflow_dispatch`.
4. When the token expires, replace it with `wrangler secret put` again.
   Publish queue messages with a Cloudflare API token that has **Queues Edit** permission; failed jobs go to
   `trigger-queue-dlq` after three retries.

## Hosting (free): Neon

[Neon](https://neon.tech)'s free plan (no credit card) includes 1 GB of storage per project. Postgres is reachable from anywhere over TLS,
and compute scales to zero when idle, which is fine for a job that runs every two hours.

1. Create a Neon project (pick an EU region, e.g. Frankfurt), or run `neon init` in the repo root. It writes `DATABASE_URL` and
   `DATABASE_URL_UNPOOLED` to the git-ignored `.env.local`.
2. Add the repository secret `TSM_CONNECTION_STRING` with the **unpooled** URL (no `-pooler` in the host). `postgresql://` URLs
   and Npgsql strings both work:
   `gh secret set TSM_CONNECTION_STRING` and paste the `DATABASE_URL_UNPOOLED` value.
3. Run the workflow once manually. Migrations create the schema automatically.

Connections default to a 60-second timeout to allow for hosted database wake-up. Override it with `Timeout=90`
in an Npgsql string or `connect_timeout=90` in a PostgreSQL URL. Before migrations, the CLI checks connectivity
and retries transient connection failures up to three total attempts, waiting 5 then 10 seconds between attempts.
Authentication/configuration errors fail immediately; migrations and imports themselves are not retried.
If connection timeouts persist, check the Neon endpoint's status and network reachability from the Actions runner;
a connection timeout happens before migration SQL runs, so increasing `Command Timeout` will not fix it.

Measured size: one snapshot ≈ 7,700 rows × ~135 bytes, including indexes. With the default 30-day retention, detail stays at about
2.8M rows (~375 MB). Rolled-up daily rows add about 1 MB a day and the region file ~1 MB a day (one snapshot
per day, deleted after the retention period); `auction_price_profile` stays below ~50 MB (at most 84 rows per item). Without a whitelist,
1 GB lasts roughly 9 months. Lower `TSM_RETENTION_DAYS` or enable the whitelist to stretch storage further; with a small whitelist,
retention can safely be raised.

## Item whitelist

`item_whitelist` lists the items whose realm price **history** is kept. Filtering is switched on or off in Gilded
(Tracked items page), which sets `import_settings.use_whitelist`; `TSM_USE_WHITELIST` / `--use-whitelist` override it.
Items can be added or removed in Gilded too (Tracked items page, or *Track price history* in an item breakdown), or by SQL:

```sql
SELECT entity_id, name FROM entities WHERE name ILIKE '%copper%';
INSERT INTO item_whitelist (item_id, note) VALUES (2770, 'Copper Ore');
SELECT * FROM item_whitelist_named;
```

When filtering is on, the 2-hour realm snapshots (and so daily rollups and the hour-of-week profile) store only tracked
items. Always stored for every item, whatever the switch: item names, the newest realm scan (`current_auction_prices`,
which `latest_auction_prices` reads), and the daily region file. So current prices and deal finding still cover the whole
AH, and region sales show which items are worth tracking. Turning filtering on with an empty whitelist fails the import.
It doesn't delete earlier data. `snapshots.whitelist_applied` shows which snapshots were filtered, and `snapshots.row_count`
is the number of rows stored.

## Auction house listings (Blizzard API)

`auctions` reads one WoW Forever auction house from the Blizzard Game Data API and stores per-item supply next to the
TSM data. It needs a free client from https://develop.battle.net (`BLIZZARD_CLIENT_ID`/`BLIZZARD_CLIENT_SECRET`, as
repository secrets for the scheduled workflow, or in `.env.local` locally). The workflow skips it unless
`TSM_IMPORT_BLIZZARD` is `true` and both secrets are set. The local `auctions` command does not use this switch.

```powershell
dotnet run --project src/TsmDataExtractor -- auctions               # house 111 = EU Normal Alliance
dotnet run --project src/TsmDataExtractor -- auctions --house 110   # another house (or TSM_AH_HOUSE)
```

Blizzard doesn't document the Forever routes (`/data/wow/ruleset/2/auctions/{houseId}` and `/commodities`, namespace
`dynamic-forever-eu`), so they can change. House 111 was matched to `normal-alliance` by comparing its minimum prices
with TSM's realm scan. Requests send `If-Modified-Since`, so an unchanged snapshot is skipped. Listings with
`bonus_lists` (random-suffix variants) and bid-only listings are ignored. History follows the whitelist switch like
TSM realm snapshots and is deleted after the retention period.

Gilded uses Blizzard's lowest buyout for tracked items and trade signals when its snapshot is at least as recent as
TSM's and covers the item. TSM fills the older history and provides a fallback when Blizzard is behind. Set
`TSM_AH_HOUSE` in the dashboard environment or `.env.local` if the scheduled importer uses a different house.
Blizzard adds listing depth and quantities, but does not report completed sales. TSM's market value and EU sale data
still feed fair value and liquidity; disappeared Blizzard listings are not counted as sales.

| Table | Contents |
| --- | --- |
| `ah_snapshots` | One row per house snapshot (`last_modified`), with `previous_last_modified` (what new/gone compare against), listing and item counts. |
| `ah_item_stats` | Per item per snapshot: `listings`, `quantity`, `min_unit_price`, quantity-weighted `median_unit_price`, `depth_5/10/25` (units at most 5/10/25% above the minimum), `short_quantity`, `new_quantity`, `gone_quantity` and `gone_long_quantity` (vanished listings that previously had LONG/VERY_LONG time left; not confirmed sales). |
| `ah_current_listings` | Listings of the newest snapshot per house, replaced on each import. |

## Schema

| Table / view | Contents |
| --- | --- |
| `data_sources` | One row per file location: game type, region, realm (NULL unless scope `realm`), scope (`realm`/`commodities`/`region`), entity type (`item`/`pet`). |
| `snapshots` | One row per imported file, keyed by source + `updated_at` (TSM scan time). Re-importing the same scan is skipped. |
| `entities` | Item / pet species names per game type (trigram index for `ILIKE '%text%'` searches). |
| `auction_prices` | Realm and commodity prices per snapshot: `market_value`, `min_buyout`, `recent`, `historical`. |
| `auction_prices_daily` | Rolled-up days: `samples`, `market_value_avg/min/max`, `min_buyout_min` (ignores 0 = no listing), `recent_avg`, `historical_avg`. |
| `auction_price_profile` | Hour-of-week profile of rolled-up snapshots per item: 84 two-hour UTC buckets (`bucket` = (ISO weekday − 1) × 12 + hour / 2), `samples`, `listed`, and sums of `ln(min_buyout / market_value)`. |
| `auction_price_profile_stats` | Profile over all history (rolled-up plus detail): `listed_share`, `buyout_to_market` (geometric mean), `log_ratio_stddev`. |
| `item_whitelist` | Item ids to store (prices and names) when `TSM_USE_WHITELIST` is on (`item_id`, `note`, `added_at`); `item_whitelist_named` adds names. |
| `region_prices` | Region prices: `market_value`, `historical`, `avg_sale_price`, `sale_rate`, `sold_per_day` (not rolled up). |
| `latest_auction_prices`, `latest_region_prices` | Prices from the newest snapshot of each source, with names. |
| `auction_prices_by_day` | One row per item per day across rolled-up and recent data, with names. |

All prices are in copper (1 gold = 10,000 copper). After each import, snapshots from UTC days older than the retention period
are aggregated into `auction_prices_daily` and `auction_price_profile` and deleted, so timing patterns survive retention. `rollup` runs this step on its own.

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

## Personal ledger (private database)

`ledger` imports your TSM accounting data (sales, buys, cancelled, expired, income, expense) into a **separate, private
database**, so the price database can be shared without exposing your trades. Input is the raw archive written by the
`export_ledger.py` watcher in `Documents\TSM_Ledger_Forever\_raw\` (`{tsmRealm}_{Kind}.csv`, exact copper and Unix times).

```powershell
dotnet run --project src/TsmDataExtractor -- ledger                      # default folder
dotnet run --project src/TsmDataExtractor -- ledger D:\backup\TSM_Ledger  # other folder or files
```

| Setting | Default | Purpose |
| --- | --- | --- |
| `--ledger-connection` / `TSM_LEDGER_CONNECTION_STRING` | local `tsm_ledger` database | Private ledger database (own migrations in `LedgerMigrations`). |
| `--connection` / `TSM_CONNECTION_STRING` | local `tsm` database | Price database the ledger reads prices from. |
| `--game` / `--region` / `--realm` | `forever` / `eu` / `normal-alliance` | Price data source the ledger rows belong to. |

Re-running is safe: rows already stored are skipped (identical rows are numbered by `occurrence`, so real duplicates are kept).
The ledger database reads prices from the price database through `postgres_fdw`. Each run points the link at
`--connection`, so the price database host must be reachable from the ledger database server. Use your own credentials
for the link. The local docker-compose server creates `tsm_ledger` on first start; for an existing volume run
`docker compose exec database createdb -U tsm tsm_ledger`.

On Neon, create the ledger as a second database (`ledger`) in the price project and lock it down so shared roles cannot
connect:

```sql
REVOKE ALL ON DATABASE ledger FROM PUBLIC;
```

Create the friend's role with SQL (`CREATE ROLE ... LOGIN`) and grant it only read access on the price database. Roles
created in the Neon Console, CLI or API get `neon_superuser` (admin, reads all data) and must not be shared.

For local runs, the CLI reads the nearest ignored `.env.local`: it uses Neon's `DATABASE_URL_UNPOOLED` for prices and
`TSM_LEDGER_CONNECTION_STRING` for the private ledger database. Keep the ledger connection string local; do not add it
to repository Actions secrets. The scheduled GitHub workflow only needs the shared price database's `TSM_CONNECTION_STRING`.

| Ledger table / view | Contents |
| --- | --- |
| `ledger_item_events` | `sale`/`buy`/`cancelled`/`expired` rows: item, quantity, `price` (copper each), players, `occurred_at`, source. |
| `ledger_money_events` | `income`/`expense` rows: `type`, `amount` (copper), players, `occurred_at`. |
| `ledger_item_events_named` | Item events with names. |
| `ledger_item_summary` | Per item: bought/sold quantity and copper, average buy/sale price, expired/cancelled, `net_quantity` (bought − sold, an estimate of holdings), current `market_value`/`min_buyout`. |
| `prices.entities`, `prices.latest_auction_prices`, `prices.auction_prices_by_day` | Foreign tables reading the price database. |

## Current inventory (private database)

Pass `SavedVariables\TradeSkillMaster.lua` to `ledger` to import the last saved bags, bank, mail and auctions for the
selected realm and faction (`normal-alliance` by default). The local watcher passes these files alongside its CSV
archive. `inventory_locations` keeps only the latest cache per character and location; newer empty caches clear old
stock, and re-importing an older file cannot roll counts back. `saved_at` is the file save time, not the last scan of
each bank or mailbox. Log in and open the bank on each character, then `/reload` or log out to refresh its cache.
Missing locations aren't treated as empty; guild and warband banks aren't included.

The same file also provides each character's carried gold (TSM's `money` value, exact copper). `character_money` keeps
only the latest balance per character, with the same newer-save-wins rule. It excludes unclaimed mail gold, gold in
auction deposits, and guild/warband bank gold. Characters without a saved value are unknown, not zero.

```powershell
dotnet run --project src\TsmDataExtractor -- ledger "D:\path\to\SavedVariables\TradeSkillMaster.lua"
```

```sql
-- Stock across characters and locations, with item variants kept separate
SELECT item_string, sum(quantity) AS in_stock
FROM current_inventory
WHERE game_type = 'forever' AND region = 'eu' AND realm = 'normal-alliance'
GROUP BY item_string;
```

## Gilded dashboard (localhost)

The private inventory and trading UI is the foundation for future market analysis. Start it from the repository:

```powershell
dotnet run --project src\TsmDashboard
```

Open **http://localhost:5080**. It reads the same ignored `.env.local` as the extractor: `DATABASE_URL_UNPOOLED`
(or `TSM_CONNECTION_STRING`) for prices and `TSM_LEDGER_CONNECTION_STRING` for the private ledger.
The app binds only to loopback, serves its assets locally, and never sends database credentials to the browser.
Apart from your own buy prices, soulbound flags and the tracked-items whitelist (in the price database), it only reads data. It doesn't run migrations (the `ledger` import does) or change the
watcher. Writes require a same-origin request from the app itself. No Docker or frontend build is required.

- **Overview:** liquid gold (carried gold, i.e. what you can spend without selling stock), estimated stock value, units,
  characters, per-character wallets, and a 30-day trading pulse.
- **Inventory:** bags, bank and mail. Search by name, ID, or exact TSM item string; filter by character/location; inspect each item's stock.
  **Verify by location** shows the saved quantities per character and location, including empty caches.
  Missing caches are explicitly unknown, not zero. Variants remain separate.
  **Cost / unit** and **Unrealized** (market − cost × units shown) use an account-wide cost basis per exact item string.
  Held units (all characters, including auctions) are matched to the newest purchases first, assuming older units sold
  first: TSM-recorded buys first, then your own buy prices, and any remaining units at current market value
  (flagged **est.**). Add or delete your own buy prices (quantity, unit price like `1g 50s` or `1.5`, optional date and
  note) in the item dialog. They're stored in the private `cost_lots` table.
  Mark items **Soulbound** in the item dialog (e.g. an equipped BoE) to exclude those units from market value, stock
  value and unrealized results; set how many when you hold several. Stored account-wide per item string in
  `soulbound_items`. Auction listings are never treated as bound. TSM doesn't say which copy is bound, so the bound
  units are spread evenly across bags, bank and mail.
- **Active actions:** your active auctions — listed quantities per item and character from TSM's last saved AH cache, valued at market value
  (TSM doesn't save your listing price, post time, or per-auction expiry), plus cache status per character.
- **Trading ledger:** purchases, sales, expired/cancelled auctions, other income/expenses; character, event and date
  filters; paginated records and totals over the entire selected range. Cash flow is not realized profit.
- **Tracked items:** the whitelist filtering switch (turning it off asks for confirmation), the tracked items with current
  realm/region prices and EU sales per day, and add by item ID. **7d trend** shows a sparkline of the realm market value per
  scan over the last 7 days and the first-to-last change (green ▲ rising, red ▼ falling, grey ▬ within ±3%; hover for details).
  **Not tracked** lists every other item in the latest realm scan
  or region data, searchable and sorted by EU gold traded per day, to find items worth tracking. Stop tracking from the item
  breakdown (asks for confirmation). See [Item whitelist](#item-whitelist). The switch and list live in the shared price database,
  so they also apply to anyone else using it.
- **Risk & selling:** exposure on everything you hold (sellable units incl. active auctions, filtered by character).
  Metrics: liquid gold share vs the 25% reserve, largest position, value carrying risk flags, and what posting the rest
  would bring after the 5% cut. Per item: value, share of item value, 7d trend, **EU demand held** (your units as a share
  of one day of EU-wide sales), cheapest realm listing, **Post at**, net per unit and margin vs cost basis. Post at
  undercuts the cheapest listing by 1c, kept between 80% and 2× fair value (middle of realm market, realm recent and EU
  average sale); **Hold** when the cheapest listing is more than 20% under fair value. Flags: concentrated (≥10% of item
  value), slow to sell (≥25% of a day of EU sales), falling (≤−10% in 7d), below cost (>1% under cost basis), undercut,
  and no sales data.
- **Market analysis (trade signals):** position trading on tracked items using robust Bollinger bands, Wilder RSI(14),
  a volatility stop and fixed-fractional sizing. Fair value = median of the 3-day median realm min buyout, the 3-day median
  market value and the EU average sale price; σ = robust (MAD) volatility of log min buyout. **Buy** (a limit order: buy up
  to Qty at ≤ the shown price) needs the price ≥ 20% (or 2σ) under fair value, expected ROI after the 5% cut ≥ 15%,
  RSI ≤ 35, no new low in the latest scan, ≥ 1 EU sale/day at ≥ 10% sale rate, and ≥ 1g expected profit for the whole
  position (Qty × net gain per unit). Size = 2% of equity (liquid gold +
  holdings after the cut) at risk against a stop of max(15%, 3σ), capped at 25% of equity and 25% of a day of EU sales,
  and never spending below **Keep at least** (default 150g, saved in the browser). Spendable gold goes to the best expected
  ROI first. Items need 12 realm scans (1 day) before they can signal. The **signal log** replays every stored scan of the
  last 48 hours, so it shows what started or ended while you were away. On **Risk & selling**, held items with a known
  buy price get an exit signal: take profit (net ≥ cost + 15%), sell spike (price above the upper band), stop loss, time stop
  (10 days), or hold. Trends on Tracked items and Risk use the realm min buyout over 24h/48h.

Clicking an item opens its breakdown with a **price history** chart (7 days, 30 days or all): realm market value and
lowest buyout per 2-hour scan (daily averages/lows once rolled up), the EU region average sale price, and your own buys and
sales as dots, plus median/low/high and how the latest lowest buyout compares with the median. A second chart shows EU
units sold per day. The breakdown also has *Track price history* to add or remove the item from the whitelist.

Click a column header to sort a table; click again to reverse. Paged tables (Not tracked, Trading ledger) sort on the server across all pages.

Use **Refresh data** after the watcher imports a game save. There is no background polling to keep Neon awake.
Inventory timestamps are SavedVariables file save times, not proof the bank/mail/AH was freshly scanned.
The UI shows the last exported quantities, not a live game connection or bag-slot/equipment layout.
Valuations use the latest positive realm market value per base item/species (the EU region market value when the realm scan
has none, marked *EU region* in the item breakdown), before fees; missing prices are excluded
and their unpriced units are shown. Unknown names remain visible as item IDs. Item details show market scan times.
The **Market analysis** navigation is intentionally marked as coming later; no buy/sell signals are fabricated.

Item icons resolve base item IDs through Wowhead's Classic metadata service and image CDN. The local server fetches
only public item IDs/icon names, never character names, quantities, transactions, or database credentials.
Images are cached in `%LOCALAPPDATA%\Gilded\icons` and reused after restarts, so cached icons work offline.
Downloads are lazy and shared across views, with a 15-minute retry delay for unavailable icons.
Unknown/custom items and pet species retain a letter fallback; variant item strings share their base item's icon.
Icons do not change TSM names, quantities, or valuations. No external scripts run in the browser.

The item dialog also shows the **vendor sell price** (same Wowhead tooltip, cached in `%LOCALAPPDATA%\Gilded\vendor`) and the
per-unit **auction deposit** lost if an auction expires or is cancelled. WoW Forever faction houses charge 5%, 20% or 60% of vendor
value for 2h, 8h or 24h auctions (minimum 1 copper) and take a 5% cut on sale, as measured by wowfah.com; Blizzard hasn't
published them. Forever-only items unknown to Wowhead show the vendor price as unknown.

For a published build:

```powershell
dotnet publish src\TsmDashboard -c Release -o artifacts\gilded
.\artifacts\gilded\TsmDashboard.exe --contentRoot "$PWD\artifacts\gilded"
```

## Tests

```powershell
dotnet test
```

The database tests run only when `TSM_TEST_CONNECTION_STRING` points to a disposable PostgreSQL database. The ledger
database test also needs `TSM_TEST_LEDGER_CONNECTION_STRING`, a second disposable database whose server can reach the first.
