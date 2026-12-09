-- Import settings, editable from the Gilded dashboard. A single row.
-- use_whitelist filters realm/commodity snapshots by item_whitelist. Region sale data is always stored in full
-- (and pruned to the retention period) so the whitelist can be reviewed against every traded item.
CREATE TABLE import_settings (
    id boolean PRIMARY KEY DEFAULT true CHECK (id),
    use_whitelist boolean NOT NULL DEFAULT false,
    updated_at timestamptz NOT NULL DEFAULT now()
);

INSERT INTO import_settings DEFAULT VALUES;

COMMENT ON TABLE item_whitelist IS
    'Tracked item ids. When import_settings.use_whitelist is true (or --use-whitelist/TSM_USE_WHITELIST overrides it), '
    'realm snapshots keep history only for these items. current_auction_prices and region data are never filtered.';

-- Newest realm/commodity scan per source, always every item (replaced on each newer import, about 1 MB).
-- Lets current-price views and deal finding see every item even when snapshot history is whitelisted.
CREATE TABLE current_auction_prices (
    data_source_id integer NOT NULL REFERENCES data_sources (id) ON DELETE CASCADE,
    entity_id integer NOT NULL,
    market_value bigint,
    min_buyout bigint,
    recent bigint,
    historical bigint,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (data_source_id, entity_id)
);

INSERT INTO current_auction_prices (data_source_id, entity_id, market_value, min_buyout, recent, historical, updated_at)
SELECT s.data_source_id, p.entity_id, p.market_value, p.min_buyout, p.recent, p.historical, s.updated_at
FROM latest_snapshots s
JOIN data_sources ds ON ds.id = s.data_source_id
JOIN auction_prices p ON p.snapshot_id = s.id
WHERE ds.scope <> 'region';

-- Same columns as before; now reads the unfiltered current scan instead of the latest stored snapshot.
CREATE OR REPLACE VIEW latest_auction_prices AS
SELECT ds.game_type, ds.region, ds.realm, ds.scope, ds.entity_type,
       c.entity_id, e.name, c.market_value, c.min_buyout, c.recent, c.historical,
       c.updated_at
FROM current_auction_prices c
JOIN data_sources ds ON ds.id = c.data_source_id
LEFT JOIN entities e
       ON e.game_type = ds.game_type AND e.entity_type = ds.entity_type AND e.entity_id = c.entity_id;
