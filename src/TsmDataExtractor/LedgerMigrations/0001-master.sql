-- Private ledger database: TSM accounting (ledger) data exported from TradeSkillMaster.lua SavedVariables.
-- Kept apart from the shareable price database. Prices are read from it through postgres_fdw (schema "prices");
-- the tool points server price_db at the price database on every ledger import.
-- game_type/region/realm identify the price data source a ledger row belongs to;
-- tsm_realm is the realm key TSM uses in-game (e.g. 'Normal').
-- occurrence numbers identical rows (1, 2, ...) so legitimately repeated entries are kept and re-imports are idempotent.

CREATE EXTENSION IF NOT EXISTS postgres_fdw;
CREATE SERVER price_db FOREIGN DATA WRAPPER postgres_fdw;
CREATE SCHEMA prices;

CREATE FOREIGN TABLE prices.entities (
    game_type text,
    entity_type text,
    entity_id integer,
    name text
) SERVER price_db OPTIONS (schema_name 'public', table_name 'entities');

CREATE FOREIGN TABLE prices.latest_auction_prices (
    game_type text,
    region text,
    realm text,
    scope text,
    entity_type text,
    entity_id integer,
    name text,
    market_value bigint,
    min_buyout bigint,
    recent bigint,
    historical bigint,
    updated_at timestamptz
) SERVER price_db OPTIONS (schema_name 'public', table_name 'latest_auction_prices');

CREATE FOREIGN TABLE prices.auction_prices_by_day (
    game_type text,
    region text,
    realm text,
    scope text,
    entity_type text,
    entity_id integer,
    name text,
    day date,
    samples integer,
    market_value_avg bigint,
    market_value_min bigint,
    market_value_max bigint,
    min_buyout_min bigint,
    recent_avg bigint,
    historical_avg bigint
) SERVER price_db OPTIONS (schema_name 'public', table_name 'auction_prices_by_day');

-- Sales, buys, cancelled and expired auctions. price is copper per item (NULL for cancelled/expired).
CREATE TABLE ledger_item_events (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    kind text NOT NULL CHECK (kind IN ('sale', 'buy', 'cancelled', 'expired')),
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    tsm_realm text NOT NULL,
    item_string text NOT NULL,
    entity_type text CHECK (entity_type IN ('item', 'pet')),
    entity_id integer,
    stack_size integer,
    quantity integer NOT NULL,
    price bigint,
    other_player text,
    player text NOT NULL,
    occurred_at timestamptz NOT NULL,
    source text,
    occurrence integer NOT NULL,
    imported_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_ledger_item_events UNIQUE NULLS NOT DISTINCT (
        kind, game_type, region, realm, tsm_realm, item_string, stack_size, quantity, price,
        other_player, player, occurred_at, source, occurrence)
);

CREATE INDEX ix_ledger_item_events_entity ON ledger_item_events (entity_id, occurred_at);

-- Gold income and expenses that are not item trades (e.g. mail, repairs, postage). amount is copper.
CREATE TABLE ledger_money_events (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    kind text NOT NULL CHECK (kind IN ('income', 'expense')),
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    tsm_realm text NOT NULL,
    type text NOT NULL,
    amount bigint NOT NULL,
    other_player text,
    player text NOT NULL,
    occurred_at timestamptz NOT NULL,
    occurrence integer NOT NULL,
    imported_at timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT uq_ledger_money_events UNIQUE NULLS NOT DISTINCT (
        kind, game_type, region, realm, tsm_realm, type, amount, other_player, player, occurred_at, occurrence)
);

CREATE VIEW ledger_item_events_named AS
SELECT l.*, e.name
FROM ledger_item_events l
LEFT JOIN prices.entities e
       ON e.game_type = l.game_type AND e.entity_type = l.entity_type AND e.entity_id = l.entity_id;

-- Per-item trading totals plus the latest realm price. net_quantity (bought - sold) is only an
-- estimate of holdings: looted, crafted, mailed or vendored items are not in the ledger.
CREATE VIEW ledger_item_summary AS
WITH totals AS (
    SELECT game_type, region, realm, entity_type, entity_id,
           sum(quantity) FILTER (WHERE kind = 'buy') AS bought_quantity,
           sum(price * quantity) FILTER (WHERE kind = 'buy')::bigint AS bought_copper,
           sum(quantity) FILTER (WHERE kind = 'sale') AS sold_quantity,
           sum(price * quantity) FILTER (WHERE kind = 'sale')::bigint AS sold_copper,
           sum(quantity) FILTER (WHERE kind = 'expired') AS expired_quantity,
           sum(quantity) FILTER (WHERE kind = 'cancelled') AS cancelled_quantity,
           max(occurred_at) FILTER (WHERE kind = 'buy') AS last_buy_at,
           max(occurred_at) FILTER (WHERE kind = 'sale') AS last_sale_at
    FROM ledger_item_events
    WHERE entity_id IS NOT NULL
    GROUP BY game_type, region, realm, entity_type, entity_id
)
SELECT t.game_type, t.region, t.realm, t.entity_type, t.entity_id, e.name,
       coalesce(t.bought_quantity, 0) AS bought_quantity,
       coalesce(t.bought_copper, 0) AS bought_copper,
       round(t.bought_copper::numeric / NULLIF(t.bought_quantity, 0))::bigint AS avg_buy_price,
       coalesce(t.sold_quantity, 0) AS sold_quantity,
       coalesce(t.sold_copper, 0) AS sold_copper,
       round(t.sold_copper::numeric / NULLIF(t.sold_quantity, 0))::bigint AS avg_sale_price,
       coalesce(t.expired_quantity, 0) AS expired_quantity,
       coalesce(t.cancelled_quantity, 0) AS cancelled_quantity,
       coalesce(t.bought_quantity, 0) - coalesce(t.sold_quantity, 0) AS net_quantity,
       coalesce(t.sold_copper, 0) - coalesce(t.bought_copper, 0) AS net_copper,
       t.last_buy_at, t.last_sale_at,
       p.market_value, p.min_buyout, p.updated_at AS price_updated_at
FROM totals t
LEFT JOIN prices.entities e
       ON e.game_type = t.game_type AND e.entity_type = t.entity_type AND e.entity_id = t.entity_id
LEFT JOIN prices.latest_auction_prices p
       ON p.game_type = t.game_type AND p.region = t.region AND p.realm = t.realm AND p.scope = 'realm'
      AND p.entity_type = t.entity_type AND p.entity_id = t.entity_id;
