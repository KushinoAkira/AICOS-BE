START TRANSACTION;

ALTER TABLE ordering.orders ADD idempotency_fingerprint character varying(64);

INSERT INTO ordering.__ef_migrations_history (migration_id, product_version)
VALUES ('20261130124235_OrderingPickupIdempotencyFingerprint', '8.0.31');

COMMIT;

