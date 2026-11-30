START TRANSACTION;

ALTER TABLE kitchen.kitchen_tickets ADD release_at_utc timestamp with time zone;

CREATE INDEX ix_kitchen_tickets_release_at_utc ON kitchen.kitchen_tickets (release_at_utc) WHERE release_at_utc IS NOT NULL;

INSERT INTO kitchen.__ef_migrations_history (migration_id, product_version)
VALUES ('20261130124508_KitchenPickupReleaseGate', '8.0.31');

COMMIT;

