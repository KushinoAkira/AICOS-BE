import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import path from 'node:path';

// sql() verifies this run's container label, network, tmpfs and cluster before every call.
export async function validateCrudPrerequisite(c) {
 const {sql,docker,pg,baselines,root,report}=c,db='aicos_ordering',schema='ordering';
 const folder=path.join(root,'docs/proposals/crud-prerequisites');
 const read=name=>fs.readFile(path.join(folder,name),'utf8');
 for(const line of (await read('SHA256SUMS.txt')).trim().split(/\r?\n/)){
  const [hash,name]=line.split('  ');
  assert.equal(crypto.createHash('sha256').update(await fs.readFile(path.join(folder,name))).digest('hex'),hash);
 }
 const generated=(await fs.readFile(path.join(baselines,'ordering.apriori.sql'),'utf8')).replace(/\r\n/g,'\n').trim().replace(/^\uFEFF/,'');
 const proposal=(await read('01_expand.PROPOSAL.sql')).replace(/\r\n/g,'\n');
 assert.ok(proposal.includes(generated),'Reviewed prerequisite must include the unchanged EF-generated migration');
 await sql('postgres','CREATE DATABASE '+db+'; REVOKE CONNECT ON DATABASE '+db+' FROM PUBLIC; GRANT CONNECT ON DATABASE '+db+' TO ordering_svc;');
 await sql(db,await fs.readFile(path.join(baselines,'ordering.apriori.baseline.sql'),'utf8'));
 await sql(db,await read('00_preflight.READ_ONLY.sql'));
 await sql(c.databases.ordering,await read('00_preflight.READ_ONLY.sql'),{deny:true});
 await sql(db,"SET aicos.expected_cluster='wrong'; "+await read('01_expand.PROPOSAL.sql'),{deny:true});
 await docker(['exec',pg,'pg_dump','-U','bill_stack_admin','-Fc','-d',db,'-f','/tmp/crud-prerequisite-before.dump']);
 const clone='aicos_billstack_restore_crud_before';
 await sql('postgres','CREATE DATABASE '+clone+';');
 await docker(['exec',pg,'pg_restore','-U','bill_stack_admin','-d',clone,'/tmp/crud-prerequisite-before.dump']);
 assert.equal(await sql(clone,"SELECT count(*) FROM ordering.__ef_migrations_history;"),await sql(db,"SELECT count(*) FROM ordering.__ef_migrations_history;"));
 await sql(db,await read('01_expand.PROPOSAL.sql'));
 await sql(db,await read('01_expand.PROPOSAL.sql'));
 await sql(db,await read('02_grants.PROPOSAL.sql'));
 await sql(db,await read('03_verify.READ_ONLY.sql'));
 assert.equal(await sql(db,"SELECT count(*) FROM information_schema.columns WHERE table_schema='ordering' AND table_name IN ('association_rules','order_baskets','order_basket_items');"),'34');
 report('Exact Apriori prerequisite SQL: checksum/EF-body provenance, wrong database/cluster denial, repeat, 34-column schema and backup restore PASS');
 for(const table of ['association_rules','order_baskets','order_basket_items']){
  for(const privilege of ['SELECT','INSERT'])assert.equal(await sql(db,"SELECT has_table_privilege('ordering_svc','ordering."+table+"','"+privilege+"');"),'t');
  for(const privilege of ['DELETE','TRUNCATE'])assert.equal(await sql(db,"SELECT has_table_privilege('ordering_svc','ordering."+table+"','"+privilege+"');"),'f');
  await sql(db,'DELETE FROM ordering.'+table+' WHERE false;',{schema,user:'ordering_svc',deny:true});
 }
 await sql(db,'UPDATE ordering.association_rules SET lift=lift WHERE false;',{schema,user:'ordering_svc'});
 await sql(db,'UPDATE ordering.association_rules SET tenant_id=tenant_id WHERE false;',{schema,user:'ordering_svc',deny:true});
 await sql(db,'UPDATE ordering.order_baskets SET total_amount=total_amount WHERE false;',{schema,user:'ordering_svc',deny:true});
 await sql(db,await read('90_rollback_EMPTY_ONLY.PROPOSAL.sql'),{deny:true});
 await sql(db,"SET aicos.crud_apriori_rollback_approved='true'; "+await read('90_rollback_EMPTY_ONLY.PROPOSAL.sql'));
 assert.equal(await sql(db,"SELECT to_regclass('ordering.order_baskets') IS NULL;"),'t');
 await sql(db,await read('01_expand.PROPOSAL.sql'));await sql(db,await read('02_grants.PROPOSAL.sql'));await sql(db,await read('03_verify.READ_ONLY.sql'));
 const insert=amount=>"INSERT INTO ordering.order_baskets(id,tenant_id,branch_id,paid_at_utc,total_amount,created_at_utc) VALUES ('"+crypto.randomUUID()+"','"+crypto.randomUUID()+"','"+crypto.randomUUID()+"',now(),"+amount+",now());";
 await sql(db,insert(-1),{schema,user:'ordering_svc',deny:true});
 await sql(db,insert(35000),{schema,user:'ordering_svc'});
 await sql(db,"SET aicos.crud_apriori_rollback_approved='true'; "+await read('90_rollback_EMPTY_ONLY.PROPOSAL.sql'),{deny:true});
 assert.equal(await sql(db,'SELECT count(*) FROM ordering.order_baskets;'),'1');
 const restored='aicos_billstack_restore_crud_used';
 await docker(['exec',pg,'pg_dump','-U','bill_stack_admin','-Fc','-d',db,'-f','/tmp/crud-prerequisite-used.dump']);
 await sql('postgres','CREATE DATABASE '+restored+';');
 await docker(['exec',pg,'pg_restore','-U','bill_stack_admin','-d',restored,'/tmp/crud-prerequisite-used.dump']);
 assert.equal(await sql(restored,'SELECT count(*) FROM ordering.order_baskets;'),'1');
 report('Prerequisite least privilege, input CHECK, separately gated empty rollback/reapply, nonempty rollback refusal and data restore PASS');
}
