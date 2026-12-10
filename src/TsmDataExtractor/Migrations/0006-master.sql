-- Auction house snapshots from the Blizzard Game Data API (WoW Forever: /data/wow/ruleset/{id}/auctions/{houseId}).
-- Kept apart from the TSM tables. Blizzard does not document the Forever routes, so they may change.
-- Prices are asking prices in copper per unit. Listings with bonus_lists (random-suffix variants) are skipped.
-- History follows import_settings.use_whitelist like TSM realm snapshots: when on, only whitelisted items are stored.

CREATE TABLE ah_snapshots (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    house_id integer NOT NULL,
    last_modified timestamptz NOT NULL,
    -- Snapshot the new/gone counts compare against; NULL for the first snapshot of a house.
    previous_last_modified timestamptz,
    fetched_at timestamptz NOT NULL DEFAULT now(),
    listings integer NOT NULL,
    items integer NOT NULL,
    whitelist_applied boolean NOT NULL,
    CONSTRAINT uq_ah_snapshots UNIQUE (game_type, region, realm, house_id, last_modified)
);

-- One row per item per snapshot. depth_N = units listed at most N% above min_unit_price.
-- new_quantity/gone_quantity compare listing ids with the previous snapshot. gone_long_quantity only counts listings
-- that had LONG or VERY_LONG time left, so they were sold or cancelled rather than expired (a disappearance is a hint
-- of a sale, not proof). Items that sold out keep a row with listings = 0.
CREATE TABLE ah_item_stats (
    snapshot_id bigint NOT NULL REFERENCES ah_snapshots (id) ON DELETE CASCADE,
    item_id integer NOT NULL,
    listings integer NOT NULL,
    quantity integer NOT NULL,
    min_unit_price bigint,
    median_unit_price bigint,
    depth_5 integer NOT NULL,
    depth_10 integer NOT NULL,
    depth_25 integer NOT NULL,
    short_quantity integer NOT NULL,
    new_quantity integer,
    gone_quantity integer,
    gone_long_quantity integer,
    PRIMARY KEY (snapshot_id, item_id)
);

CREATE INDEX ix_ah_item_stats_item ON ah_item_stats (item_id, snapshot_id);

-- Listings of the newest snapshot per house (replaced on every newer import); used to diff the next snapshot.
CREATE TABLE ah_current_listings (
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    house_id integer NOT NULL,
    auction_id bigint NOT NULL,
    item_id integer NOT NULL,
    quantity integer NOT NULL,
    unit_price bigint NOT NULL,
    time_left text NOT NULL CHECK (time_left IN ('SHORT', 'MEDIUM', 'LONG', 'VERY_LONG')),
    PRIMARY KEY (game_type, region, realm, house_id, auction_id)
);
