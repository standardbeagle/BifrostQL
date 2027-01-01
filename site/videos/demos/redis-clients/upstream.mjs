// Upstream for redis-clients: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the Redis host (hosts/RespHost), creates the Shop
// database (the quickstart film's shop.sql), starts a real Redis, copies
// products and orders into it, and then changes a price in SQL Server alone:
// the copy the film opens on is stale for real.
//
// The clients are redis-cli (stage/doors.mjs) and SQL Server's own sqlcmd.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {execFileSync} from 'node:child_process';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {loginSecrets, redisCli, takeCertificate} from '../../stage/doors.mjs';
import {limitsPage, openPage, ordersPage, pathPage, pricePage, setupPage} from './pages.mjs';
import {startRedis} from './redis.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5481), host: 5483, resp: 5487, redis: 5488};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/RespHost';
const RULE = 'dbo.orders { tenant-filter: region }';
const LOGINS = ['west', 'east'];

await runUpstream('redis-clients', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));
  const select = (table, columns) => rows(`SELECT ${columns.join(', ')} FROM ${table} ORDER BY id;`);

  const redis = await startRedis(stage, PORTS.redis);
  const copyOf = (table) => rows(`SELECT id, (SELECT t.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) FROM ${table} t ORDER BY id;`).map(([id, json]) => ({id, json}));
  redis.copy({products: copyOf('products'), orders: copyOf('orders')});
  const setPrice = (price) => `UPDATE products SET price = ${price} WHERE id = 1;`;
  db.sql(`${setPrice('259.00')}\nGO\n`);

  const cert = takeCertificate(path.join(WORK, 'cert'));
  const secrets = loginSecrets(LOGINS);
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [RULE], project: HOST, ports: [PORTS.resp],
    settings: {Resp: {Port: PORTS.resp, CertificatePath: cert.pfx, Logins: LOGINS.map((l) => ({User: l, Tenant: l}))}},
    env: {Resp__CertificatePassword: cert.password, ...Object.fromEntries(LOGINS.map((l, i) => [`Resp__Logins__${i}__Secret`, secrets[l]]))}});

  const cli = redisCli({port: PORTS.resp, crt: cert.crt, secrets});
  stage.actions.redis = ({user, command}) => cli(user, command);   // redis-cli to BifrostQL
  stage.actions.copy = ({command}) => redis.cli(command);          // redis-cli to the copy
  stage.actions['stop-redis'] = () => redis.stop();
  // The price changes in SQL Server itself, through sqlcmd; no BifrostQL surface is involved.
  stage.actions.price = ({price}) => ({cmd: setPrice(price), out: db.sql(`${setPrice(price)}\nGO\n`).trim()});

  const readPrice = 'SELECT price FROM products WHERE id = 1;';
  stage.actions['read-price'] = () => ({cmd: readPrice, out: rows(readPrice)[0][0]});

  const loginLine = (l) => `{ "User": "${l}", "Tenant": "${l}" }`;
  const copied = () => JSON.parse(JSON.parse(redis.cli('GET products:1').out)).price.toFixed(2);
  const PRODUCTS = ['id', 'name', 'price'], ORDERS = ['id', 'region', 'status'];
  stage.routes['/open'] = async () => ({body: openPage({columns: PRODUCTS, rows: select('products', PRODUCTS), copied: copied()})});
  stage.routes['/path'] = async () => ({body: pathPage({live: rows(readPrice)[0][0], copied: copied(),
    from: `127.0.0.1:${PORTS.redis}`, to: `127.0.0.1:${PORTS.resp}`})});
  stage.routes['/setup'] = async () => ({body: setupPage()});
  stage.routes['/price'] = async () => ({body: pricePage()});
  stage.routes['/orders'] = async () => ({body: ordersPage({columns: ORDERS, rows: select('orders', ORDERS).slice(0, 3), rule: RULE, login: loginLine(LOGINS[0])})});
  stage.routes['/limits'] = async () => ({body: limitsPage()});

  // Program.cs's Redis lines, and the host's own appsettings.json, the parts this film is about.
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8').replace(/\r/g, '').split('\n');
  const lineOf = (needle) => program.findIndex((l) => l.includes(needle));
  const [from, to] = [lineOf('var resp ='), lineOf('new ConfigRespCredentialStore(')];
  if (from < 0 || to < from) throw new Error('Program.cs no longer has the Redis lines the film shows');
  const settings = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
  if (String(settings.BifrostQL.Metadata) !== RULE || settings.ConnectionStrings.bifrost !== db.conn) throw new Error("the host's appsettings.json is not the film's");
  Object.assign(stage.state, {program: program.slice(from, to + 1), rule: RULE, resp: PORTS.resp, copyPort: PORTS.redis,
    logins: settings.Resp.Logins.map((l) => loginLine(l.User)), server: db.conn.split(';').slice(0, 2).join(';'),
    version: execFileSync('docker', ['run', '--rm', 'redis:7-alpine', 'redis-cli', '--version'], {encoding: 'utf8'}).trim()});
  stage.serveFrame(PORTS.frame, {main: '/open', title: 'Shop'});
});
