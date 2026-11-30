START TRANSACTION;

ALTER TABLE payment.session_bill_attempts ADD bank_qr_payload character varying(512);

ALTER TABLE payment.payments ADD bank_qr_payload character varying(512);

INSERT INTO payment.__ef_migrations_history (migration_id, product_version)
VALUES ('20261124161452_PaymentsBankQrSnapshot', '8.0.31');

COMMIT;

