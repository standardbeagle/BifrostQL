// Upstream for build-from-legacy-db: the engine spawns this, waits for the
// frame page on PORT, records, then SIGTERMs it.
//
// Off camera it builds the host, the desktop UI and its SPA, creates a SQL
// Server database on the shared test container, seeds the Hartwell legacy
// schema, copies the demo web app to the take's work dir and starts its Vite
// dev server. Everything the film shows starting (the desktop UI, the
// BifrostQL host, the host restart after the metadata edit) starts ON camera
// through the actions below, so the timings on screen are real.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {schemaPage, sqlServerSchema} from '../../stage/schema-page.mjs';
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
  'dbo.tblStock { policy-actions: read,create,update,delete; policy-write-deny: ReorderPt; soft-delete: DeletedDt }',
];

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

  // The web app's working copy: the shell only; the assistant's files land in it during the take.
  fs.rmSync(APP, {recursive: true, force: true});
  fs.cpSync(path.join(here, 'app'), APP, {recursive: true, filter: (p) => !p.includes(`${path.sep}assistant`)});
  await stage.startVite('app', {config: path.join(APP, 'vite.config.mjs'), port: PORTS.app,
    env: {BIFROST_REPO: REPO, BIFROST_HOST: `http://127.0.0.1:${PORTS.host}`}});

  // The operator's first run: save the server in the UI's vault, start the UI,
  // connect from its welcome screen (the take clicks that).
  stage.actions['start-ui'] = async () => {
    const saved = stage.vaultAdd('ui', {db, name: 'HartwellOps'});
    const ui = await stage.startUi('ui', {db, port: PORTS.ui, connect: false});
    return {url: ui.url, readyMs: ui.readyMs, vaultMs: saved.ms,
      // The take's database name is a long test-sweep name; the lane shows it elided.
      vaultCommand: saved.command.replace(db.name, `bft_…_hartwellops`), command: `bifrostui --headless --port ${PORTS.ui}`};
  };
  stage.actions['start-host'] = async () => {
    const h = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: []});
    return {url: h.url, readyMs: h.readyMs, command: h.command, appsettings: fs.readFileSync(h.appsettings, 'utf8')};
  };
  stage.actions['metadata'] = async () => {
    const h = await stage.restartHost('host', {metadata: METADATA});
    return {readyMs: h.readyMs, appsettings: fs.readFileSync(h.appsettings, 'utf8')};
  };
  // The assistant's files, written into the running app (Vite hot-reloads them).
  stage.actions['write-screen'] = async () => {
    const out = [];
    for (const f of ['InventoryScreen.tsx', 'App.tsx']) {
      const text = fs.readFileSync(path.join(here, 'app', 'assistant', f), 'utf8');
      fs.writeFileSync(path.join(APP, 'src', f), text);
      out.push({file: `src/${f}`, lines: text.split('\n').length});
    }
    return {files: out};
  };
  stage.actions['sql'] = async ({sql}) => ({out: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`)});
  stage.actions['graphql-ui'] = async ({query}) => {
    const r = await fetch(`http://127.0.0.1:${PORTS.ui}/graphql`, {method: 'POST', headers: {'Content-Type': 'application/json'},
      body: JSON.stringify({query})});
    return r.json();
  };

  stage.serveFrame(PORTS.frame, {main: '/legacy', title: 'HartwellOps'});
});
