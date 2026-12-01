// Gate F: put the guest table-QR ordering (Gate C) into the LOCAL `aicos-main` Ordering service, one reversible phase at a time.
//
//   node scripts/Deploy-LocalGuestQr.mjs --phase plan                                            (read only; safe to run any time)
//   node scripts/Deploy-LocalGuestQr.mjs --phase backup   --approved-local-guest-qr             (pg_dump of aicos_ordering + restore test)
//   node scripts/Deploy-LocalGuestQr.mjs --phase migrate  --approved-local-guest-qr             (adds ONE column; additive)
//   node scripts/Deploy-LocalGuestQr.mjs --phase deploy   --approved-local-guest-qr --image aicos-main/order:<tag>   (switch image, flag OFF)
//   node scripts/Deploy-LocalGuestQr.mjs --phase enable   --approved-local-guest-qr             (QrOrdering__GuestBillLater=true)
//   node scripts/Deploy-LocalGuestQr.mjs --phase disable  --approved-local-guest-qr             (QrOrdering__GuestBillLater=false)
//   node scripts/Deploy-LocalGuestQr.mjs --phase rollback --approved-local-guest-qr             (back to the container kept before `deploy`)
//
// Rules this script keeps: only the Ordering container and one additive column are ever touched; the old container is renamed and kept until
// the person removes it; every secret in the container environment is copied as-is and never printed; JWT, DB passwords and the other
// containers are not changed; an automatic rollback runs when the new container does not become ready.
import cp from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import http from 'node:http';
import assert from 'node:assert/strict';

const arg = (name) => { const i = process.argv.indexOf(name); return i < 0 ? undefined : process.argv[i + 1]; };
const phase = arg('--phase');
const approved = process.argv.includes('--approved-local-guest-qr');
assert.ok(['plan', 'backup', 'migrate', 'deploy', 'enable', 'disable', 'rollback'].includes(phase), 'give --phase plan|backup|migrate|deploy|enable|disable|rollback');
if (phase !== 'plan') assert.ok(approved, 'this phase changes the local system: it needs --approved-local-guest-qr (given only after the person approved it)');

const CLUSTER = '7703616372368646182'; // system_identifier of aicos-main-postgres, as in the other local scripts
const MIGRATION = '20261125135904_OrderingGuestBillLater';
const PREVIOUS_MIGRATION = '20261124140123_OrderingLineCancellation';
const MIGRATION_SQL = `ALTER TABLE ordering.orders ADD guest_bill_later boolean NOT NULL DEFAULT FALSE;
INSERT INTO ordering.__ef_migrations_history (migration_id, product_version) VALUES ('${MIGRATION}', '8.0.31');`;

const run = (args, input) => cp.execFileSync('docker', args, { encoding: 'utf8', input, stdio: ['pipe', 'pipe', 'pipe'] }).trim();
const inspect = (id) => JSON.parse(run(['inspect', id]))[0];
const envOf = (c) => Object.fromEntries(c.Config.Env.map((s) => { const i = s.indexOf('='); return [s.slice(0, i), s.slice(i + 1)]; }));
const api = (method, url, body) => new Promise((resolve, reject) => {
  const req = http.request({ socketPath: '//./pipe/docker_engine', method, path: url, headers: { 'Content-Type': 'application/json' } }, (res) => {
    let text = '';
    res.on('data', (d) => (text += d));
    res.on('end', () => (res.statusCode >= 300 ? reject(Error('Docker API status ' + res.statusCode)) : resolve(text ? JSON.parse(text) : {})));
  });
  req.on('error', () => reject(Error('Docker pipe unavailable')));
  req.end(body ? JSON.stringify(body) : undefined);
});
const say = (m) => console.log(m);
const pg = inspect('aicos-main-postgres');
assert.equal(pg.Config.Labels['com.docker.compose.project'], 'aicos-main', 'unexpected PostgreSQL container');
const admin = envOf(pg).POSTGRES_USER || 'postgres';
assert.match(admin, /^[A-Za-z_][A-Za-z0-9_]*$/);
const psql = (sql, { db = 'aicos_ordering', readOnly = true } = {}) =>
  run(['exec', pg.Id, 'psql', '-U', admin, '-d', db, '-XqAt', '-v', 'ON_ERROR_STOP=1', '-c', readOnly ? `BEGIN READ ONLY; ${sql} COMMIT;` : sql]).replace(/^(BEGIN|COMMIT)\r?\n?/gm, '').trim();
