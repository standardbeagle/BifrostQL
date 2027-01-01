// Upstream for prometheus-metrics: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the metrics host (hosts/MetricsHost), creates the Shop
// database (the quickstart film's shop.sql plus db/total.sql), makes this
// take's scrape secret, and starts a real Prometheus that scrapes the host.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {devToken, runUpstream} from '../../stage/stage.mjs';
import {besidePage, settingsPage, tablePage, terminalPage, troublePage} from './pages.mjs';
import {startPrometheus} from './prometheus.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5391), host: 5393, prometheus: 5394};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/MetricsHost';
const RULE = 'dbo.orders { metric-name: shop_orders; metric-help: Orders in the shop; metric-count: enabled; metric-sum: total; metric-labels: region, status }';
const COLUMNS = ['id', 'customer', 'region', 'status', 'total'];

await runUpstream('prometheus-metrics', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'total.sql')]});
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));

  const secret = crypto.randomBytes(24).toString('base64url');
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [RULE], project: HOST,
    ports: [PORTS.prometheus],
    settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}},
    env: {JwtSettings__Bearer__SigningKey: signingKey, ScrapeSecret: secret},
    readyHeaders: {Authorization: `Bearer ${devToken({sub: 'sam', issuer: bearer.Issuer, audience: bearer.Audience, key: signingKey})}`}});
  const prometheus = await startPrometheus(stage, {dir: path.join(WORK, 'prometheus'), port: PORTS.prometheus, host: PORTS.host, secret});

  // The curl commands, run exactly as shown, in a shell whose $TOKEN is the scrape secret.
  const box = path.join(WORK, 'terminal');
  fs.mkdirSync(box, {recursive: true});
  fs.rmSync(path.join(box, 'scrape.header'), {force: true});
  const shell = (cmd) => {
    const r = spawnSync('bash', ['-o', 'pipefail', '-c', cmd], {cwd: box, env: {...process.env, TOKEN: secret}, encoding: 'utf8', timeout: 20000});
    if (r.status !== 0) throw new Error(`${cmd}: exit ${r.status} ${r.stderr.slice(0, 300)}`);
    if (r.stdout.includes(secret)) throw new Error(`${cmd}: the answer holds the scrape secret`);
    return {cmd, out: r.stdout.replace(/\r/g, '').trimEnd()};
  };
  const metrics = `http://127.0.0.1:${PORTS.host}/metrics`;
  stage.actions['curl-bare'] = () => shell(`curl -si ${metrics}`);
  stage.actions['curl-secret'] = () => shell(`curl -s -H "Authorization: Bearer $TOKEN" \\\n   ${metrics} | grep '^shop_'`);
  stage.actions.query = async ({expr}) => ({rows: await prometheus.query(expr)});

  // The order lands in SQL Server itself; no BifrostQL surface is involved.
  stage.actions['new-order'] = () => {
    const insert = "INSERT INTO orders (customer_id, region, status, total)\n   VALUES (3, 'east', 'open', 100.00);";
    return {insert, inserted: db.sql(`${insert}\nGO\n`).trim()};
  };
  stage.actions.sum = () => {
    const cmd = 'SELECT SUM(total) FROM orders;';
    return {cmd, out: rows(cmd)[0][0]};
  };

  // The table, and the SQL an exporter would run (run here too, so the page never shows a broken one).
  stage.routes['/orders'] = async () => {
    const sql = 'SELECT region, status, COUNT(*), SUM(total)\nFROM orders\nGROUP BY region, status';
    if (rows(`${sql};`).length !== 4) throw new Error("the exporter's query should give four groups");
    return {body: tablePage({columns: COLUMNS, sql, rows: rows(`SELECT o.id, c.name, o.region, o.status, o.total
      FROM orders o JOIN customers c ON c.id = o.customer_id ORDER BY o.id;`)})};
  };
  stage.routes['/trouble'] = async () => {
    const ask = async (expr) => ({expr, rows: await prometheus.query(expr)});
    return {body: troublePage({up: await ask('sum by (job) (up)'), orders: await ask('orders')})};
  };
  stage.routes['/today'] = async () => {
    const ask = async (expr) => ({expr, rows: await prometheus.query(expr)});
    return {body: troublePage({up: await ask('sum by (job) (up)'), orders: await ask('sum by (job) (shop_orders)')}, 'today')};
  };
  // The host's own appsettings.json, the parts this film is about.
  stage.routes['/config'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (String(file.BifrostQL.Metadata) !== RULE) throw new Error("the host's appsettings.json has not the one rule");
    return {body: settingsPage({connection: `${db.display.split(';')[0]};...`, rule: file.BifrostQL.Metadata[0]})};
  };
  stage.routes['/terminal'] = async () => ({body: terminalPage('Terminal')});
  stage.routes['/beside'] = async () => ({body: besidePage(`${prometheus.url}/query`)});
  stage.routes['/sql'] = async () => ({body: terminalPage('sqlcmd, on SQL Server')});

  Object.assign(stage.state, {prometheus: prometheus.url});
  stage.serveFrame(PORTS.frame, {main: '/trouble', title: 'Shop'});
});
