// Upstream for table-feeds: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the feed host (hosts/FeedsHost), creates the Shop
// database (the quickstart film's shop.sql plus db/feed.sql), makes this
// take's feed token, and starts a real Miniflux with its own PostgreSQL.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {devToken, portFree, runUpstream} from '../../stage/stage.mjs';
import {MASK, startMiniflux} from './miniflux.mjs';
import {settingsPage, tablePage, terminalPage, troublePage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5401), host: 5403, miniflux: 5404, proxy: 5405, postgres: 5406};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/FeedsHost';
const RULE = 'dbo.products { feed-timestamp: published_at; feed-title: name; feed-body: description; feed-link: https://shop.example/products/{id} }';
const COLUMNS = ['id', 'name', 'price', 'description', 'published_at'];

await runUpstream('table-feeds', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'feed.sql')]});
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));

  const token = crypto.randomBytes(24).toString('base64url');
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [RULE], project: HOST,
    ports: [PORTS.miniflux, PORTS.proxy, PORTS.postgres],
    settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer},
      Logging: {LogLevel: {Default: 'Warning', 'Microsoft.Hosting.Lifetime': 'Information', 'Microsoft.AspNetCore.HttpLogging': 'Information'}},
      FeedTokens: [{Reader: 'leo', Tables: 'products'}]},
    env: {JwtSettings__Bearer__SigningKey: signingKey, FeedTokens__0__Token: token},
    readyHeaders: {Authorization: `Bearer ${devToken({sub: 'mia', issuer: bearer.Issuer, audience: bearer.Audience, key: signingKey})}`}});
  await portFree(PORTS.proxy);
  const miniflux = await startMiniflux(stage, {ports: PORTS, token});

  // The curl commands, run exactly as shown, in a folder where reader.header
  // holds the token's header (curl's -H @file).
  const box = path.join(WORK, 'terminal');
  fs.rmSync(box, {recursive: true, force: true});
  fs.mkdirSync(box, {recursive: true});
  fs.writeFileSync(path.join(box, 'reader.header'), `Authorization: Bearer ${token}\n`, {mode: 0o600});
  const shell = (cmd) => {
    const r = spawnSync('bash', ['-o', 'pipefail', '-c', cmd], {cwd: box, encoding: 'utf8', timeout: 20000});
    if (r.status !== 0) throw new Error(`${cmd}: exit ${r.status} ${r.stderr.slice(0, 300)}`);
    if (r.stdout.includes(token)) throw new Error(`${cmd}: the answer holds the feed token`);
    return {cmd, out: r.stdout.replace(/\r/g, '').trimEnd()};
  };
  const feed = `http://127.0.0.1:${PORTS.host}/feeds/products.atom`;
  stage.actions['curl-bare'] = () => shell(`curl -si ${feed}`);
  stage.actions['curl-feed'] = () => shell(`curl -s -H @reader.header ${feed} |\n   grep -E '<feed|<title|href="https:[^"]*/products/'`);
  // The host's own log entry for its newest feed request.
  stage.actions['last-request'] = () => {
    const log = stage.logTail('host', 200);
    const i = log.findLastIndex((l) => /HttpLoggingMiddleware/.test(l));
    const entry = log.slice(i).map((l) => l.replace(/\s+$/, ''));
    if (i < 0 || entry.join('\n').includes(token)) throw new Error("no log entry, or the feed token is in it");
    fs.writeFileSync(path.join(box, 'last-request.log'), `${entry.join('\n')}\n`);
    return {entry: entry.join('\n'), grep: shell("grep -E 'Method|Path:|If-|StatusCode' last-request.log")};
  };
  // True when a page holds the token itself; the take asks for every Miniflux page it shows.
  stage.actions.leaks = ({text}) => ({leaks: text.includes(token)});
  stage.actions.feed = () => miniflux.feed();

  // The product lands in SQL Server itself; no BifrostQL surface is involved.
  stage.actions['new-product'] = () => {
    const insert = "INSERT INTO products (name, price, description, published_at)\n   VALUES ('Trekking poles', 45.00, 'Carbon, pair', SYSUTCDATETIME());";
    return {insert, inserted: db.sql(`${insert}\nGO\n`).trim()};
  };

  stage.routes['/trouble'] = async () => ({body: troublePage()});
  stage.routes['/products'] = async () => ({body: tablePage({columns: COLUMNS, rows: rows(`SELECT id, name, price, description, CONVERT(char(16), published_at, 120)
    FROM products ORDER BY id;`)})});
  // The host's own appsettings.json, the parts this film is about.
  stage.routes['/config'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (String(file.BifrostQL.Metadata) !== RULE) throw new Error("the host's appsettings.json has not the one rule");
    return {body: settingsPage({connection: `${db.display.split(';')[0]};...`, rule: file.BifrostQL.Metadata[0]})};
  };
  stage.routes['/terminal'] = async () => ({body: terminalPage('Terminal')});
  stage.routes['/log'] = async () => ({body: terminalPage("the BifrostQL host's log")});
  stage.routes['/sql'] = async () => ({body: terminalPage('sqlcmd, on SQL Server')});

  Object.assign(stage.state, {miniflux: miniflux.url, address: `${feed}?token=${MASK}`});
  stage.serveFrame(PORTS.frame, {main: '/trouble', title: 'Shop'});
});
