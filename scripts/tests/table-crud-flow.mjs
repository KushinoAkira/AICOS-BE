import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';

// Device acceptance fixture (`--crud --device-hold`): seeds labelled TEST sessions in the disposable stack, then holds it
// so a real phone can drive the CRUD screens. Never touches the operating Docker stack; no Flutter test is run here.
// Credentials go to a private file outside the repository and are never printed.
export async function runDeviceFixtureFlow(c) {
 const {request,open,add,barista,branch,report,until,base,staffPassword,tenantCode}=c;
 const key=prefix=>prefix+'-'+crypto.randomUUID();
 const admitted=async o=>until(async()=>{const rows=(await request('GET','/api/v1/kitchen/queue',barista,null,null,200)).data;return rows.find(t=>t.orderId===o.id);},'device fixture ticket admission');
 const seeded=[];
 const seed=async(code,purpose,{orders=2,accept=false}={})=>{
  const session=await open(code),made=[];
  for(let i=0;i<orders;i++)made.push(await add(session));
  for(const order of made)await admitted(order);
  if(accept){const ticket=await admitted(made[0]);await request('POST','/api/v1/kitchen/barista/tickets/'+ticket.id+'/accept',barista,{expectedStatus:'Pending',expectedRemakeCount:0},key('accept'),200);}
  seeded.push({table:code,purpose,orders:made.map(o=>o.orderCode)});
 };
 await seed('TEST-GIAM-GIA-1','Discount VND/%/remove, review after cart change');
 await seed('TEST-GIAM-GIA-2','Second discount session (spare)');
 await seed('TEST-HUY-DON-1','Cancel whole order before Bar: expected success');
 await seed('TEST-HUY-DON-2','Cancel with lost ACK / retry (toggle USB reverse during send)');
 await seed('TEST-SAU-BAR','Barista already accepted first order: cancel must be refused',{accept:true});
 report('Device fixture: 5 labelled TEST sessions seeded in the disposable stack (no operating data)');

 const dir=await fs.mkdtemp(path.join(os.tmpdir(),'aicos-device-test-'));
 const stop=path.join(dir,'STOP'),info=path.join(dir,'connection.json');
 const port=Number(new URL(base).port);
 await fs.writeFile(info,JSON.stringify({gatewayBase:base,hostPort:port,tenantCode,login:'cashier@billstack.invalid',password:staffPassword,branchName:'Test Branch',otherLogins:['barista@billstack.invalid (same password)','cashier2@billstack.invalid (same password)'],fixtures:seeded,stopFile:stop,holdMinutes:Number(process.env.AICOS_DEVICE_HOLD_MINUTES||90)},null,2));
 console.log('DEVICE-READY port='+port+' tenant='+tenantCode+' info='+info);
 console.log('DEVICE-HOLD create the STOP file in the same folder to tear down this disposable stack.');
 const deadline=Date.now()+Number(process.env.AICOS_DEVICE_HOLD_MINUTES||90)*60000;
 while(Date.now()<deadline){
  if(await fs.access(stop).then(()=>true,()=>false)){console.log('DEVICE-STOP requested');break;}
  await new Promise(r=>setTimeout(r,2000));
 }
 await fs.rm(info,{force:true});
 report('Device hold finished; disposable stack will be removed by the runner cleanup');
}

