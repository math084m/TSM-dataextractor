-- When the whitelist is enabled, nothing (prices or names) is stored for items not in item_whitelist.
COMMENT ON TABLE item_whitelist IS
    'Hand-maintained item ids. When TSM_USE_WHITELIST is true, only these items get prices and names stored.';
