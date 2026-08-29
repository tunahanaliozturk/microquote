-- Runs on first boot of the compose Postgres, after schema.sql.
-- Two hundred thousand rows is the catalog size every number in the README is measured against.
SELECT seed_catalog(200000);
