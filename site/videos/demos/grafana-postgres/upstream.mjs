// Upstream for grafana-postgres: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the front doors host (hosts/FrontDoorsHost), creates the
// Shop database (the quickstart film's shop.sql plus db/sales.sql), makes this
// take's certificate and login secrets, and starts a real Grafana. It reads SQL
// Server directly in the opening, and then the Postgres port's west and east logins.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {devToken, runUpstream} from '../../stage/stage.mjs';
import {loginSecrets, psql, runRefused, takeCertificate} from '../../stage/doors.mjs';
import {settingsPage, terminalPage} from '../../stage/console-page.mjs';
import {startGrafana} from './grafana.mjs';
import {tablePage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5361), host: 5363, pg: 5436, redis: 6393, grafana: 5366};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/FrontDoorsHost';
const RULES = ['dbo.orders { tenant-filter: region }', 'dbo.sales_by_status { tenant-filter: region }'];
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)
const LOGINS = ['west', 'east'];
const COLUMNS = ['id', 'customer', 'region', 'status', 'placed_at', 'total'];

await runUpstream('grafana-postgres', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'sales.sql')]});
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));

  const cert = takeCertificate(path.join(WORK, 'cert'));
  const secrets = loginSecrets(LOGINS);
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: RULES, project: HOST,
    ports: [PORTS.pg, PORTS.redis],
    settings: {
      BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}, PgPort: PORTS.pg, RedisPort: PORTS.redis,
      Certificate: {Path: cert.pfx}, Logins: LOGINS.map((l) => ({User: l, Tenant: l})),
    },
    env: {JwtSettings__Bearer__SigningKey: signingKey, Certificate__Password: cert.password,
      ...Object.fromEntries(LOGINS.map((l, i) => [`Logins__${i}__Secret`, secrets[l]]))},
    readyHeaders: {Authorization: `Bearer ${devToken({sub: 'west', issuer: bearer.Issuer, audience: bearer.Audience, key: signingKey, claims: {[TENANT_CLAIM]: 'west'}})}`}});

  const part = (key) => db.conn.match(new RegExp(`${key}=([^;]*)`))[1];
  const direct = {server: part('Server').replace(',', ':'), name: db.name, user: part('User Id'), password: part('Password')};
  const grafana = await startGrafana(stage, {dir: path.join(WORK, 'grafana'), port: PORTS.grafana, pg: PORTS.pg, secrets, db: direct});
  const ask = psql({port: PORTS.pg, secrets});
  const refused = psql({port: PORTS.pg, secrets, run: runRefused});

  stage.actions.psql = ({user, sql}) => ask(user, sql);
  stage.actions.refused = ({user, sql}) => refused(user, sql);
  // The order lands in SQL Server itself; no BifrostQL surface is involved.
  stage.actions['new-order'] = () => {
    const insert = "INSERT INTO orders (customer_id, region, status, placed_at, total)\nVALUES (3, 'west', 'open', '2026-12-28', 90.00);";
    const inserted = db.sql(`${insert}\nGO\n`).trim();
    return {insert, inserted, rows: rows('SELECT COUNT(*), SUM(total) FROM orders;')[0]};
  };

  stage.routes['/orders'] = async () => ({body: tablePage({columns: COLUMNS, rows: rows(`SELECT o.id, c.name, o.region, o.status,
    CONVERT(char(10), o.placed_at, 120), o.total FROM orders o JOIN customers c ON c.id = o.customer_id ORDER BY o.id;`)})});
  // The host's own appsettings.json, the parts this film is about; the password masked.
  stage.routes['/config'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (!RULES.every((r) => file.BifrostQL.Metadata.includes(r))) throw new Error("the host's appsettings.json has not both rules");
    return {body: settingsPage('appsettings.json', 'the BifrostQL host', {ConnectionStrings: {bifrost: db.display},
      BifrostQL: {Metadata: file.BifrostQL.Metadata}}, {size: 27, mark: [db.display, RULES[0], RULES[1]]})};
  };
  // The same file's port and its logins, each with its region; a login's secret comes from the environment.
  stage.routes['/logins'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (file.Logins.some((l) => String(Object.keys(l)) !== 'User,Tenant')) throw new Error('a login in appsettings.json holds more than its name and region');
    return {body: settingsPage('appsettings.json', 'the same file', {PgPort: file.PgPort, Logins: file.Logins}, {size: 27, mark: ['PgPort', 'west']})};
  };
  stage.routes['/terminal'] = async () => ({body: terminalPage('psql, signed in as west', {prompt: 'shop=>'})});
  stage.routes['/sql'] = async () => ({body: terminalPage('sqlcmd, on SQL Server', {prompt: '1>'})});

  Object.assign(stage.state, {grafana, pg: `127.0.0.1:${PORTS.pg}`});
  stage.serveFrame(PORTS.frame, {main: '/orders', title: 'Shop'});
});
