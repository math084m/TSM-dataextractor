DO $$
BEGIN
    IF to_regclass('public.ledger_item_events') IS NULL OR to_regclass('public.data_sources') IS NOT NULL THEN
        RAISE EXCEPTION 'Cost lots must be stored in the private ledger database';
    END IF;
END $$;

-- Manually entered purchases TSM never recorded. Account-wide per exact TSM item string.
CREATE TABLE cost_lots (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    item_string text NOT NULL CHECK (item_string ~ '^[ip]:[0-9]{1,10}(:[-0-9:]*)?$' AND length(item_string) <= 100),
    quantity integer NOT NULL CHECK (quantity BETWEEN 1 AND 1000000),
    unit_price bigint NOT NULL CHECK (unit_price BETWEEN 0 AND 100000000000),
    acquired_on date,
    note text CHECK (length(note) <= 200),
    created_at timestamptz NOT NULL DEFAULT now()
);

CREATE INDEX ix_cost_lots_item ON cost_lots (game_type, region, realm, item_string);
