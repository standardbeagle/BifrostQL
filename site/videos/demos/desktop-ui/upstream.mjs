// Upstream for desktop-ui: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// Off camera it builds the desktop UI (src/BifrostQL.UI and its SPA), creates
// the Larkspur SQL Server database on the shared test container (a fixed
// name: the editor shows it), saves it in the owner's vault as "Larkspur" the
// way an operator does (`bifrostui vault add ... --password-stdin`), and
// starts `bifrostui --headless` with no connection: the take opens on the
// app's start screen, where the saved server is one click away, so no
// connection string or credential is ever on camera. A second bifrostui runs
// on a SELECT-only login. The SQL console runs over the desktop bridge;
// headless, the UI serves that bridge on loopback HTTP (--enable-http-bridge),
// bound to 127.0.0.1 and torn down with the take.
//
// The column labels are metadata (LABELS), handed to the UI as
// BifrostQL__Metadata__N; the money columns are SQL Server MONEY.
//
// Routes: /console (the stage's console page, for SQL beside the editor).
// Actions: sql (a statement), sql-rows (a SELECT, rows by column name),
// sql-update.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream, runSql} from '../../stage/stage.mjs';
import {consolePage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5351), ui: 5352, reader: 5353};
// A second login for the take, granted SELECT only: the editor on it is read-only.
export const READER = {user: 'larkspur_viewer', password: 'Viewer!Larkspur2026'};
export const WORK = path.join(here, 'out', '.work', 'stage');

export const LABELS = [
  'dbo.SalesOrder.OrderDate { label: Ordered }',
  'dbo.SalesOrder.CustomerId { label: Customer }',
  'dbo.OrderLine.ProductId { label: Product }',
  'dbo.OrderLine.UnitPrice { label: Unit price }',
  'dbo.Product.UnitPrice { label: Unit price }',
  'dbo.Product.InStock { label: In stock }',
  'dbo.Customer.CreditLimit { label: Credit limit }',
  // On a table, `label` names the column a foreign key shows: an order line's
  // order reads as its number, not the first text column (its status).
  'dbo.SalesOrder { label: OrderId }',
];

await runUpstream('desktop-ui', WORK, async (stage) => {
  stage.build({projects: ['src/BifrostQL.UI'], spa: true});

  const db = stage.database('sqlserver', 'larkspur', {name: 'Larkspur',
    schema: [path.join(here, 'db', 'schema.sql')]});
  const count = (t) => Number(db.sql(`SET NOCOUNT ON;\nSELECT COUNT(*) FROM dbo.${t}\nGO\n`).trim());
  // A fresh vault and saved-object store per take (they live together; a re-run
  // would find "Larkspur" saved, and the take's chart, query, form, report and
  // dashboard names taken).
  for (const id of ['ui', 'reader']) fs.rmSync(path.dirname(stage.vaultPath(id)), {recursive: true, force: true});
  stage.vaultAdd('ui', {db, name: 'Larkspur'});
  const ui = await stage.startUi('ui', {db, port: PORTS.ui, connect: false, httpBridge: true, metadata: LABELS});
  // The viewer login: server-level, so it outlives a dropped Larkspur; reused (its password reset) by the next take.
  runSql('sqlserver', `IF SUSER_ID('${READER.user}') IS NULL CREATE LOGIN [${READER.user}] WITH PASSWORD = '${READER.password}', CHECK_POLICY = OFF\nELSE ALTER LOGIN [${READER.user}] WITH PASSWORD = '${READER.password}'\nGO\n`);
  db.sql(`CREATE USER [${READER.user}] FOR LOGIN [${READER.user}];\nGRANT SELECT TO [${READER.user}];\nGO\n`);
  const readerConn = db.conn.replace(/User Id=[^;]*/i, `User Id=${READER.user}`).replace(/Password=[^;]*/i, `Password=${READER.password}`);
  const reader = await stage.startUi('reader', {db: {conn: readerConn}, port: PORTS.reader, connect: true, httpBridge: true, metadata: LABELS});
  stage.state.db = {name: db.name, ui: ui.url, reader: reader.url, readerUser: READER.user, readyMs: ui.readyMs, labels: LABELS,
    rows: {customers: count('Customer'), orders: count('SalesOrder'), lines: count('OrderLine')}};
  stage.routes['/console'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.actions['sql'] = async ({sql}) => ({out: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`)});
  // A SELECT for the console: rows keyed by the select list's column names.
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+(TOP\s+\d+\s+)?/i, '').split(/\s+FROM\s+/i)[0].split(/,(?![^(]*\))/).map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const out = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    const rows = out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  // An UPDATE run from the console (another app's write): the rows it changed.
  stage.actions['sql-update'] = async ({sql}) => {
    const out = db.sql(`SET NOCOUNT ON;\n${sql}\nSELECT @@ROWCOUNT\nGO\n`).trim().split('\n').pop();
    return {columns: ['rows affected'], rows: [{'rows affected': out.trim()}]};
  };

  // The take opens on the owner's start screen (#side, full frame); the console joins later as #main.
  stage.serveFrame(PORTS.frame, {main: '/console', side: `${ui.url}/`, title: 'Larkspur', solo: true});
});
