// Upstream for tenant-app: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the films' host (hosts/BifrostHost), installs the
// workspace for the demo web app, creates the Fieldstone SQL Server database
// on the shared test container and seeds two tenant companies, copies the web
// app to the take's work dir and starts its Vite dev server. The host starts
// through the actions below, so its ready time is measured. The console sends
// its requests through the actions too: GraphQL to the host as Ana or Ben,
// SQL to the database.
//
// The host runs with auth on: JwtSettings:Bearer with a signing key made for
// this take, read by the host from its environment (never written to a
// file). Each person's token carries their company as a `tenant` claim; the
// metadata names that claim (tenant-context-key) and puts tenant-filter on
// every table with a TenantId column.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream, devToken, HOST_PROJECT} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';
import {seedSql, TENANTS} from './db/seed.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5321), host: 5323, app: 5324};
export const WORK = path.join(here, 'out', '.work', 'stage');
const APP = path.join(WORK, 'app');

// The metadata, as it appears in the host's appsettings.json.
export const TENANT_KEY = ':root { tenant-context-key: tenant }';
export const TENANT_RULE = 'dbo.*|has(TenantId) { tenant-filter: TenantId }';
export const METADATA = [TENANT_RULE, TENANT_KEY];

await runUpstream('tenant-app', WORK, async (stage) => {
  stage.build({projects: [HOST_PROJECT], pnpm: true});

  const db = stage.database('sqlserver', 'fieldstone', {name: 'Fieldstone',
    schema: [path.join(here, 'db', 'schema.sql')],
    seed: [seedSql],
  });
  stage.state.db = {name: db.name, tenants: TENANTS.map((t) => ({id: t.id, name: t.name}))};

  fs.rmSync(APP, {recursive: true, force: true});
  fs.cpSync(path.join(here, 'app'), APP, {recursive: true});
  // The host's bearer settings (the key reaches it only through its
  // environment) and the two people's tokens, each carrying their tenant.
  const bearer = {Issuer: 'fieldstone-dev', Audience: 'fieldstone-app'};
  const devSigningKey = crypto.randomBytes(32).toString('hex');
  const token = (sub, name, t) => devToken({sub, name, issuer: bearer.Issuer, audience: bearer.Audience, key: devSigningKey,
    claims: {tenant: String(t.id), company: t.name}});
  const [OAK, BLUE] = TENANTS;
  const ANA = token('ana', 'Ana', OAK);
  const BEN = token('ben', 'Ben', BLUE);
  const headers = (t) => ({Authorization: `Bearer ${t}`});
  const claimsOf = (t) => JSON.parse(Buffer.from(t.split('.')[1], 'base64url').toString('utf8'));
  stage.actions['claims'] = async () => ({ana: claimsOf(ANA), ben: claimsOf(BEN)});

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  await stage.startVite('app', {config: path.join(APP, 'vite.config.mjs'), port: PORTS.app,
    env: {BIFROST_REPO: REPO, BIFROST_HOST: `http://127.0.0.1:${PORTS.host}`, VITE_FIELDSTONE_TOKENS: JSON.stringify({ana: ANA, ben: BEN})}});

  let hostFile = null;
  let hostLine = '';
  stage.actions['start-host'] = async () => {
    const h = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA,
      settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}},
      env: {JwtSettings__Bearer__SigningKey: devSigningKey}, readyHeaders: headers(ANA), project: HOST_PROJECT});
    hostFile = h.appsettings;
    hostLine = `$ dotnet BifrostHost.dll  ✓ ready in ${(h.readyMs / 1000).toFixed(1)} s`;
    return {url: h.url, readyMs: h.readyMs, line: hostLine};
  };
  // The host's appsettings.json as it is on disk, password masked; the two
  // tenant lines marked. The signing key is not in the file.
  stage.routes['/settings'] = async () => {
    const a = JSON.parse(fs.readFileSync(hostFile, 'utf8'));
    if (a.JwtSettings?.Bearer?.SigningKey) throw new Error('the signing key leaked into the host appsettings.json');
    a.ConnectionStrings.bifrost = a.ConnectionStrings.bifrost.replace(/(Password|Pwd)=[^;]*/i, '$1=•••');
    delete a.Logging;
    delete a.BifrostQL.Path; delete a.BifrostQL.Playground;
    return {body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', a,
      {mark: [TENANT_RULE, TENANT_KEY], footer: hostLine, size: 22, collapse: ['ConnectionStrings', 'JwtSettings']})};
  };

  stage.actions['sql'] = async ({sql}) => ({out: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`)});
  // A SELECT for the console: rows keyed by the select list's column names.
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+(TOP\s+\d+\s+)?/i, '').split(/\s+FROM\s+/i)[0].split(',').map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const out = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    const rows = out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  const graphql = (h) => async ({query}) => (await fetch(`http://127.0.0.1:${PORTS.host}/graphql`, {method: 'POST',
    headers: {'Content-Type': 'application/json', ...h}, body: JSON.stringify({query})})).json();
  stage.actions['graphql-ana'] = graphql(headers(ANA));
  stage.actions['graphql-ben'] = graphql(headers(BEN));

  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Fieldstone'});
});
