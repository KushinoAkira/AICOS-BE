-- Destructive rollback ONLY after separate approval, no writers and no rows. Never automatic.
BEGIN;
DO $rollback$ BEGIN
 IF current_database()<>'aicos_ordering'
 OR current_setting('aicos.expected_cluster',true) IS DISTINCT FROM (SELECT system_identifier::text FROM pg_control_system())
 THEN RAISE EXCEPTION 'Wrong or unverified Ordering database/cluster'; END IF;
 IF current_setting('aicos.crud_apriori_rollback_approved',true) IS DISTINCT FROM 'true'
 THEN RAISE EXCEPTION 'Separate empty-only rollback approval required'; END IF;
 IF NOT EXISTS(SELECT 1 FROM ordering.__ef_migrations_history WHERE migration_id='20261113093202_OrderBasketsAssociationRules')
 THEN RAISE EXCEPTION 'Expected migration not applied; inspect target'; END IF;
 LOCK TABLE ordering.order_basket_items,ordering.order_baskets,ordering.association_rules IN ACCESS EXCLUSIVE MODE;
 IF EXISTS(SELECT 1 FROM ordering.order_baskets) OR EXISTS(SELECT 1 FROM ordering.order_basket_items) OR EXISTS(SELECT 1 FROM ordering.association_rules)
 THEN RAISE EXCEPTION 'Nonempty data: preserve schema/history and use a forward fix'; END IF;
 DROP TABLE ordering.order_basket_items;
 DROP TABLE ordering.association_rules;
 DROP TABLE ordering.order_baskets;
 DELETE FROM ordering.__ef_migrations_history WHERE migration_id='20261113093202_OrderBasketsAssociationRules';
END $rollback$;
COMMIT;
