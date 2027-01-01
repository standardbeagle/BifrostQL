// Upstream for many-doors-one-lock: the engine spawns this, waits for the
// frame page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the film's host (hosts/ManyDoorsHost: GraphQL,
// Postgres, Redis and gRPC on one configuration), creates the Shop database
// from the quickstart film's shop.sql, and makes this take's certificate,
// token key and login secrets.
//
// The doors are asked by real clients, one process per command: psql
// and redis-cli (stage/doors.mjs), grpcurl (grpc.mjs), and for GraphQL a
// POST with the login's bearer token.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {devToken, runUpstream} from '../../stage/stage.mjs';
import {loginSecrets, psql, redisCli, runRefused, takeCertificate} from '../../stage/doors.mjs';
import {grpcurl} from './grpc.mjs';
import {DOOR_PAGES, ordersPage, rulesPage, toolsPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5381), host: 5382, pg: 5383, redis: 5384, grpc: 5385};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/ManyDoorsHost';
const RULES = ['dbo.customers { policy-actions: read; policy-read-deny: email }', 'dbo.orders { tenant-filter: region }'];
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)
const LOGINS = ['west', 'east'];

await runUpstream('many-doors-one-lock', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});
  const read = (table, columns) => ({columns, rows: db.sql(`SET NOCOUNT ON;\nSELECT ${columns.join(', ')} FROM ${table} ORDER BY id;\nGO\n`)
    .split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'))});
  // SQL Server's own rows, no BifrostQL in between.
  const tables = () => ({customers: read('customers', ['id', 'name', 'email']), orders: read('orders', ['id', 'region', 'status'])});

  const cert = takeCertificate(path.join(WORK, 'cert'));
  const secrets = loginSecrets(LOGINS);
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const tokens = Object.fromEntries(LOGINS.map((l) => [l, devToken({sub: l, issuer: bearer.Issuer, audience: bearer.Audience, key: signingKey, claims: {[TENANT_CLAIM]: l}})]));
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: RULES, project: HOST,
    ports: [PORTS.pg, PORTS.redis, PORTS.grpc],
    settings: {
      BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer},
      PgPort: PORTS.pg, RedisPort: PORTS.redis, GrpcPort: PORTS.grpc,
      Certificate: {Path: cert.pfx}, Logins: LOGINS.map((l) => ({User: l, Tenant: l})),
    },
    env: {JwtSettings__Bearer__SigningKey: signingKey, Certificate__Password: cert.password,
      ...Object.fromEntries(LOGINS.map((l, i) => [`Logins__${i}__Secret`, secrets[l]]))},
    readyHeaders: {Authorization: `Bearer ${tokens.west}`}});

  const doors = {
    psql: psql({port: PORTS.pg, secrets}),
    'psql-refused': psql({port: PORTS.pg, secrets, run: runRefused}),
    redis: redisCli({port: PORTS.redis, crt: cert.crt, secrets}),
    grpc: grpcurl({port: PORTS.grpc, tokens}),
    // The whole answer comes back; `refusal` is the first error's message.
    graphql: async (user, query) => {
      const r = await fetch(host.graphql, {method: 'POST', headers: {'Content-Type': 'application/json', Authorization: `Bearer ${tokens[user]}`}, body: JSON.stringify({query})});
      const answer = await r.json();
      return {cmd: query, data: answer.data, refusal: answer.errors?.[0]?.message, code: answer.errors?.[0]?.extensions?.code};
    },
  };
  // One action per door, asked as west.
  for (const [door, ask] of Object.entries(doors)) stage.actions[door] = ({command}) => ask('west', command);
  stage.actions.tables = tables;
  // SQL Server itself, asked while the film runs.
  stage.actions.sqlcmd = ({command}) => ({cmd: command, out: db.sql(`SET NOCOUNT ON;\n${command}\nGO\n`).replace(/\r/g, '').trim().replace(/\t/g, '  ')});

  stage.routes['/rules'] = async () => ({body: rulesPage(tables())});
  stage.routes['/tools'] = async () => ({body: toolsPage({email: tables().customers.rows[0][2]})});
  stage.routes['/grpc-orders'] = async () => ({body: ordersPage('grpc', tables())});
  stage.routes['/redis-orders'] = async () => ({body: ordersPage('redis', tables())});
  for (const [route, page] of Object.entries(DOOR_PAGES)) stage.routes[route] = async () => ({body: page()});

  // The host's own appsettings.json: the parts this film is about.
  const settings = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
  if (String(settings.BifrostQL.Metadata) !== String(RULES) || settings.ConnectionStrings.bifrost !== db.conn) throw new Error("the host's appsettings.json is not the film's");
  Object.assign(stage.state, {rules: settings.BifrostQL.Metadata, logins: settings.Logins, redis: PORTS.redis});
  stage.serveFrame(PORTS.frame, {main: '/tools', title: 'Shop'});
});
