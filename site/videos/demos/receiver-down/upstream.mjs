// Upstream for receiver-down: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds hosts/OutboxHost, creates the Shop database (the
// quickstart film's shop.sql plus db/outbox.sql, the docs' own outbox table) and
// starts the host and the warehouse's stand-in (warehouse.mjs). The outbox and
// the webhook are settings; the take reads them from the host's own file. The
// outbox is read with SQL only.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream, selectColumns, signedIn} from '../../stage/stage.mjs';
import {batchPage, configPage, deskPage, ordersPage, usualPage} from './pages.mjs';
import {ORDER_1, OUTBOX, OUTBOX_IDS, REQUEUE} from './sql.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5621), host: 5622, checkHost: 5623, checkWarehouse: 5624, warehouse: 5625};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/OutboxHost';
const SECRET = 'made-up-signing-secret'; // shown in the film, and labelled so
const RULES = [
  ':root { outbox-table: dbo.__outbox }',
  `:root { webhook-secret: ${SECRET} }`,
  'dbo.__outbox { policy-default: deny }',
  'dbo.orders { emit-events: update }',
];
const cdc = (port, more = {}) => ({WebhookUrl: `http://127.0.0.1:${port}/warehouse`, Delivery: {BaseBackoff: '1s', MaxBackoff: '2s', ...more}});
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const claim = (ok, what, got) => { if (!ok) throw new Error(`${what}: ${JSON.stringify(got)}`); };

await runUpstream('receiver-down', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const schema = [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'outbox.sql')];
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {sam: {name: 'Sam', roles: ['clerk']}}});
  const startHost = (id, db, port, settings) => stage.startHost(id, {db, port, provider: 'sqlserver', metadata: RULES, project: HOST,
    settings: {...people.host.settings, Cdc: settings}, env: people.host.env, readyHeaders: people.headers.sam});
  const write = async (url, query) => {
    const t = performance.now();
    const r = await fetch(`${url}/graphql`, {method: 'POST', headers: {'Content-Type': 'application/json', ...people.headers.sam}, body: JSON.stringify({query})});
    const text = await r.text();
    return {status: r.status, text, ms: Math.round(performance.now() - t)};
  };
  const table = (db, sql) => ({columns: selectColumns(sql).map((c) => c.replace(/^\w+\./, '')), rows: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').filter((l) => l.trim()).map((l) => l.trim().split('\t').map((v) => v.trim()))});

  // The stand-in, a process of its own. Its output is its log, which a new start begins afresh.
  const answers = (port) => fetch(`http://127.0.0.1:${port}/`, {signal: AbortSignal.timeout(500)}).then((r) => r.ok, () => false);
  const startWarehouse = (id, port) => stage.spawn(id, process.execPath, [path.join(here, 'warehouse.mjs')], {ready: () => answers(port), timeoutMs: 10000,
    env: {WAREHOUSE_PORT: String(port), WEBHOOK_SECRET: SECRET, KEYS_FILE: path.join(WORK, `${id}.keys`)}});
  const printed = (id) => fs.readFileSync(path.join(WORK, `${id}.log`), 'utf8').trimEnd();
  for (const id of ['warehouse', 'check-warehouse']) fs.rmSync(path.join(WORK, `${id}.keys`), {force: true});

  // --- What the last line says of the retries' end, tried off camera -----------------------------------
  // The defaults are the product's own constants; an attempt cap of 3 stands in for 72 hours.
  const defaults = fs.readFileSync(path.join(REPO, 'src/BifrostQL.Core/Modules/Cdc/OutboxDeliverySettings.cs'), 'utf8');
  for (const line of ['DefaultRetryFor = TimeSpan.FromHours(72);', 'MinAttemptsBeforeAgeLimit = 10;', 'DefaultMaxBackoff = TimeSpan.FromMinutes(5);']) claim(defaults.includes(line), 'the product\'s default is', line);
  {
    const db = stage.database('sqlserver', 'receiver_down', {schema});
    const host = await startHost('check', db, PORTS.checkHost, cdc(PORTS.checkWarehouse, {MaxAttempts: 3}));
    const row = () => db.sql('SET NOCOUNT ON;\nSELECT attempts, dead, CASE WHEN dispatched_at IS NULL THEN 0 ELSE 1 END FROM dbo.__outbox;\nGO\n').trim().replace(/\s+/g, ' ');
    const until = async (want, ms) => { for (let t = Date.now(); row() !== want; await sleep(200)) claim(Date.now() - t < ms, `the outbox row becomes ${want}`, row()); };
    const w = await write(host.url, 'mutation { orders(update: { id: 1, status: "shipped" }) }');
    claim(w.text === '{"data":{"orders":1}}', 'the order is saved', w);
    await until('3 1 0', 20000);
    await startWarehouse('check-warehouse', PORTS.checkWarehouse);
    await sleep(7000); // longer than a poll
    claim(row() === '3 1 0' && !/POST/.test(printed('check-warehouse')), 'an event whose retries ended is kept and not sent', row());
    db.sql(`${REQUEUE}\nGO\n`);
    await until('0 0 1', 10000);
    claim(/key 1 {2}id 1 {2}status shipped\n {2}signature verified, 200/.test(printed('check-warehouse')), 'requeued, it arrives', printed('check-warehouse'));
    await Promise.all(['check', 'check-warehouse'].map((id) => stage.stopProc(id)));
    delete stage.state.check;
  }

  // --- The film's own stage --------------------------------------------------------------------------------
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema});
  await startWarehouse('warehouse', PORTS.warehouse);
  const host = await startHost('host', db, PORTS.host, cdc(PORTS.warehouse));

  stage.actions.write = ({query}) => write(host.url, query);
  stage.actions.sql = ({sql}) => table(db, sql);
  // The outbox's rows, what the stand-in printed, whether it answers, and the host's log about deliveries.
  stage.actions.desk = async () => ({...table(db, OUTBOX), warehouse: printed('warehouse'), up: await answers(PORTS.warehouse),
    log: stage.logTail('host', 1000).map((l) => l.trim()).filter((l) => l.startsWith('CDC '))});
  stage.actions.stop = async () => { await stage.stopProc('warehouse'); };
  stage.actions.start = async () => { await startWarehouse('warehouse', PORTS.warehouse); };
  stage.actions['hang-up'] = () => { process.kill(stage.procs.get('warehouse').child.pid, 'SIGUSR2'); };

  stage.routes['/orders'] = async () => ({body: ordersPage()});
  stage.routes['/usual'] = async () => ({body: usualPage()});
  stage.routes['/desk'] = async () => ({body: deskPage(OUTBOX)});
  stage.routes['/batch'] = async () => ({body: batchPage(ORDER_1, OUTBOX_IDS)});
  // The two sections of the host's own file that make the outbox work.
  stage.routes['/config'] = async () => {
    const {BifrostQL, Cdc} = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    claim(String(BifrostQL.Metadata) === String(RULES) && Cdc.Delivery.MaxBackoff === '2s', "the host's appsettings.json is the one the film tells of", {BifrostQL, Cdc});
    const html = configPage({BifrostQL: {Metadata: BifrostQL.Metadata}, Cdc}, [RULES[3], RULES[0], 'WebhookUrl'],
      [['webhook-secret', 'made-up secret'], ['BaseBackoff', 'short back-off for this film']]);
    return {body: html};
  };
  stage.serveFrame(PORTS.frame, {main: '/orders', title: 'Shop'});
});
