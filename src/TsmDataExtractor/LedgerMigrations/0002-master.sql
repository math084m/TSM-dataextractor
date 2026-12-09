DO $$
BEGIN
    IF to_regclass('public.ledger_item_events') IS NULL OR to_regclass('public.data_sources') IS NOT NULL THEN
        RAISE EXCEPTION 'Inventory snapshots must be stored in the private ledger database';
    END IF;
END $$;

CREATE TABLE inventory_locations (
    game_type text NOT NULL,
    region text NOT NULL,
    realm text NOT NULL,
    character_name text NOT NULL,
    location text NOT NULL CHECK (location IN ('bags', 'bank', 'mail', 'auctions')),
    saved_at timestamptz NOT NULL,
    items jsonb NOT NULL CHECK (jsonb_typeof(items) = 'object'),
    PRIMARY KEY (game_type, region, realm, character_name, location)
);

CREATE VIEW current_inventory AS
SELECT s.game_type, s.region, s.realm, s.character_name, s.location, s.saved_at, i.item_string,
       CASE split_part(i.item_string, ':', 1) WHEN 'i' THEN 'item' WHEN 'p' THEN 'pet' END AS entity_type,
       substring(i.item_string FROM '^[ip]:([0-9]{1,10})(:|$)')::bigint AS entity_id,
       i.quantity::integer AS quantity
FROM inventory_locations s
CROSS JOIN LATERAL jsonb_each_text(s.items) AS i(item_string, quantity)
WHERE i.quantity::integer > 0;
