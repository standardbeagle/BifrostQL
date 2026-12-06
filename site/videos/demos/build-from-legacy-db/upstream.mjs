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
//
// The host runs with auth on: JwtSettings:Bearer with a development signing
// key made for this take (the shipped bearer path; production uses an
// Authority). Two people get tokens: Dana in the warehouse (role warehouse),
// whose token the web screen and the console's first requests carry, and Sam
// in Purchasing (role purchasing).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream, devToken} from '../../stage/stage.mjs';
import {schemaPage, sqlServerSchema} from '../../stage/schema-page.mjs';
import {consolePage, settingsPage, sourcePage, clipPage, diagramPage, beforeAfterPage, terminalPage} from '../../stage/console-page.mjs';
import {seedSql} from './db/seed.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5321), ui: 5322, host: 5323, app: 5324};
export const WORK = path.join(here, 'out', '.work', 'stage');
const APP = path.join(WORK, 'app');

// The metadata the host starts with, as it appears in its appsettings.json.
// The film adds RULE on camera (and restarts the host).
export const METADATA = [
  'dbo.tblStock.WhseCode { label: Warehouse }',
  'dbo.tblStock.ItemNo { label: Item }',
  'dbo.tblStock.BinLoc { label: Bin }',
  'dbo.tblStock.QtyOnHand { label: On hand }',
  'dbo.tblStock.ReorderPt { label: Reorder at }',
  'dbo.tblStock.LastCountDt { label: Last count }',
  // A table with any policy key lists its actions: without policy-actions a
  // policy key alone would leave tblStock with no allowed action (hidden).
  'dbo.tblStock { policy-actions: read,update }',
  'dbo.tblStock { soft-delete: DeletedDt }',
];
// The legacy app's hard-coded rule ("only Purchasing"), as one metadata line:
// only a caller holding the purchasing grant may write ReorderPt.
export const RULE = 'dbo.tblStock.ReorderPt { write-requires: purchasing }';
// The line the film points at on the settings page.
export const MARKED = [RULE];