assert.equal(psql('SELECT system_identifier FROM pg_control_system();', { db: 'postgres' }).split(/\r?\n/).pop(), CLUSTER, 'not the expected local cluster');

const orderName = 'aicos-main-order';
const current = () => inspect(orderName);
const hasColumn = () => psql("SELECT count(*) FROM information_schema.columns WHERE table_schema='ordering' AND table_name='orders' AND column_name='guest_bill_later';").split(/\r?\n/).pop() === '1';
const lastMigration = () => psql('SELECT migration_id FROM ordering.__ef_migrations_history ORDER BY migration_id DESC LIMIT 1;').split(/\r?\n/).pop();
const privateDir = (dir) => {
  fs.mkdirSync(dir, { recursive: true });
  const sid = cp.spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', '[Security.Principal.WindowsIdentity]::GetCurrent().User.Value'], { encoding: 'utf8' }).stdout.trim();
  cp.execFileSync('icacls', [dir, '/inheritance:r', '/grant:r', `*${sid}:(OI)(CI)F`, '*S-1-5-18:(OI)(CI)F'], { stdio: 'ignore' });
};
const waitReady = async (port, what) => {
  for (let i = 0; i < 240; i++) {
    try { if ((await fetch(`http://127.0.0.1:${port}/health/ready`)).status === 200) return; } catch { /* not up yet */ }
    await new Promise((r) => setTimeout(r, 500));
  }
  throw Error(`${what} did not become ready`);
};
const gatewayCapabilities = async () => {
  const r = await fetch('http://127.0.0.1:8081/api/v1/orders/qr/capabilities');
  return { status: r.status, body: r.status === 200 ? await r.json() : null };
};

/** Replace the Ordering container with the same configuration but another image and/or one environment value. The old one is renamed and stopped. */
async function replaceOrder({ image, set = {}, keepAs }) {
  const old = current();
  assert.equal(old.Config.Labels['com.docker.compose.project'], 'aicos-main');
  assert.equal(envOf(old).Database__MigrateOnStartup, 'false', 'MigrateOnStartup must stay false');
  assert.equal(old.Mounts.length, 0);
  const next = { ...envOf(old), ...set };
  const endpoints = Object.fromEntries(Object.entries(old.NetworkSettings.Networks).map(([net, v]) => [net, { Aliases: v.Aliases }]));
  await api('POST', `/containers/${old.Id}/stop?t=20`);
  await api('POST', `/containers/${old.Id}/rename?name=${keepAs}`);
  let made;
  try {
    made = await api('POST', `/containers/create?name=${orderName}`, {
      ...old.Config, Hostname: '', Image: image || old.Config.Image, Env: Object.entries(next).map(([k, v]) => `${k}=${v}`),
      HostConfig: old.HostConfig, NetworkingConfig: { EndpointsConfig: endpoints },
    });
    await api('POST', `/containers/${made.Id}/start`);
    await waitReady(5204, 'Ordering');
    const actual = envOf(inspect(made.Id));
    for (const [k, v] of Object.entries(next)) assert.equal(actual[k], v, `environment not preserved: ${k}`);
    assert.equal((await fetch('http://127.0.0.1:8081/api/v1/orders/_info')).status, 200, 'gateway does not reach Ordering');
    return { oldId: old.Id, newId: made.Id };
  } catch (error) {
    say(`FAIL (${error.message}); rolling back to the previous container`);
    try { if (made) { await api('POST', `/containers/${made.Id}/stop?t=10`).catch(() => {}); await api('DELETE', `/containers/${made.Id}`); } } catch { /* nothing to clean */ }
    await api('POST', `/containers/${old.Id}/rename?name=${orderName}`);
    await api('POST', `/containers/${old.Id}/start`);
    await waitReady(5204, 'Ordering (rolled back)');
    throw error;
  }
}