// Only called by the labelled, cluster-guarded disposable stack runner.
export async function runTableCrudFlow(c) {
 const {request,open,add,bill,cashier,cashier2,barista,branch,report,until,sql,databases,docker,serviceIds,redis,run,base,staffPassword}=c;
 const key=prefix=>prefix+'-'+crypto.randomUUID();
 const discountPath=s=>'/api/v1/orders/qr/sessions/'+s.session+'/manual-discount';
 const cancelPath=o=>'/api/v1/orders/'+o.id+'/cancellation';
 const quote=async s=>(await request('GET',discountPath(s),cashier,null,null,200)).data;
 const save=async(s,v,value,who=cashier,k=key('discount'))=>request('PUT',discountPath(s),who,{expectedFingerprint:v.fingerprint,expectedRevision:v.revision,mode:'AMOUNT',value,reason:'Khach than thiet - isolated test'},k);
 const pending=async(o,who=cashier)=>(await request('GET',cancelPath(o),who,null,null,200)).data;
 const admitted=async o=>until(async()=>{const rows=(await request('GET','/api/v1/kitchen/queue',barista,null,null,200)).data;return rows.find(t=>t.orderId===o.id);},'CRUD ticket admission');
 const cancel=async(o,v,who=cashier,k=key('cancel'))=>request('POST',cancelPath(o),who,{expectedSessionId:v.sessionId,expectedFingerprint:v.fingerprint,reason:'Khach doi y - isolated test'},k);
 const completed=async o=>until(async()=>{const v=await pending(o);return v.operation?.state==='COMPLETED'&&v;},'durable cancellation completion',90);
 const collect=(b,k=key('cash'))=>request('POST','/api/v1/payments/bills/'+b.id+'/payments/cash',cashier,{sessionId:b.sessionId,fingerprint:b.fingerprint,amountTendered:200000,confirmReceived:true},k);

 const mobile=await open('CRUD-MOBILE'),first=await add(mobile),remaining=await add(mobile);
 await admitted(first);await admitted(remaining);
 await request('GET',discountPath(mobile),null,null,null,401);
 await request('GET',cancelPath(first),'invalid-jwt',null,null,401);
 await request('GET',discountPath(mobile),barista,null,null,403);
 await request('GET',cancelPath(first),barista,null,null,403);
 const eligibility=await pending(first);assert.equal(eligibility.canRequest,true,eligibility.reasonCode);
 report('Real Identity JWT and Barista RBAC protect both CRUD APIs through Gateway');
 const result=await run('cmd.exe',['/d','/s','/c','C:/src/flutter/bin/flutter.bat test test/table_crud_live_stack_test.dart --dart-define=AICOS_MAIN_API=false --reporter expanded'],{
  cwd:c.mobileRoot,env:{AICOS_CRUD_STACK_URL:base,AICOS_CRUD_STACK_LOGIN:'cashier@billstack.invalid',AICOS_CRUD_STACK_PASSWORD:staffPassword,AICOS_CRUD_STACK_BRANCH:branch.id,AICOS_CRUD_STACK_SESSION:mobile.session,AICOS_CRUD_STACK_ORDER:first.id}
 });
 assert.match(result.out,/All tests passed/);
 assert.equal(await sql(databases.ordering,"SELECT count(*) FROM ordering.session_discount_events WHERE session_id='"+mobile.session+"';"),'1');
 assert.equal(await sql(databases.ordering,"SELECT count(*) FROM ordering.order_cancellation_operations WHERE order_id='"+first.id+"';"),'1');
 assert.equal(await sql(databases.kitchen,"SELECT count(*) FROM kitchen.order_cancellation_receipts WHERE order_id='"+first.id+"' AND state='CANCELLED';"),'1');
 assert.equal(await sql(databases.kitchen,"SELECT count(*) FROM kitchen.kitchen_tickets WHERE order_id='"+first.id+"';"),'1');
 report('Flutter real HTTP discount and cancellation UI recover dropped committed responses with one audit/operation/receipt and no duplicate ticket');
 const reviewed=await quote(mobile);assert.equal(reviewed.reviewRequired,true);
 const beforeReview=await bill(mobile);assert.equal(beforeReview.quote.manualDiscountReviewRequired,true);
 assert.equal((await collect(beforeReview)).status,409);
 assert.equal((await save(mobile,reviewed,0)).status,200);
 const ready=await bill(mobile);assert.equal(ready.quote.total,35000);
 assert.equal((await collect(ready)).status,200);
 const paid=await until(async()=>{const b=await bill(mobile);return b.status==='PAID'&&b;},'CRUD paid Bill');
 assert.equal((await save(mobile,await quote(mobile),1000)).status,409);
 await request('POST','/api/v1/orders/qr/sessions/'+mobile.session+'/close',cashier,{},null,409);
 assert.equal(paid.status,'PAID');
 report('Cancellation invalidates discount review; Cash blocked until explicit review, PAID discount locked and unserved session remains open');

 const outage=await open('CRUD-OFFLINE'),o=await add(outage);await add(outage);await admitted(o);
 const view=await pending(o),requestKey=key('offline-cancel');
 await docker(['stop',serviceIds.kitchen]);
 const response=await cancel(o,view,cashier,requestKey);assert.equal(response.status,202);
 const replay=await cancel(o,view,cashier,requestKey);assert.equal(replay.data.id,response.data.id);
 assert.equal((await save(outage,await quote(outage),1000)).status,409);
 assert.equal((await collect(await bill(outage))).status,409);
 await docker(['restart',serviceIds.order]);await docker(['restart',redis]);await docker(['start',serviceIds.kitchen]);
 await completed(o);
 assert.equal(await sql(databases.ordering,"SELECT count(*) FROM ordering.order_cancellation_operations WHERE order_id='"+o.id+"';"),'1');
 assert.equal(await sql(databases.kitchen,"SELECT count(*) FROM kitchen.order_cancellation_receipts WHERE order_id='"+o.id+"';"),'1');
 report('Kitchen offline returns pending; duplicate request, Ordering/Redis restart and worker retry finish the same durable cancellation without releasing custody');

 const race=await open('CRUD-RACE'),raceOrder=await add(race);await add(race);await admitted(raceOrder);
 const raceView=await pending(raceOrder);
 const responses=await Promise.all([cancel(raceOrder,raceView,cashier),cancel(raceOrder,raceView,cashier2)]);
 assert.equal(responses.filter(r=>r.status===200||r.status===202).length,1);
 assert.equal(responses.filter(r=>r.status===409).length,1);
 await completed(raceOrder);
 assert.equal(await sql(databases.ordering,"SELECT count(*) FROM ordering.order_cancellation_operations WHERE order_id='"+raceOrder.id+"';"),'1');
 report('Two real Cashiers racing one cancellation produce one winner, one HTTP 409 and one durable operation');

 const preparing=await open('CRUD-ACCEPTED'),prepared=await add(preparing);await add(preparing);const ticket=await admitted(prepared);
 await request('POST','/api/v1/kitchen/barista/tickets/'+ticket.id+'/accept',barista,{expectedStatus:'Pending',expectedRemakeCount:0},key('accept'),200);
 const check=await pending(prepared);
 if(check.canRequest){const r=await cancel(prepared,check);if(r.status===409){assert.ok(['order.cancel_bar_review_required','order.cancel_stale'].includes(r.data?.errorCode));}else{assert.ok([200,202].includes(r.status));const rejected=await until(async()=>{const v=await pending(prepared);return v.operation&&!v.operation.active&&v;},'accepted order cancellation rejected');assert.equal(rejected.operation.state,'REJECTED');}}
 else assert.equal((await cancel(prepared,check)).status,409);
 assert.equal(await sql(databases.ordering,"SELECT count(*) FROM ordering.orders WHERE id='"+prepared.id+"' AND status='Cancelled';"),'0');
 report('Real Barista acceptance prevents whole-order cancellation; history and received work remain intact, printer worker OFF');

 const moneyRace=await open('CRUD-CASH-RACE');await add(moneyRace);await add(moneyRace);
 const d=await quote(moneyRace),b=await bill(moneyRace);
 const contenders=await Promise.all([save(moneyRace,d,7000),collect(b)]);
 assert.equal(contenders.filter(r=>r.status===200).length,1);
 assert.equal(contenders.filter(r=>r.status===409).length,1);
 assert.ok(Number(await sql(databases.payment,"SELECT count(*) FROM payment.session_bill_attempts WHERE bill_id='"+b.id+"' AND status='SUCCEEDED';"))<=1);
 report('Concurrent discount and Cash freeze serialize: one succeeds, one HTTP 409; no stale total or duplicate payment');
 c.checks.push({name:'Remaining CRUD policy/schema decisions',status:'BLOCKED',evidence:{reason:'Per-cup cancellation/edits, occupied-session merge, split-group collection and no-charge closure require separately approved contracts; not implemented by this test.'}});
}
