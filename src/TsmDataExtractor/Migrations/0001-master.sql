-- Create the TradeSkillMaster public pricing data schema.

CREATE EXTENSION IF NOT EXISTS pg_trgm;

-- One row per published CSV file location, e.g. forever/eu/realm/normal-alliance/items.csv.
-- realm is NULL for region-wide and commodity files.
CREATE TABLE data_sources (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    game_type text NOT NULL,
    region text NOT NULL,
    realm text,
    scope text NOT NULL CHECK (scope IN ('realm', 'commodities', 'region')),
    entity_type text NOT NULL CHECK (entity_type IN ('item', 'pet')),
    CONSTRAINT uq_data_sources UNIQUE NULLS NOT DISTINCT (game_type, region, realm, scope, entity_type),
    CONSTRAINT ck_data_sources_realm CHECK ((scope = 'realm') = (realm IS NOT NULL))
);

-- Item and pet species names, per game type (ids are only unique within a game type).
CREATE TABLE entities (
    game_type text NOT NULL,
    entity_type text NOT NULL CHECK (entity_type IN ('item', 'pet')),
    entity_id integer NOT NULL,
    name text,
    PRIMARY KEY (game_type, entity_type, entity_id)
);

-- Supports name searches such as name ILIKE '%copper%'.
CREATE INDEX ix_entities_name_trgm ON entities USING gin (name gin_trgm_ops);

-- One row per imported file; updated_at is the upstream TSM scan time of that file.
CREATE TABLE snapshots (
    id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    data_source_id integer NOT NULL REFERENCES data_sources (id) ON DELETE CASCADE,
    updated_at timestamptz NOT NULL,
    imported_at timestamptz NOT NULL DEFAULT now(),
    row_count integer NOT NULL,
    origin text NOT NULL,
    CONSTRAINT uq_snapshots UNIQUE (data_source_id, updated_at)
);

-- Realm items/pets and region commodities, one row per item per snapshot. All prices are in copper.
-- Snapshots older than the retention period are rolled up into auction_prices_daily and deleted.
CREATE TABLE auction_prices (
    snapshot_id integer NOT NULL REFERENCES snapshots (id) ON DELETE CASCADE,
    entity_id integer NOT NULL,
    market_value bigint,
    min_buyout bigint,
    recent bigint,
    historical bigint,
    PRIMARY KEY (snapshot_id, entity_id)
);

-- Item price history: WHERE entity_id = ? ORDER BY snapshot_id.
CREATE INDEX ix_auction_prices_entity_snapshot ON auction_prices (entity_id, snapshot_id);

-- One row per item per UTC day for rolled-up snapshots. min_buyout_min ignores 0 (no listing).
CREATE TABLE auction_prices_daily (
    data_source_id integer NOT NULL REFERENCES data_sources (id) ON DELETE CASCADE,
    entity_id integer NOT NULL,
    day date NOT NULL,
    samples integer NOT NULL,
    market_value_avg bigint,
    market_value_min bigint,
    market_value_max bigint,
    min_buyout_min bigint,
    recent_avg bigint,
    historical_avg bigint,
    PRIMARY KEY (data_source_id, entity_id, day)
);

-- Region-wide items/pets (published daily, so not rolled up). All prices are in copper.
CREATE TABLE region_prices (
    snapshot_id integer NOT NULL REFERENCES snapshots (id) ON DELETE CASCADE,
    entity_id integer NOT NULL,
    market_value bigint,
    historical bigint,
    avg_sale_price bigint,
    sale_rate numeric,
    sold_per_day numeric,
    PRIMARY KEY (snapshot_id, entity_id)
);

CREATE INDEX ix_region_prices_entity_snapshot ON region_prices (entity_id, snapshot_id);

-- Sample-weighted average of two averages; used when merging daily rollups.
CREATE FUNCTION merge_avg(a bigint, a_samples integer, b bigint, b_samples integer) RETURNS bigint
LANGUAGE sql IMMUTABLE AS
$$ SELECT CASE
    WHEN a IS NULL THEN b
    WHEN b IS NULL THEN a
    ELSE round((a::numeric * a_samples + b::numeric * b_samples) / (a_samples + b_samples))::bigint
END $$;

CREATE VIEW latest_snapshots AS
SELECT DISTINCT ON (data_source_id) *
FROM snapshots
ORDER BY data_source_id, updated_at DESC;

CREATE VIEW latest_auction_prices AS
SELECT ds.game_type, ds.region, ds.realm, ds.scope, ds.entity_type,
       p.entity_id, e.name, p.market_value, p.min_buyout, p.recent, p.historical,
       s.updated_at
FROM latest_snapshots s
JOIN data_sources ds ON ds.id = s.data_source_id
JOIN auction_prices p ON p.snapshot_id = s.id
LEFT JOIN entities e
       ON e.game_type = ds.game_type AND e.entity_type = ds.entity_type AND e.entity_id = p.entity_id;

CREATE VIEW latest_region_prices AS
SELECT ds.game_type, ds.region, ds.entity_type,
       p.entity_id, e.name, p.market_value, p.historical, p.avg_sale_price, p.sale_rate, p.sold_per_day,
       s.updated_at
FROM latest_snapshots s
JOIN data_sources ds ON ds.id = s.data_source_id
JOIN region_prices p ON p.snapshot_id = s.id
LEFT JOIN entities e
       ON e.game_type = ds.game_type AND e.entity_type = ds.entity_type AND e.entity_id = p.entity_id;

-- Full daily price history: rolled-up days plus days still held as individual snapshots.
CREATE VIEW auction_prices_by_day AS
WITH days AS (
    SELECT data_source_id, entity_id, day, samples,
           market_value_avg, market_value_min, market_value_max, min_buyout_min, recent_avg, historical_avg
    FROM auction_prices_daily
    UNION ALL
    SELECT s.data_source_id, p.entity_id, (s.updated_at AT TIME ZONE 'UTC')::date, count(*)::integer,
           round(avg(p.market_value))::bigint, min(p.market_value), max(p.market_value),
           min(NULLIF(p.min_buyout, 0)), round(avg(p.recent))::bigint, round(avg(p.historical))::bigint
    FROM snapshots s
    JOIN auction_prices p ON p.snapshot_id = s.id
    GROUP BY s.data_source_id, p.entity_id, (s.updated_at AT TIME ZONE 'UTC')::date
)
SELECT ds.game_type, ds.region, ds.realm, ds.scope, ds.entity_type,
       d.entity_id, e.name, d.day, d.samples,
       d.market_value_avg, d.market_value_min, d.market_value_max, d.min_buyout_min, d.recent_avg, d.historical_avg
FROM days d
JOIN data_sources ds ON ds.id = d.data_source_id
LEFT JOIN entities e
       ON e.game_type = ds.game_type AND e.entity_type = ds.entity_type AND e.entity_id = d.entity_id;
