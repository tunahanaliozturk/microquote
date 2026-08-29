-- The catalog, and a function that fills it.
--
-- The seed is a function rather than a fixed script so that the load demo, the benchmarks and the test
-- suite all populate their databases from one definition. A test that seeds a thousand rows and a
-- benchmark that seeds two hundred thousand are then measuring the same data at different scales, which
-- is what makes a number from one comparable with a number from the other.

CREATE TABLE IF NOT EXISTS catalog_sku
(
    sku                    varchar(64) PRIMARY KEY,
    display_name           varchar(256) NOT NULL,
    unit_price_cents       integer      NOT NULL CHECK (unit_price_cents > 0),
    currency               char(3)      NOT NULL,

    -- An aggregate for reporting. The hot path never reads it: a quote is answered from the per-region
    -- figure, and conflating the two is how an API ends up promising stock it does not have in the region
    -- the customer is in.
    available_units        integer      NOT NULL,

    region_availability    jsonb        NOT NULL,
    tax_rate_bp            integer      NOT NULL CHECK (tax_rate_bp >= 0),
    tier_discount_schedule jsonb        NOT NULL,
    updated_at             timestamptz  NOT NULL DEFAULT now()
);

-- Fills the catalog deterministically.
--
-- No random(). Every value is a function of the row number, so two databases seeded with the same count
-- hold byte-identical data, and a benchmark re-run months later compares against the same catalog rather
-- than a differently-shaped one.
CREATE OR REPLACE FUNCTION seed_catalog(row_count integer) RETURNS integer AS
$$
INSERT INTO catalog_sku (sku,
                         display_name,
                         unit_price_cents,
                         currency,
                         available_units,
                         region_availability,
                         tax_rate_bp,
                         tier_discount_schedule)
SELECT 'SKU-' || lpad(i::text, 7, '0'),
       'Product ' || i,

       -- Spread across roughly 1.00 to 5000.00 so the arithmetic exercises a realistic range of
       -- magnitudes rather than one convenient number.
       100 + ((i * 37) % 499901),
       'USD',
       (i * 13) % 20000,

       -- One region is deliberately empty on every third row, so the "in stock everywhere except here"
       -- case is present in the data instead of only in a hand-written test.
       jsonb_build_object(
               'US', (i * 7) % 5000,
               'EU', (i * 11) % 3000,
               'APAC', CASE WHEN i % 3 = 0 THEN 0 ELSE (i * 5) % 1500 END
       ),

       -- 0% to 25%, in basis points.
       CASE i % 4
           WHEN 0 THEN 0
           WHEN 1 THEN 725
           WHEN 2 THEN 1900
           ELSE 2500
           END,

       -- Three shapes of discount schedule, including one product family with no discounts at all.
       CASE i % 3
           WHEN 0 THEN '[]'::jsonb
           WHEN 1 THEN '[{"minQty": 10, "discountBp": 500}, {"minQty": 100, "discountBp": 1200}]'::jsonb
           ELSE '[{"minQty": 25, "discountBp": 300}, {"minQty": 250, "discountBp": 800}, {"minQty": 1000, "discountBp": 1500}]'::jsonb
           END
FROM generate_series(1, row_count) AS i
ON CONFLICT (sku) DO NOTHING;

SELECT row_count;
$$ LANGUAGE sql;
