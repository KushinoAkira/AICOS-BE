BEGIN READ ONLY;
DO $guard$
DECLARE applied boolean; present integer;
BEGIN
 IF current_database()<>'aicos_ordering'
 OR current_setting('aicos.expected_cluster',true) IS DISTINCT FROM (SELECT system_identifier::text FROM pg_control_system())
 THEN RAISE EXCEPTION 'Wrong or unverified Ordering database/cluster'; END IF;
 IF to_regclass('ordering.__ef_migrations_history') IS NULL OR to_regclass('ordering.orders') IS NULL
 OR to_regclass('ordering.table_sessions') IS NULL THEN RAISE EXCEPTION 'Ordering baseline absent'; END IF;
 IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE migration_id='20261106183340_OrderingCupFulfillmentFoundation')
 THEN RAISE EXCEPTION 'Required reviewed Ordering foundation absent'; END IF;
 SELECT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE migration_id='20261113093202_OrderBasketsAssociationRules') INTO applied;
 SELECT count(*) INTO present FROM information_schema.tables WHERE table_schema='ordering'
 AND table_name IN ('association_rules','order_baskets','order_basket_items');
 IF (applied AND present<>3) OR (NOT applied AND present<>0)
 THEN RAISE EXCEPTION 'Apriori schema/history mismatch; stop without recreating'; END IF;
 IF applied THEN IF EXISTS (
 WITH expected(table_name,column_name,data_type,is_nullable) AS (VALUES
('association_rules','id','uuid',false),
('association_rules','tenant_id','uuid',false),
('association_rules','branch_id','uuid',true),
('association_rules','pair_key','charactervarying(80)',false),
('association_rules','antecedent_product_ids','charactervarying(500)',false),
('association_rules','consequent_product_ids','charactervarying(500)',false),
('association_rules','antecedent_names','charactervarying(500)',false),
('association_rules','consequent_names','charactervarying(500)',false),
('association_rules','support','doubleprecision',false),
('association_rules','confidence','doubleprecision',false),
('association_rules','lift','doubleprecision',false),
('association_rules','transaction_count','integer',false),
('association_rules','mined_at_utc','timestampwithtimezone',false),
('association_rules','voucher_created','boolean',false),
('association_rules','created_at_utc','timestampwithtimezone',false),
('association_rules','created_by','uuid',true),
('association_rules','updated_at_utc','timestampwithtimezone',true),
('association_rules','updated_by','uuid',true),
('order_baskets','id','uuid',false),
('order_baskets','tenant_id','uuid',false),
('order_baskets','branch_id','uuid',false),
('order_baskets','customer_id','uuid',true),
('order_baskets','paid_at_utc','timestampwithtimezone',false),
('order_baskets','total_amount','numeric(18,0)',false),
('order_baskets','created_at_utc','timestampwithtimezone',false),
('order_baskets','created_by','uuid',true),
('order_baskets','updated_at_utc','timestampwithtimezone',true),
('order_baskets','updated_by','uuid',true),
('order_basket_items','id','uuid',false),
('order_basket_items','basket_id','uuid',false),
('order_basket_items','product_id','uuid',false),
('order_basket_items','product_name','charactervarying(200)',false),
('order_basket_items','quantity','integer',false),
('order_basket_items','line_amount','numeric(18,0)',false)),
 actual AS (
 SELECT c.relname::text,a.attname::text,replace(format_type(a.atttypid,a.atttypmod),' ',''),NOT a.attnotnull
 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_attribute a ON a.attrelid=c.oid
 WHERE n.nspname='ordering' AND c.relname IN ('association_rules','order_baskets','order_basket_items')
 AND c.relkind='r' AND a.attnum>0 AND NOT a.attisdropped)
 SELECT 1 FROM ((SELECT * FROM expected EXCEPT SELECT * FROM actual)
 UNION ALL (SELECT * FROM actual EXCEPT SELECT * FROM expected)) mismatch
) THEN RAISE EXCEPTION 'Existing Apriori columns/types/nullability differ; stop, do not recreate'; END IF; END IF;
END $guard$;
DO $verify$ BEGIN
 IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE migration_id='20261113093202_OrderBasketsAssociationRules')
 THEN RAISE EXCEPTION 'Apriori expansion not applied'; END IF;
 IF (SELECT count(*) FROM pg_constraint c JOIN pg_class t ON t.oid=c.conrelid JOIN pg_namespace n ON n.oid=t.relnamespace
 WHERE n.nspname='ordering' AND t.relname IN ('association_rules','order_baskets','order_basket_items')
 AND c.conname IN ('pk_association_rules','pk_order_baskets','pk_order_basket_items','ck_order_baskets_total','ck_order_basket_items_qty','fk_order_basket_items_order_baskets_basket_id') AND c.convalidated)<>6
 THEN RAISE EXCEPTION 'Apriori PK/FK/CHECK set differs'; END IF;
 IF (SELECT count(*) FROM pg_index i JOIN pg_class t ON t.oid=i.indrelid JOIN pg_namespace n ON n.oid=t.relnamespace
 WHERE n.nspname='ordering' AND t.relname IN ('association_rules','order_baskets','order_basket_items') AND i.indisvalid)<>9
 THEN RAISE EXCEPTION 'Apriori index set differs'; END IF;
 IF EXISTS(SELECT 1 FROM pg_roles WHERE rolname='ordering_svc' AND (rolsuper OR rolcreaterole OR rolcreatedb OR rolbypassrls))
 THEN RAISE EXCEPTION 'Service role has administrative capabilities'; END IF;
 IF EXISTS(SELECT 1 FROM pg_tables WHERE schemaname='ordering' AND tablename IN ('association_rules','order_baskets','order_basket_items') AND tableowner='ordering_svc')
 THEN RAISE EXCEPTION 'Service must not own the new tables'; END IF;
END $verify$;
SELECT table_name,column_name,data_type,is_nullable FROM information_schema.columns WHERE table_schema='ordering'
AND table_name IN ('association_rules','order_baskets','order_basket_items') ORDER BY table_name,ordinal_position;
SELECT tablename,indexname,indexdef FROM pg_indexes WHERE schemaname='ordering' AND tablename IN ('association_rules','order_baskets','order_basket_items');
SELECT t.relname,c.conname,pg_get_constraintdef(c.oid) FROM pg_constraint c JOIN pg_class t ON t.oid=c.conrelid JOIN pg_namespace n ON n.oid=t.relnamespace
WHERE n.nspname='ordering' AND t.relname IN ('association_rules','order_baskets','order_basket_items');
SELECT t,has_table_privilege('ordering_svc','ordering.'||t,'SELECT') can_read,
has_table_privilege('ordering_svc','ordering.'||t,'INSERT') can_insert,
has_table_privilege('ordering_svc','ordering.'||t,'DELETE') can_delete,
has_table_privilege('ordering_svc','ordering.'||t,'TRUNCATE') can_truncate
FROM unnest(ARRAY['association_rules','order_baskets','order_basket_items']) AS t;
COMMIT;