if (phase === 'plan') {
  const c = current();
  const e = envOf(c);
  const counts = psql('SELECT (SELECT count(*) FROM ordering.orders), (SELECT count(*) FROM ordering.table_sessions);');
  say('PLAN (read only, nothing is changed)');
  say(`order container   : ${c.Config.Image.slice(0, 40)} running=${c.State.Running} restarts=${c.RestartCount}`);
  say(`MigrateOnStartup  : ${e.Database__MigrateOnStartup}`);
  say(`QrOrdering flag   : ${e.QrOrdering__GuestBillLater ?? '(not set = off)'}`);
  say(`last migration    : ${lastMigration()}  (expected ${PREVIOUS_MIGRATION} before, ${MIGRATION} after)`);
  say(`guest_bill_later  : ${hasColumn() ? 'present' : 'absent'}`);
  say(`orders|sessions   : ${counts}`);
  say(`kept containers   : ${run(['ps', '-a', '--format', '{{.Names}}', '--filter', 'name=aicos-main-order-before']).split(/\r?\n/).filter(Boolean).join(', ') || '(none)'}`);
  for (const k of ['SessionBilling__Enabled', 'OrderCancellation__Enabled', 'KitchenAdmission__CaptureEnabled', 'KitchenAdmission__DispatcherEnabled']) say(`${k.padEnd(34)}: ${e[k]}`);
  const caps = await gatewayCapabilities();
  say(`gateway /qr/capabilities : ${caps.status}${caps.body ? ' guestBillLater=' + caps.body.guestBillLater : ''}`);
  process.exit(0);
}

if (phase === 'backup') {
  assert.equal(hasColumn(), false, 'column already exists; no backup needed for this migration');
  const stamp = `${new Date().toISOString().replace(/[-:]/g, '').slice(0, 15)}Z-${crypto.randomBytes(4).toString('hex')}`;
  const dir = path.join(process.env.LOCALAPPDATA, 'AICOS', 'private-backups', `guestqr-${stamp}`);
  privateDir(dir);
  const file = path.join(dir, 'aicos_ordering.dump');
  const fd = fs.openSync(file, 'wx');
  let result;
  try { result = cp.spawnSync('docker', ['exec', pg.Id, 'pg_dump', '-U', admin, '-d', 'aicos_ordering', '-Fc'], { stdio: ['ignore', fd, 'pipe'] }); } finally { fs.closeSync(fd); }
  assert.equal(result.status, 0, 'pg_dump failed');
  const bytes = fs.readFileSync(file);
  assert.ok(bytes.length > 1000);
  assert.equal(bytes.subarray(0, 5).toString(), 'PGDMP');
  const sha = crypto.createHash('sha256').update(bytes).digest('hex');
  fs.writeFileSync(path.join(dir, 'manifest.json'), JSON.stringify({ file, bytes: bytes.length, sha256: sha, createdUtc: new Date().toISOString() }, null, 2));
  say(`backup: ${file} (${bytes.length} bytes, sha256 ${sha.slice(0, 16)}...)`);
  // Restore test into a throwaway PostgreSQL (tmpfs, random password, removed at the end) and compare row counts of every table.
  const tmpName = `aicos-gatef-restore-${crypto.randomBytes(3).toString('hex')}`;
  const tmpPw = crypto.randomBytes(12).toString('hex');
  run(['run', '-d', '--rm', '--name', tmpName, '-e', `POSTGRES_PASSWORD=${tmpPw}`, '--tmpfs', '/var/lib/postgresql/data', pg.Config.Image]);
  try {
    for (let i = 0; i < 60; i++) { try { run(['exec', tmpName, 'pg_isready', '-U', 'postgres']); break; } catch { await new Promise((r) => setTimeout(r, 1000)); } }
    run(['exec', tmpName, 'psql', '-U', 'postgres', '-c', 'CREATE DATABASE restore_check;']);
    const dump = fs.readFileSync(file);
    const r = cp.spawnSync('docker', ['exec', '-i', tmpName, 'pg_restore', '-U', 'postgres', '-d', 'restore_check', '--no-owner', '--no-privileges'], { input: dump });
    assert.ok(r.status === 0 || r.status === 1, 'pg_restore failed'); // 1 = warnings only (roles that do not exist in the throwaway cluster)
    const tables = psql("SELECT tablename FROM pg_tables WHERE schemaname='ordering' ORDER BY tablename;").split(/\r?\n/).filter(Boolean);
    for (const t of tables) {
      assert.match(t, /^[a-z_]+$/);
      const live = psql(`SELECT count(*) FROM ordering."${t}";`).split(/\r?\n/).pop();
      const restored = run(['exec', tmpName, 'psql', '-U', 'postgres', '-d', 'restore_check', '-XqAt', '-c', `SELECT count(*) FROM ordering."${t}";`]);
      assert.equal(restored, live, `restore mismatch in ordering.${t}`);
    }
    say(`restore test: ${tables.length} tables restored with the same row counts`);
  } finally { try { run(['rm', '-f', tmpName]); } catch { /* already gone */ } }
  say('PASS backup + restore test');
  process.exit(0);
}

