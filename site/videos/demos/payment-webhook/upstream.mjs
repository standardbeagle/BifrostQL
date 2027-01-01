// Upstream for payment-webhook: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the film's host (hosts/HooksHost), creates the shop in
// PostgreSQL (the quickstart film's shop plus db/webhook.sql: the inbox, the
// payments and the trigger) and makes this take's signing secret, which the
// host and the stand-in get through their environment. The events come from
// stand-in.mjs, a local stand-in for a payment provider.
import {execFile} from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {promisify} from 'node:util';
import {REPO, runUpstream, selectColumns} from '../../stage/stage.mjs';
import {deskPage, filePage, jsonLines, orderPage, sqlPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5581), host: 5583};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/HooksHost';
const HIDDEN = 'public.webhook_inbox { visibility: hidden }';
const HOOKS = {
  Inbox: {Table: 'public.webhook_inbox'},
  Routes: [{Name: 'stripe', Auth: 'anonymous', Signature: {Scheme: 'timestamped-hmac-sha256', Header: 'Stripe-Signature'},
    Handler: 'inbox', DeliveryIdPath: 'id'}],
};
const SECRET = 'Hooks__Routes__0__Signature__Secrets'; // the host's own setting, by its environment name
const GLUE = [['Endpoint', 'receives the call'], ['Signature check', 'is it really them?'], ['Known events', 'came already?'], ['A place for what fails', '']];

await runUpstream('payment-webhook', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8');
  if (/hook/i.test(program)) throw new Error("the host's Program.cs has webhook code in it");
  const webhookSql = path.join(here, 'db', 'webhook.sql');
  const db = stage.database('postgres', 'webhook', {schema: [path.join(here, 'db', 'shop-pg.sql'), webhookSql]});
  const secret = `whsec_${crypto.randomBytes(24).toString('hex')}`;
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'postgres', metadata: [HIDDEN], project: HOST,
    settings: {Hooks: HOOKS, Logging: {LogLevel: {Default: 'Warning', 'Microsoft.Hosting.Lifetime': 'Information', 'BifrostQL.Server.Hooks': 'Information'}}},
    env: {[SECRET]: secret}});

  const run = promisify(execFile);
  const standIn = async (args) => (await run(process.execPath, ['stand-in.mjs', ...args], {cwd: here,
    env: {...process.env, HOOK_URL: `${host.url}/hooks/stripe`, HOOK_SECRET: secret}})).stdout.trim();
  const logs = () => fs.readFileSync(path.join(WORK, 'host.log'), 'utf8').split('\n').map((l) => l.trim()).filter((l) => l.startsWith("Inbound hook '"));

  stage.actions.event = async ({args}) => JSON.parse(await standIn([...args, '--print']));
  // One event sent. `log`: the line the host logs about a call it refused or had already (it logs none for a new event).
  stage.actions.send = async ({args}) => {
    const before = logs().length;
    const out = await standIn(args);
    const quiet = out.endsWith('200 {"received":true}');
    for (let i = 0; !quiet && logs().length === before && i < 20; i++) await new Promise((r) => setTimeout(r, 100));
    return {command: `node stand-in.mjs ${args.join(' ')}`, out, log: logs().slice(before).join(' ')};
  };
  stage.actions.graphql = async ({query}) => (await fetch(host.graphql, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query})})).json();
  stage.actions.sql = ({sql}) => {
    const columns = selectColumns(sql);
    return {columns, rows: db.sql(sql).split('\n').filter((l) => l.trim()).map((l) => l.split('\t').map((v) => ({t: 'true', f: 'false'}[v] ?? v)))};
  };
  stage.actions.counts = () => {
    const [inbox, payments] = db.sql('SELECT (SELECT count(*) FROM webhook_inbox), (SELECT count(*) FROM payments);').trim().split('\t').map(Number);
    return {inbox, payments};
  };

  // The metadata rule in the host's own appsettings.json that is about the inbox.
  stage.actions.rule = () => ({rule: JSON.parse(fs.readFileSync(host.appsettings, 'utf8')).BifrostQL.Metadata.find((r) => r.includes('webhook_inbox'))});

  stage.routes['/order'] = async () => ({body: orderPage(GLUE)});
  stage.routes['/desk'] = async () => ({body: deskPage()});
  // The host's own appsettings.json: its one webhook route.
  stage.routes['/config'] = async () => {
    const text = fs.readFileSync(host.appsettings, 'utf8'), file = JSON.parse(text);
    if (text.includes(secret)) throw new Error('the signing secret is in appsettings.json');
    return {body: filePage('appsettings.json', 'the BifrostQL host, on PostgreSQL', jsonLines({Hooks: file.Hooks}),
      [['"Name"', '"Auth"'], ['"Signature"'], ['"Handler"', '"DeliveryIdPath"']], {done: GLUE.slice(0, 2).map(([b]) => b), secret: {title: 'The signing secret comes from the environment', name: SECRET}})};
  };
  // The host's whole Program.cs, the file it was built from.
  stage.routes['/program'] = async () => ({body: filePage('Program.cs', 'the whole host', program.trim().split('\n'), [])});
  // Three places in the SQL the database was made with.
  stage.routes['/sql'] = async () => {
    const all = fs.readFileSync(webhookSql, 'utf8').split('\n');
    const lines = (first, n = 1) => { const i = all.findIndex((l) => l.includes(first)); if (i < 0) throw new Error(`webhook.sql has no ${first}`); return all.slice(i, i + n); };
    return {body: sqlPage('webhook.sql', "the shop's own SQL, in PostgreSQL", [
      ['The inbox: one row per event, and a trigger on it', [[...lines('CREATE TABLE webhook_inbox'), '  ⋯', ...lines('UNIQUE (source, delivery_id)')], lines('CREATE TRIGGER', 2)]],
      ['What the trigger runs', [lines("UPDATE orders SET status = 'paid'"), lines('INSERT INTO payments', 2)]],
      ['When recording fails', [lines('PERFORM take_payment', 2), lines('EXCEPTION WHEN OTHERS', 2)]],
    ], [GLUE[2][0], GLUE[3][0]])};
  };
  stage.serveFrame(PORTS.frame, {main: '/order', title: 'Shop'});
});
