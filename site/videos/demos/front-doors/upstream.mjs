// Upstream for front-doors: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the film's host (hosts/FrontDoorsHost: GraphQL and OData
// over HTTP, plus the Postgres and Redis listeners), creates the Shop database
// from the quickstart film's shop.sql, and makes this take's certificate, token
// key and login secrets. The secrets reach the host and the clients only
// through their environment or stdin, never a file, an argument or the screen.
//
// The doors are the real clients, one process per command:
//   psql       the runner's own psql, over TLS
//   redis-cli  from the redis:7-alpine image, on the runner's network, over TLS
//   curl       the OData feed over HTTPS, HTTP Basic (the password read from stdin)
//   graphql    a POST with the login's bearer token
// A command shows as a person signed in would type it: TLS and
// login options left off, the address the real one, everything it printed left as it was.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync, spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {REPO, devToken, gql, runUpstream} from '../../stage/stage.mjs';
import {consolePage, rulePage, settingsPage, sourcePage} from '../../stage/console-page.mjs';
import {doorsPage} from './doors-page.mjs';

// Indented JSON, one-field objects and closing brackets on one line, so that a nested answer fits its pane.
const pretty = (v) => JSON.stringify(v, null, 2).replace(/\{\s*("[^"]+": (?:"[^"]*"|[\w.-]+))\s*\}/g, '{ $1 }').replace(/([}\]])\n\s*(?=[}\]])/g, '$1 ');

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5351), host: 5353, https: 5354, pg: 5434, redis: 6391};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/FrontDoorsHost';
const TENANT_RULE = 'dbo.orders { tenant-filter: region }';
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)
const LOGINS = ['west', 'east'];
const REDIS_IMAGE = 'redis:7-alpine';

await runUpstream('front-doors', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});

  const certDir = path.join(WORK, 'cert');
  fs.mkdirSync(certDir, {recursive: true});
  const pfxPassword = crypto.randomBytes(16).toString('hex');
  const [key, crt, pfx] = ['doors.key', 'doors.crt', 'doors.pfx'].map((f) => path.join(certDir, f));
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=localhost',
    '-addext', 'subjectAltName=DNS:localhost,IP:127.0.0.1', '-keyout', key, '-out', crt], {stdio: 'ignore'});
  execFileSync('openssl', ['pkcs12', '-export', '-inkey', key, '-in', crt, '-out', pfx, '-passout', 'env:PFX_PASSWORD'],
    {stdio: 'ignore', env: {...process.env, PFX_PASSWORD: pfxPassword}});

  const secrets = Object.fromEntries(LOGINS.map((l) => [l, crypto.randomBytes(18).toString('base64url')]));
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const headers = Object.fromEntries(LOGINS.map((l) => [l, {Authorization: `Bearer ${devToken({sub: l, issuer: bearer.Issuer,
    audience: bearer.Audience, key: signingKey, claims: {[TENANT_CLAIM]: l}})}`}]));

  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [TENANT_RULE], project: HOST,
    ports: [PORTS.https, PORTS.pg, PORTS.redis],
    settings: {
      BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}, PgPort: PORTS.pg, RedisPort: PORTS.redis,
      OData: {Enabled: true},
      Kestrel: {Endpoints: {Https: {Url: `https://127.0.0.1:${PORTS.https}`, Certificate: {Path: pfx}}}},
      Certificate: {Path: pfx}, Logins: LOGINS.map((l) => ({User: l, Tenant: l})),
    },
    env: {JwtSettings__Bearer__SigningKey: signingKey, Certificate__Password: pfxPassword, Kestrel__Endpoints__Https__Certificate__Password: pfxPassword,
      ...Object.fromEntries(LOGINS.map((l, i) => [`Logins__${i}__Secret`, secrets[l]]))},
    readyHeaders: headers.west});

  // One command through one door: {cmd, out} as the client printed it.
  const run = (cmd, bin, args, {env = {}, input} = {}) => {
    const r = spawnSync(bin, args, {encoding: 'utf8', input, timeout: 20000, env: {...process.env, ...env}});
    if (r.status !== 0) throw new Error(`${cmd}: exit ${r.status} ${(r.stderr || r.error?.message || '').slice(0, 400)}`);
    return {cmd, out: r.stdout.replace(/\s+$/, '')};
  };
  const odata = `https://localhost:${PORTS.https}/odata`;
  const doors = {
    psql: (user, sql) => run(sql, 'psql',
      [`host=127.0.0.1 port=${PORTS.pg} user=${user} dbname=bifrost sslmode=require`, '-X', '-P', 'pager=off', '-c', sql],
      {env: {PGPASSWORD: secrets[user]}}),
    redis: (user, command) => run(command, 'docker',
      ['run', '--rm', '-i', '--network', 'host', '-e', 'REDISCLI_AUTH', '-v', `${crt}:/doors.crt:ro`, REDIS_IMAGE,
        'redis-cli', '--no-raw', '--tls', '--cacert', '/doors.crt', '-h', '127.0.0.1', '-p', String(PORTS.redis), '--user', user, ...command.split(' ')],
      {env: {REDISCLI_AUTH: secrets[user]}}),
    odata: (user, query) => {
      const r = run(`curl -u ${user} '${odata}/${query}'`, 'curl',
        ['-sS', '--fail-with-body', '--cacert', crt, '-K', '-', `${odata}/${query}`], {input: `user = "${user}:${secrets[user]}"\n`});
      return {...r, rows: JSON.parse(r.out).value};
    },
    graphql: async (user, query) => {
      const data = await gql(host.graphql, query, undefined, headers[user]);
      return {cmd: query, data, out: pretty({data})};
    },
  };
  stage.actions.door = ({door, user, command}) => doors[door](user, command);
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+/i, '').split(/\s+FROM\s+/i)[0].split(',').map((c) => c.trim());
    const rows = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  spawnSync('docker', ['image', 'inspect', REDIS_IMAGE], {stdio: 'ignore'}).status === 0 || execFileSync('docker', ['pull', '-q', REDIS_IMAGE]);

  stage.routes['/doors'] = async () => ({body: doorsPage({redis: `127.0.0.1:${PORTS.redis}`})});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/rule'] = async () => {
    const line = JSON.parse(fs.readFileSync(host.appsettings, 'utf8')).BifrostQL.Metadata.find((m) => m === TENANT_RULE);
    if (!line) throw new Error(`the host's appsettings.json has no ${TENANT_RULE}`);
    return {body: rulePage('appsettings.json', 'the BifrostQL host', line)};
  };
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8');
  const lineOf = (needle) => program.split('\n').findIndex((l) => l.includes(needle)) + 1;
  const [from, to] = [lineOf('AddBifrostPgwire('), lineOf('AddSingleton<IODataBasicCredentialStore>')];
  if (!from || !to) throw new Error('Program.cs no longer has the lines the film shows');
  stage.routes['/program'] = async () => ({body: sourcePage('Program.cs', 'the host', program, [[from, to]],
    {size: 25, mark: ['AddBifrostPgwire(', 'AddBifrostResp(', 'new Logins(']})});

  // OData is a setting, not a line of code: the section as the host reads it.
  stage.routes['/odata-setting'] = async () => ({body: settingsPage('appsettings.json', 'the BifrostQL host',
    {OData: JSON.parse(fs.readFileSync(host.appsettings, 'utf8')).OData}, {size: 34, mark: ['Enabled']})});

  stage.state.odata = odata;
  stage.serveFrame(PORTS.frame, {main: '/doors', title: 'Shop'});
});
