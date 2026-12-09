-- Hour-of-week price profile per item. Snapshots are folded in when they are rolled up, so timing
-- patterns keep learning from all history while full snapshot detail stays bounded by retention.
-- bucket = (ISO weekday - 1) * 12 + UTC hour / 2: 84 two-hour buckets, Monday 00:00 UTC = 0.
-- log_ratio = ln(min_buyout / market_value): how cheap the lowest listing was vs. the trailing market value.
CREATE TABLE auction_price_profile (
    data_source_id integer NOT NULL REFERENCES data_sources (id) ON DELETE CASCADE,
    entity_id integer NOT NULL,
    bucket smallint NOT NULL CHECK (bucket BETWEEN 0 AND 83),
    samples integer NOT NULL,
    listed integer NOT NULL,
    log_ratio_sum double precision NOT NULL,
    log_ratio_sq_sum double precision NOT NULL,
    PRIMARY KEY (data_source_id, entity_id, bucket)
);

COMMENT ON TABLE auction_price_profile IS
    'Rolled-up snapshots by hour of week (UTC). samples = snapshots seen; listed = snapshots with a buyout and market value; '
    'log_ratio sums cover listed snapshots only.';

-- Profile over all history: rolled-up buckets plus snapshots still held in full detail.
CREATE VIEW auction_price_profile_stats AS
WITH detail AS (
    SELECT s.data_source_id, p.entity_id,
           ((extract(isodow FROM s.updated_at AT TIME ZONE 'UTC') - 1) * 12
            + extract(hour FROM s.updated_at AT TIME ZONE 'UTC')::integer / 2)::smallint AS bucket,
           CASE WHEN p.min_buyout > 0 AND p.market_value > 0
                THEN ln(p.min_buyout::double precision / p.market_value) END AS log_ratio
    FROM snapshots s
    JOIN data_sources ds ON ds.id = s.data_source_id
    JOIN auction_prices p ON p.snapshot_id = s.id
    WHERE ds.scope <> 'region'
), buckets AS (
    SELECT data_source_id, entity_id, bucket, samples, listed, log_ratio_sum, log_ratio_sq_sum
    FROM auction_price_profile
    UNION ALL
    SELECT data_source_id, entity_id, bucket, count(*)::integer, count(log_ratio)::integer,
           coalesce(sum(log_ratio), 0), coalesce(sum(log_ratio * log_ratio), 0)
    FROM detail
    GROUP BY data_source_id, entity_id, bucket
), merged AS (
    SELECT data_source_id, entity_id, bucket,
           sum(samples)::integer AS samples, sum(listed)::integer AS listed,
           sum(log_ratio_sum) AS log_ratio_sum, sum(log_ratio_sq_sum) AS log_ratio_sq_sum
    FROM buckets
    GROUP BY data_source_id, entity_id, bucket
)
SELECT ds.game_type, ds.region, ds.realm, ds.scope, ds.entity_type,
       m.entity_id, m.bucket, m.samples, m.listed,
       m.listed::double precision / NULLIF(m.samples, 0) AS listed_share,
       exp(m.log_ratio_sum / NULLIF(m.listed, 0)) AS buyout_to_market,
       CASE WHEN m.listed > 1 THEN sqrt(greatest(
           (m.log_ratio_sq_sum - m.log_ratio_sum * m.log_ratio_sum / m.listed) / (m.listed - 1), 0)) END AS log_ratio_stddev
FROM merged m
JOIN data_sources ds ON ds.id = m.data_source_id;