if (phase === 'migrate') {
  assert.equal(hasColumn(), false, 'column already exists');
  assert.equal(lastMigration(), PREVIOUS_MIGRATION, 'unexpected last migration; stop');
  run(['exec', '-i', pg.Id, 'psql', '-U', admin, '-d', 'aicos_ordering', '-XqAt', '-v', 'ON_ERROR_STOP=1'],
    `BEGIN;\nSET LOCAL lock_timeout = '3s';\n${MIGRATION_SQL}\nCOMMIT;\n`);
  assert.equal(hasColumn(), true);
  assert.equal(lastMigration(), MIGRATION);
  assert.equal(psql('SELECT count(*) FROM ordering.orders WHERE guest_bill_later;').split(/\r?\n/).pop(), '0', 'every existing order must be false');
  for (const p of ['SELECT', 'INSERT', 'UPDATE']) {
    assert.equal(psql(`SELECT has_column_privilege('ordering_svc','ordering.orders','guest_bill_later','${p}');`).split(/\r?\n/).pop(), 't', `service role lacks ${p} on the new column`);
  }
  say('PASS migration: column added, history row written, existing orders false, service role has access');
  process.exit(0);
}

if (phase === 'deploy') {
  const image = arg('--image');
  assert.match(image || '', /^aicos-main\/order:guestqr-[A-Za-z0-9._-]+$/, 'give --image aicos-main/order:guestqr-<tag>');
  run(['image', 'inspect', image]);
  assert.equal(hasColumn(), true, 'run the migrate phase first');
  const old = current();
  const kept = `${orderName}-before-guestqr-${old.Id.slice(0, 8)}`;
  const r = await replaceOrder({ image, set: { QrOrdering__GuestBillLater: 'false' }, keepAs: kept });
  const caps = await gatewayCapabilities();
  assert.equal(caps.status, 200, 'capabilities must answer after the switch');
  assert.equal(caps.body.guestBillLater, false, 'the flag must be OFF after deploy');
  say(`PASS deploy: ${orderName} now runs ${image}; flag OFF; the previous container is kept as ${kept} (stopped). Remove it only after the person agrees.`);
  say(`new=${r.newId.slice(0, 12)} old=${r.oldId.slice(0, 12)}`);
  process.exit(0);
}

if (phase === 'enable' || phase === 'disable') {
  const on = phase === 'enable';
  assert.equal(hasColumn(), true);
  const c = current();
  assert.ok(c.Config.Image.includes('guestqr'), 'the guest-QR image is not running; run deploy first');
  const kept = `${orderName}-before-flag-${c.Id.slice(0, 8)}`;
  const r = await replaceOrder({ set: { QrOrdering__GuestBillLater: String(on) }, keepAs: kept });
  const caps = await gatewayCapabilities();
  assert.equal(caps.body.guestBillLater, on);
  await api('DELETE', `/containers/${r.oldId}`); // the flag-only predecessor adds nothing over the kept `before-guestqr` container
  say(`PASS ${phase}: QrOrdering__GuestBillLater=${on}; capabilities.guestBillLater=${caps.body.guestBillLater}`);
  process.exit(0);
}

if (phase === 'rollback') {
  const names = run(['ps', '-a', '--format', '{{.Names}}', '--filter', 'name=aicos-main-order-before-guestqr']).split(/\r?\n/).filter(Boolean);
  assert.equal(names.length, 1, `expected exactly one kept container, found: ${names.join(', ') || 'none'}`);
  const target = inspect(names[0]);
  const bad = current();
  await api('POST', `/containers/${bad.Id}/stop?t=20`);
  await api('POST', `/containers/${bad.Id}/rename?name=${orderName}-rolledback-${bad.Id.slice(0, 8)}`);
  await api('POST', `/containers/${target.Id}/rename?name=${orderName}`);
  await api('POST', `/containers/${target.Id}/start`);
  await waitReady(5204, 'Ordering (previous)');
  assert.equal((await fetch('http://127.0.0.1:8081/api/v1/orders/_info')).status, 200);
  say(`PASS rollback: the previous container runs again; the one that was replaced is stopped as ${orderName}-rolledback-${bad.Id.slice(0, 8)}. The extra column stays (it is harmless).`);
}
