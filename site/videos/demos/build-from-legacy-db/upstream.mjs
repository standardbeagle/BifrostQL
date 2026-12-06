// Upstream for build-from-legacy-db: the engine spawns this, waits for the
// frame page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the host, the desktop UI and its SPA, creates a SQL
// Server database on the shared test container, seeds the Hartwell legacy
// schema, copies the demo web app to the take's work dir and starts its Vite
// dev server. Everything the film shows starting (the desktop UI, the
// BifrostQL host with its metadata) starts ON camera through the actions
// below, so the timings on screen are real. The console page sends its
// requests through the actions too: GraphQL to the UI or the host, SQL to the
// database.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {schemaPage, sqlServerSchema} from '../../stage/schema-page.mjs';
import {consolePage, settingsPage, sourcePage} from '../../stage/console-page.mjs';
import {seedSql} from './db/seed.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5321), ui: 5322, host: 5323, app: 5324};
export const WORK = path.join(here, 'out', '.work', 'stage');
const APP = path.join(WORK, 'app');

// The metadata the film adds, as it appears in the host's appsettings.json.
export const METADATA = [
  'dbo.tblStock.WhseCode { label: Warehouse }',
  'dbo.tblStock.ItemNo { label: Item }',
  'dbo.tblStock.BinLoc { label: Bin }',
  'dbo.tblStock.QtyOnHand { label: On hand }',
  'dbo.tblStock.ReorderPt { label: Reorder at }',
  'dbo.tblStock.LastCountDt { label: Last count }',
  // A table with any policy key lists its actions: without policy-actions the
  // write-deny alone would leave tblStock with no allowed action (hidden).
  'dbo.tblStock { policy-actions: read,create,update,delete }',
  'dbo.tblStock { policy-write-deny: ReorderPt }',
  'dbo.tblStock { soft-delete: DeletedDt }',
];
// The lines the film points at on the settings page.
export const MARKED = [METADATA[3], METADATA[7], METADATA[8]];

await runUpstream('build-from-legacy-db', WORK, async (stage) => {
  stage.build({projects: ['src/BifrostQL.Host', 'src/BifrostQL.UI'], spa: true});

  const db = stage.database('sqlserver', 'hartwellops', {
    schema: [path.join(here, 'db', 'schema.sql')],
    seed: [seedSql],
  });
  const report = sqlServerSchema(db);
  stage.state.db = {name: db.name, display: db.display, rows: report.totalRows, tables: report.tables.length, foreignKeys: report.foreignKeys};
  stage.routes['/legacy'] = async () => ({body: schemaPage(sqlServerSchema(db), {
    title: 'HartwellOps', kicker: 'order entry · inventory · since 2010',
    order: ['tblCustomer', 'tblOrderHdr', 'tblOrderLine', 'tblItem', 'tblStock', 'tblWarehouse'],
  })});

  // The web app's working copy (Vite writes its cache next to it).
  fs.rmSync(APP, {recursive: true, force: true});
  fs.cpSync(path.join(here, 'app'), APP, {recursive: true});
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  await stage.startVite('app', {config: path.join(APP, 'vite.config.mjs'), port: PORTS.app,
    env: {BIFROST_REPO: REPO, BIFROST_HOST: `http://127.0.0.1:${PORTS.host}`}});

  // One command: the desktop UI on the connection string (it opens on that
  // database). The lane shows the string cut after the database name, which
  // is a long test-sweep name, elided; the rest holds the password.
  stage.actions['start-ui'] = async () => {
    const ui = await stage.startUi('ui', {db, port: PORTS.ui, connect: true});
    const shown = db.conn.split(';').slice(0, 2).join(';').replace(db.name, 'bft_…_hartwellops');
    return {url: ui.url, readyMs: ui.readyMs, command: `bifrostui "${shown};…" --headless --port ${PORTS.ui}`};
  };
  // The deployable host, started once with the metadata the film points at.
  let hostFile = null;
  let hostLine = '';
  stage.actions['start-host'] = async () => {
    const h = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA});
    hostFile = h.appsettings;
    // The command as run (the content root is the take's work dir), and its ready time.
    hostLine = `$ dotnet BifrostQL.Host.dll --urls ${h.url}  ✓ ready in ${(h.readyMs / 1000).toFixed(1)} s`;
    return {url: h.url, readyMs: h.readyMs, command: h.command};
  };
  // The metadata in the host's appsettings.json, as it is on disk (the
  // connection string and the host's other settings sit around it in the file).
  stage.routes['/settings'] = async () => ({body: settingsPage('appsettings.json', 'BifrostQL:Metadata',
    {Metadata: JSON.parse(fs.readFileSync(hostFile, 'utf8')).BifrostQL.Metadata}, {mark: MARKED, footer: hostLine, size: 15})});
  // The web screen's data layer: the hook calls in its source, line numbers real.
  stage.routes['/source'] = async () => ({body: sourcePage('InventoryScreen.tsx', 'the web screen · @bifrostql/react',
    fs.readFileSync(path.join(APP, 'src', 'InventoryScreen.tsx'), 'utf8'), [[15, 16], [25, 27], [35, 38], [45, 46]],
    {mark: ["m.key === 'label'", 'c.writable']})});
  stage.actions['sql'] = async ({sql}) => ({out: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`)});
  // A SELECT for the console: rows keyed by the select list's column names.
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+/i, '').split(/\s+FROM\s+/i)[0].split(',').map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const out = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    const rows = out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  const graphql = (port) => async ({query}) => (await fetch(`http://127.0.0.1:${port}/graphql`, {method: 'POST',
    headers: {'Content-Type': 'application/json'}, body: JSON.stringify({query})})).json();
  stage.actions['graphql-ui'] = graphql(PORTS.ui);
  stage.actions['graphql-host'] = graphql(PORTS.host);

  stage.serveFrame(PORTS.frame, {main: '/legacy', title: 'HartwellOps'});
});
