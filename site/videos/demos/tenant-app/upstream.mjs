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
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream, signedIn, HOST_PROJECT} from '../../stage/stage.mjs';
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
  // The two people, each carrying their tenant in their token.
  const [OAK, BLUE] = TENANTS;
  const tenant = (t) => ({tenant: String(t.id), company: t.name});
  const people = signedIn({issuer: 'fieldstone-dev', audience: 'fieldstone-app', people: {
    ana: {name: 'Ana', claims: tenant(OAK)},
    ben: {name: 'Ben', claims: tenant(BLUE)},
  }});

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  await stage.startVite('app', {config: path.join(APP, 'vite.config.mjs'), port: PORTS.app,
    env: {BIFROST_REPO: REPO, BIFROST_HOST: `http://127.0.0.1:${PORTS.host}`, VITE_FIELDSTONE_TOKENS: JSON.stringify(people.tokens)}});

  let hostFile = null;
  let hostLine = '';
  stage.actions['start-host'] = async () => {
    const h = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA,
      ...people.host, readyHeaders: people.headers.ana, project: HOST_PROJECT});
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

  stage.consoleActions({db, graphql: `http://127.0.0.1:${PORTS.host}/graphql`, people});

  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Fieldstone'});
});
