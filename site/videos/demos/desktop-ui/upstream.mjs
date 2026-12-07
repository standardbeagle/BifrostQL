// Upstream for desktop-ui: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// Off camera it builds the desktop UI (src/BifrostQL.UI and its SPA), creates
// the Larkspur SQL Server database on the shared test container (a fixed
// name: the editor shows it) and starts `bifrostui "<connection>" --headless`
// on loopback before the frame page is served, so the take opens on the
// editor, full frame, with the measured ready time in its state. The SQL console,
// query builder and form builder run over the desktop bridge; headless, the
// UI serves that bridge on loopback HTTP (--enable-http-bridge), bound to
// 127.0.0.1 and torn down with the take.
//
// The column labels are metadata (LABELS), handed to the UI as
// BifrostQL__Metadata__N; the money columns are SQL Server MONEY.
//
// Routes: /console (the stage's console page, for SQL beside the editor).
// Actions: sql (a statement), sql-rows (a SELECT, rows by column name),
// sql-update.
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {consolePage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5351), ui: 5352};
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
  const ui = await stage.startUi('ui', {db, port: PORTS.ui, connect: true, httpBridge: true, metadata: LABELS});
  stage.state.db = {name: db.name, ui: ui.url, readyMs: ui.readyMs, labels: LABELS,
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

  // The take opens on the editor alone; the console joins it later as #main.
  stage.serveFrame(PORTS.frame, {main: '/console', side: `${ui.url}/salesOrder`, solo: true, title: 'Larkspur'});
});
