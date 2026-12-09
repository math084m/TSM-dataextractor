-- Add the item whitelist used when TSM_USE_WHITELIST is enabled.

-- Maintained by hand. When the whitelist is enabled, only prices for these item ids are stored;
-- item names (entities) are still stored for every item so ids can be looked up by name.
CREATE TABLE item_whitelist (
    item_id integer PRIMARY KEY,
    note text,
    added_at timestamptz NOT NULL DEFAULT now()
);

-- Whether the snapshot was filtered by item_whitelist; row_count is the number of rows stored.
ALTER TABLE snapshots ADD COLUMN whitelist_applied boolean NOT NULL DEFAULT false;

CREATE VIEW item_whitelist_named AS
SELECT w.item_id, e.name, w.note, w.added_at
FROM item_whitelist w
LEFT JOIN entities e ON e.entity_type = 'item' AND e.entity_id = w.item_id;
