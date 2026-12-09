DO $$
BEGIN
    IF to_regclass('public.ledger_item_events') IS NULL OR to_regclass('public.data_sources') IS NOT NULL THEN
        RAISE EXCEPTION 'Soulbound flags must be stored in the private ledger database';
    END IF;
END $$;

-- Units of an item that became soulbound (e.g. an equipped BoE) and can no longer be sold. Account-wide per item string.
CREATE TABLE soulbound_items (
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    item_string text NOT NULL CHECK (item_string ~ '^[ip]:[0-9]{1,10}(:[-0-9:]*)?$' AND length(item_string) <= 100),
    bound_units integer NOT NULL CHECK (bound_units BETWEEN 1 AND 1000000),
    updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (game_type, region, realm, item_string)
);
