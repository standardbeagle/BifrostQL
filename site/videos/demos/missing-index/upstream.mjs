// Upstream for missing-index: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the desktop UI, creates the Shop database (the
// quickstart's four tables, grown to a million orders by db/grow.sql) and
// starts `bifrostui --headless` on it, with its bridge on loopback HTTP.
//
// Routes: /console (the stage's console page: what SQL Server read).
// Actions: sql-reads (runs a query with SET STATISTICS IO ON and answers the
// pages each table was read for), sql-rows (a SELECT), workload (the same
// query a few times, as the shop's page sends it).
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream} from '../../stage/stage.mjs';
import {consolePage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5371), ui: 5372};

await runUpstream('missing-index', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: ['src/BifrostQL.UI'], spa: true});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'grow.sql')]});
  fs.rmSync(path.dirname(stage.vaultPath('ui')), {recursive: true, force: true});
  const ui = await stage.startUi('ui', {db, port: PORTS.ui, connect: true, httpBridge: true});
  stage.state.db = {name: db.name, ui: ui.url};

  stage.routes['/console'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.actions['sql-reads'] = async ({sql}) => {
    const out = db.sql(`SET NOCOUNT ON; SET STATISTICS IO ON;\n${sql}\nGO\n`);
    const reads = [...out.matchAll(/Table '(\w+)'\. Scan count \d+, logical reads (\d+)/g)]
      .filter(([, t]) => !/^Work/.test(t)).map(([, t, n]) => ({table: t, n: Number(n)}));
    if (reads.length !== 3) throw new Error(`three tables read, got ${JSON.stringify(reads)}`);
    const total = reads.reduce((a, r) => a + r.n, 0), f = (n) => n.toLocaleString('en-US');
    const row = (table, n) => ({table, 'pages read': f(n), 'MB (8 KB a page)': (n * 8 / 1024).toFixed(1)});
    return {total, columns: Object.keys(row('', 0)),
      rows: [row('all three', total), ...reads.sort((a, b) => b.n - a.n).map((r) => row(r.table, r.n))]};
  };
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+/i, '').split(/\s+FROM\s+/i)[0].split(/,(?![^(]*\))/).map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const rows = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  stage.actions['workload'] = async ({sql, times}) => {
    for (let i = 0; i < times; i++) db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    return {times};
  };

  stage.serveFrame(PORTS.frame, {main: '/console', side: `${ui.url}/`, title: 'Shop', solo: true});
});
