DO $$
BEGIN
    IF to_regclass('public.ledger_item_events') IS NULL OR to_regclass('public.data_sources') IS NOT NULL THEN
        RAISE EXCEPTION 'Character gold must be stored in the private ledger database';
    END IF;
END $$;

-- Current gold per character (latest TSM save only, like inventory_locations).
CREATE TABLE character_money (
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    character_name text NOT NULL,
    saved_at timestamptz NOT NULL,
    copper bigint NOT NULL CHECK (copper >= 0),
    PRIMARY KEY (game_type, region, realm, character_name)
);
