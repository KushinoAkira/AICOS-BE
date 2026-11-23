-- Additive prerequisite only, NOT approved for an operational database.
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
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE TABLE ordering.association_rules (
        id uuid NOT NULL,
        tenant_id uuid NOT NULL,
        branch_id uuid,
        pair_key character varying(80) NOT NULL,
        antecedent_product_ids character varying(500) NOT NULL,
        consequent_product_ids character varying(500) NOT NULL,
        antecedent_names character varying(500) NOT NULL,
        consequent_names character varying(500) NOT NULL,
        support double precision NOT NULL,
        confidence double precision NOT NULL,
        lift double precision NOT NULL,
        transaction_count integer NOT NULL,
        mined_at_utc timestamp with time zone NOT NULL,
        voucher_created boolean NOT NULL,
        created_at_utc timestamp with time zone NOT NULL,
        created_by uuid,
        updated_at_utc timestamp with time zone,
        updated_by uuid,
        CONSTRAINT pk_association_rules PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE TABLE ordering.order_baskets (
        id uuid NOT NULL,
        tenant_id uuid NOT NULL,
        branch_id uuid NOT NULL,
        customer_id uuid,
        paid_at_utc timestamp with time zone NOT NULL,
        total_amount numeric(18,0) NOT NULL,
        created_at_utc timestamp with time zone NOT NULL,
        created_by uuid,
        updated_at_utc timestamp with time zone,
        updated_by uuid,
        CONSTRAINT pk_order_baskets PRIMARY KEY (id),
        CONSTRAINT ck_order_baskets_total CHECK (total_amount >= 0)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE TABLE ordering.order_basket_items (
        id uuid NOT NULL,
        basket_id uuid NOT NULL,
        product_id uuid NOT NULL,
        product_name character varying(200) NOT NULL,
        quantity integer NOT NULL,
        line_amount numeric(18,0) NOT NULL,
        CONSTRAINT pk_order_basket_items PRIMARY KEY (id),
        CONSTRAINT ck_order_basket_items_qty CHECK (quantity > 0 AND line_amount >= 0),
        CONSTRAINT fk_order_basket_items_order_baskets_basket_id FOREIGN KEY (basket_id) REFERENCES ordering.order_baskets (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE UNIQUE INDEX ix_association_rules_tenant_id_branch_id_pair_key ON ordering.association_rules (tenant_id, branch_id, pair_key);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE INDEX ix_association_rules_tenant_id_mined_at_utc ON ordering.association_rules (tenant_id, mined_at_utc);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE INDEX ix_order_basket_items_basket_id ON ordering.order_basket_items (basket_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE INDEX ix_order_basket_items_basket_id_product_id ON ordering.order_basket_items (basket_id, product_id);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE INDEX ix_order_baskets_tenant_id_branch_id_paid_at_utc ON ordering.order_baskets (tenant_id, branch_id, paid_at_utc);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    CREATE INDEX ix_order_baskets_tenant_id_paid_at_utc ON ordering.order_baskets (tenant_id, paid_at_utc);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE "migration_id" = '20261113093202_OrderBasketsAssociationRules') THEN
    INSERT INTO ordering.__ef_migrations_history (migration_id, product_version)
    VALUES ('20261113093202_OrderBasketsAssociationRules', '8.0.31');
    END IF;
END $EF$;


COMMIT;