let hostSettings, danaHeaders, samHeaders;
await runUpstream('build-from-legacy-db', WORK, async (stage) => {
  stage.build({projects: ['src/BifrostQL.Host', 'src/BifrostQL.UI'], spa: true});

  // The database the viewer reads as "Hartwell" (the legacy app's status bar
  // says the same): a fixed name, dropped first if a crashed take left it.
  const db = stage.database('sqlserver', 'hartwell', {name: 'Hartwell',
    schema: [path.join(here, 'db', 'schema.sql')],
    seed: [seedSql],
  });
  const report = sqlServerSchema(db);
  stage.state.db = {name: db.name, display: db.display, rows: report.totalRows, tables: report.tables.length, foreignKeys: report.foreignKeys};
  stage.routes['/legacy'] = async () => ({body: schemaPage(sqlServerSchema(db), {
    title: 'Hartwell', kicker: 'order entry · inventory · since 2010',
    order: ['tblCustomer', 'tblOrderHdr', 'tblOrderLine', 'tblItem', 'tblStock', 'tblWarehouse'],
  })});

  // The web app's working copy (Vite writes its cache next to it).
  fs.rmSync(APP, {recursive: true, force: true});
  fs.cpSync(path.join(here, 'app'), APP, {recursive: true});
  // The host's bearer settings and the two people's tokens.
  const bearer = {Issuer: 'hartwell-dev', Audience: 'hartwell-inventory', SigningKey: crypto.randomBytes(32).toString('hex')};
  const token = (sub, name, roles) => devToken({sub, name, roles, issuer: bearer.Issuer, audience: bearer.Audience, key: bearer.SigningKey});
  const DANA = token('dana', 'Dana', ['warehouse']);
  const SAM = token('sam', 'Sam', ['purchasing']);
  hostSettings = {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer}};
  danaHeaders = {Authorization: `Bearer ${DANA}`};
  samHeaders = {Authorization: `Bearer ${SAM}`};
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/terminal'] = async () => ({body: terminalPage('Terminal')});
  await stage.startVite('app', {config: path.join(APP, 'vite.config.mjs'), port: PORTS.app,
    // The screen is Dana's: it sends her token (the app's login is out of frame).
    env: {BIFROST_REPO: REPO, BIFROST_HOST: `http://127.0.0.1:${PORTS.host}`, VITE_HARTWELL_TOKEN: DANA}});

  // One command: the desktop UI on the connection string (it opens on that
  // database). The terminal shows the string cut after the database name;
  // the rest holds the password.
  const uiCommand = `bifrostui "${db.conn.split(';').slice(0, 2).join(';')};…" --headless --port ${PORTS.ui}`;
  stage.actions['ui-command'] = async () => ({command: uiCommand});
  stage.actions['start-ui'] = async () => {
    const ui = await stage.startUi('ui', {db, port: PORTS.ui, connect: true});
    return {url: ui.url, readyMs: ui.readyMs, command: uiCommand};
  };
  // The deployable host, started once with the metadata the film points at.
  let hostFile = null;
  let hostLine = '';
  const hostUp = (h, verb) => {
    hostFile = h.appsettings;
    // The command as run (the content root is the take's work dir), and its ready time.
    hostLine = `$ dotnet BifrostQL.Host.dll --urls ${h.url}  ✓ ${verb} in ${(h.readyMs / 1000).toFixed(1)} s`;
    return {url: h.url, readyMs: h.readyMs, command: h.command, line: hostLine};
  };
  stage.actions['start-host'] = async () =>
    hostUp(await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA,
      settings: hostSettings, readyHeaders: danaHeaders}), 'ready');
  // The rule goes in the file and the host restarts on it: no build.
  stage.actions['add-rule'] = async () => {
    return hostUp(await stage.restartHost('host', {metadata: [...METADATA, RULE]}), 'restarted');
  };
  // The metadata in the host's appsettings.json, as it is on disk (the
  // connection string and the host's other settings sit around it in the file).
  // ?run=0 leaves the run line empty; the film sets it (window.setRun) once
  // the new line has typed in, so the restart is never reported before it.
  stage.routes['/settings'] = async (u) => ({body: settingsPage('appsettings.json', 'BifrostQL:Metadata',
    {Metadata: JSON.parse(fs.readFileSync(hostFile, 'utf8')).BifrostQL.Metadata},
    {mark: MARKED, fresh: RULE, footer: u.searchParams.get('run') === '0' ? '' : hostLine, runSlot: true, size: 17})});
  // The web screen's data layer: the hook calls in its source, line numbers real.
  stage.routes['/source'] = async () => ({body: sourcePage('InventoryScreen.tsx', 'the web screen · @bifrostql/react',
    fs.readFileSync(path.join(APP, 'src', 'InventoryScreen.tsx'), 'utf8'), [[15, 16], [25, 27]],
    {mark: ["m.key === 'label'", 'c.writable']})});
  // The legacy desktop app (a sample, legacy-app/): the clip recorded running
  // on Windows (legacy-app/record.ps1), played at real speed, and the rule in
  // its source, read from disk.
  const clip = path.join(here, 'out', 'clips', 'legacy-app.webm');
  if (!fs.existsSync(clip)) throw new Error(`${clip} is missing: record it with legacy-app/record.ps1`);
  stage.routes['/clips/legacy-app.webm'] = async () => ({type: 'video/webm', body: fs.readFileSync(clip)});
  stage.routes['/legacy-app'] = async () => ({body: clipPage('/clips/legacy-app.webm', {chip: 'Hartwell Inventory · a sample app, recorded running on Windows'})});
  const legacySrc = fs.readFileSync(path.join(here, 'legacy-app', 'StockEditForm.cs'), 'utf8');
  const lineOf = (needle) => legacySrc.split('\n').findIndex((l) => l.includes(needle)) + 1;
  stage.routes['/legacy-source'] = async () => ({body: sourcePage('StockEditForm.cs', 'Hartwell Inventory · the edit dialog (a sample app)',
    legacySrc, [[lineOf('void btnOK_Click'), lineOf('void btnOK_Click') + 9]],
    {mark: ['if (txtReorderPt.Text']})});
  // Before / after: the legacy `if` block as it is in the sample's source, and
  // the write-requires line as it is in the running host's appsettings.json.
  stage.routes['/rule'] = async () => {
    const meta = JSON.parse(fs.readFileSync(hostFile, 'utf8')).BifrostQL.Metadata;
    const line = Object.values(meta).find((m) => m === RULE);
    if (!line) throw new Error('the host has no write-requires rule');
    const from = lineOf('if (txtReorderPt.Text');
    const src = legacySrc.split('\n').map((l) => l.replace(/\r$/, ''));
    const block = src.slice(from - 1, from + 5);
    const indent = Math.min(...block.filter((l) => l.trim()).map((l) => l.match(/^ */)[0].length));
    return {body: beforeAfterPage({
      before: {file: 'StockEditForm.cs', sub: 'the desktop app', caption: 'an if in one dialog, on every desk',
        lines: block.map((text, i) => ({n: from + i, text: text.slice(indent)}))},
      after: {file: 'appsettings.json', sub: 'the BifrostQL host', caption: 'one line, for every client of the host', line},
    })};
  };
  // One database, two front ends: drawn from what this take started.
  stage.routes['/diagram'] = async () => ({body: diagramPage(stage.state, db.name)});
  stage.actions['sql'] = async ({sql}) => ({out: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`)});
  // A SELECT for the console: rows keyed by the select list's column names.
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+/i, '').split(/\s+FROM\s+/i)[0].split(',').map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const out = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    const rows = out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  const graphql = (port, headers = {}) => async ({query}) => (await fetch(`http://127.0.0.1:${port}/graphql`, {method: 'POST',
    headers: {'Content-Type': 'application/json', ...headers}, body: JSON.stringify({query})})).json();
  stage.actions['graphql-ui'] = graphql(PORTS.ui);
  // The host as Dana (no purchasing role) and as Sam (role purchasing).
  stage.actions['graphql-host'] = graphql(PORTS.host, danaHeaders);
  stage.actions['graphql-host-purchasing'] = graphql(PORTS.host, samHeaders);

  stage.serveFrame(PORTS.frame, {main: '/legacy-app', title: 'Hartwell'});
});
