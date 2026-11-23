-- Existing role only. No ownership, password, PUBLIC REVOKE or DELETE/TRUNCATE.
BEGIN;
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
DO $grant_guard$ BEGIN
 IF NOT EXISTS(SELECT 1 FROM pg_roles WHERE rolname='ordering_svc') OR to_regclass('ordering.order_baskets') IS NULL
 THEN RAISE EXCEPTION 'Existing service role and expanded tables required'; END IF;
END $grant_guard$;
GRANT USAGE ON SCHEMA ordering TO ordering_svc;
GRANT SELECT,INSERT ON ordering.order_baskets,ordering.order_basket_items,ordering.association_rules TO ordering_svc;
GRANT UPDATE(antecedent_names,consequent_names,support,confidence,lift,transaction_count,mined_at_utc,voucher_created,updated_at_utc,updated_by) ON ordering.association_rules TO ordering_svc;
COMMIT;
