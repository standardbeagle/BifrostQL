// Upstream for front-doors: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the film's host (hosts/FrontDoorsHost: GraphQL and OData
// over HTTP, plus the Postgres and Redis listeners), creates the Shop database
// from the quickstart film's shop.sql, and makes this take's certificate, token
// key and login secrets.
//
// The doors are the real clients (stage/doors.mjs): psql, redis-cli and curl,
// one process per command, and for GraphQL a POST with the login's bearer token.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, devToken, gql, runUpstream} from '../../stage/stage.mjs';
import {loginSecrets, odataCurl, psql, psqlTo, redisCli, takeCertificate} from '../../stage/doors.mjs';
import {settingsPage, sourcePage} from '../../stage/console-page.mjs';
import {doorsPage} from './doors-page.mjs';
import {mapPage} from './map-page.mjs';

// Indented JSON, one-field objects and closing brackets on one line, so that a nested answer fits its pane.
const pretty = (v) => JSON.stringify(v, null, 2).replace(/\{\s*("[^"]+": (?:"[^"]*"|[\w.-]+))\s*\}/g, '{ $1 }').replace(/([}\]])\n\s*(?=[}\]])/g, '$1 ');

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5351), host: 5353, https: 5354, pg: 5434, redis: 6391};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/FrontDoorsHost';
const TENANT_RULE = 'dbo.orders { tenant-filter: region }';
const TENANT_CLAIM = 'bifrost:tenant'; // BifrostQL's own tenant claim (LocalAuthClaims.Tenant)
const LOGINS = ['west', 'east'];

await runUpstream('front-doors', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});

  const cert = takeCertificate(path.join(WORK, 'cert'));
  const secrets = loginSecrets(LOGINS);
  const signingKey = crypto.randomBytes(32).toString('hex');
  const bearer = {Issuer: 'shop-dev', Audience: 'shop-api'};
  const headers = Object.fromEntries(LOGINS.map((l) => [l, {Authorization: `Bearer ${devToken({sub: l, issuer: bearer.Issuer,
    audience: bearer.Audience, key: signingKey, claims: {[TENANT_CLAIM]: l}})}`}]));

  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: [TENANT_RULE], project: HOST,
    ports: [PORTS.https, PORTS.pg, PORTS.redis],
    settings: {
      BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}, PgPort: PORTS.pg, RedisPort: PORTS.redis,
      OData: {Enabled: true},
      Kestrel: {Endpoints: {Https: {Url: `https://127.0.0.1:${PORTS.https}`, Certificate: {Path: cert.pfx}}}},
      Certificate: {Path: cert.pfx}, Logins: LOGINS.map((l) => ({User: l, Tenant: l})),
    },
    env: {JwtSettings__Bearer__SigningKey: signingKey, Certificate__Password: cert.password, Kestrel__Endpoints__Https__Certificate__Password: cert.password,
      ...Object.fromEntries(LOGINS.map((l, i) => [`Logins__${i}__Secret`, secrets[l]]))},
    readyHeaders: headers.west});

  const odata = `https://localhost:${PORTS.https}/odata`;
  const doors = {
    psql: psql({port: PORTS.pg, secrets}),
    redis: redisCli({port: PORTS.redis, crt: cert.crt, secrets}),
    odata: odataCurl({url: odata, crt: cert.crt, secrets}),
    graphql: async (user, query) => {
      const data = await gql(host.graphql, query, undefined, headers[user]);
      return {cmd: query, data, out: pretty({data})};
    },
  };
  stage.actions.door = ({door, user, command}) => doors[door](user, command);

  stage.routes['/doors'] = async () => ({body: doorsPage({redis: `127.0.0.1:${PORTS.redis}`})});
  stage.routes['/map'] = async () => ({body: mapPage()});
  // The host's own appsettings.json, the parts this film is about; the password masked.
  stage.routes['/config'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (!file.BifrostQL.Metadata.includes(TENANT_RULE)) throw new Error(`the host's appsettings.json has no ${TENANT_RULE}`);
    if (file.ConnectionStrings.bifrost !== db.conn) throw new Error("the host's connection string is not the Shop database's");
    return {body: settingsPage('appsettings.json', 'the BifrostQL host', {ConnectionStrings: {bifrost: db.display},
      BifrostQL: {Metadata: file.BifrostQL.Metadata}, OData: file.OData, PgPort: file.PgPort, RedisPort: file.RedisPort},
    {size: 25, mark: [db.display, TENANT_RULE, 'Enabled', 'PgPort', 'RedisPort']})};
  };
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8');
  const lineOf = (needle) => program.split('\n').findIndex((l) => l.includes(needle)) + 1;
  const [from, to] = [lineOf('AddBifrostPgwire('), lineOf('AddSingleton<IODataBasicCredentialStore>')];
  if (!from || !to) throw new Error('Program.cs no longer has the lines the film shows');
  stage.routes['/program'] = async () => ({body: sourcePage('Program.cs', 'the host', program, [[from, to]],
    {size: 25, mark: ['AddBifrostPgwire(', 'AddBifrostResp(', 'new Logins(']})});

  stage.state.odata = odata;
  stage.state.psql = `psql "${psqlTo(PORTS.pg, 'west')}"`; // its password is in PGPASSWORD
  stage.serveFrame(PORTS.frame, {main: '/map', title: 'Shop'});
});
