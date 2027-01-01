// Upstream for odata-live: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// Excel can't run here, so its parts are clips of the real program, recorded on
// Windows by excel/take.ps1 against excel/host.mjs: the same host, settings and
// rows this stage starts. The take asks this stage's own feed for the orders
// each clip shows, so a clip that no longer matches the product stops the film.
import {execFileSync} from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {devToken, runUpstream} from '../../stage/stage.mjs';
import {loginSecrets, takeCertificate} from '../../stage/doors.mjs';
import {clipPage, codePage, settingsPage, terminalPage} from '../../stage/console-page.mjs';
import {tablePage} from '../grafana-postgres/pages.mjs';
import {chainPage, copyPage} from './pages.mjs';
import {hostOptions, NEW_ORDER, RULE} from './excel/shop-host.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
// The host's port is the one in Excel's clips, so every address in the film is the same.
const PORTS = {frame: Number(process.env.PORT || 5461), host: 5000, pg: 5464, redis: 5465};
const WORK = path.join(here, 'out', '.work', 'stage');
const CLIPS = ['connect', 'signin', 'orders', 'refresh', 'east'];
const COLUMNS = ['id', 'customer_id', 'region', 'status'];

await runUpstream('odata-live', WORK, async (stage) => {
  stage.build({projects: ['site/videos/hosts/FrontDoorsHost']});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});
  const rows = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));
  const secrets = loginSecrets(['west', 'east']);
  const host = await stage.startHost('host', hostOptions({db, ports: PORTS, secrets, cert: takeCertificate(path.join(WORK, 'cert')), key: crypto.randomBytes(32).toString('hex'), devToken}));

  // The ids a login's feed answers, asked as Excel asks.
  stage.actions.feed = async ({login}) => {
    const r = await fetch(`http://127.0.0.1:${PORTS.host}/odata/orders?$select=id%2Ccustomer_id%2Cregion%2Cstatus`,
      {headers: {Authorization: `Basic ${Buffer.from(`${login}:${secrets[login]}`).toString('base64')}`}});
    if (!r.ok) throw new Error(`the feed answers ${login} with ${r.status}`);
    return {ids: (await r.json()).value.map((o) => o.id)};
  };
  // What the feed answers a write: curl's own status line.
  stage.actions.delete = () => {
    const url = `http://localhost:${PORTS.host}/odata/orders`;
    return {cmd: `curl -i -u west -X DELETE ${url}`, out: execFileSync('curl', ['-s', '-i', '-K', '-', '-X', 'DELETE', url], {encoding: 'utf8', input: `user = "west:${secrets.west}"\n`}).split(/\r?\n/)[0]};
  };
  // The order lands in SQL Server itself; no BifrostQL surface is involved.
  stage.actions['new-order'] = () => ({insert: NEW_ORDER, inserted: db.sql(`${NEW_ORDER}\nGO\n`).trim()});

  // What SQL Server ran for the feed's last request on orders, by its own statistics.
  stage.routes['/ran'] = async () => {
    const [[sql, value] = ['', '']] = rows(`SELECT TOP 1 REPLACE(REPLACE(t.text, CHAR(13), ' '), CHAR(10), ' '),
  CAST(p.query_plan AS xml).value('declare default element namespace "http://schemas.microsoft.com/sqlserver/2004/07/showplan"; (//ParameterList/ColumnReference[@Column="@p0"]/@ParameterCompiledValue)[1]', 'nvarchar(50)')
FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) a
CROSS APPLY sys.dm_exec_text_query_plan(s.plan_handle, 0, -1) p
WHERE a.attribute = 'dbid' AND a.value = DB_ID() AND t.text LIKE '%[[]orders]%' AND t.text LIKE '%@p0%' AND t.text NOT LIKE '%dm_exec_query_stats%'
ORDER BY s.last_execution_time DESC;`);
    console.log('ran', sql, '| @p0 =', value);
    if (value !== "N'west'") throw new Error(`the plan's @p0 is ${value}, not west`);
    if (!/WHERE.*\[region\] = @p\d/.test(sql)) throw new Error(`SQL Server's statement has no filter on region: ${sql}`);
    const lines = sql.replace(/^\(@p.*?\)(?=SELECT)/, '').split(/\s+(?=(?:FROM|WHERE|ORDER BY|OFFSET)\b)/);
    lines.push('', `@p0 = ${value}`);
    return {body: codePage('SQL Server', "the statement it ran for Mia's orders", lines.map((text) => ({n: null, text})), {mark: ['WHERE', '@p0 = N'], size: 25})};
  };

  const orders = (where = '') => ({columns: COLUMNS, rows: rows(`SELECT ${COLUMNS.join(', ')} FROM orders ${where} ORDER BY id;`)});
  stage.routes['/copy'] = async () => ({body: copyPage(orders("WHERE region = 'west'"))});
  stage.routes['/orders'] = async () => ({body: tablePage(orders())});
  stage.routes['/chain'] = async () => ({body: chainPage()});
  // The host's own appsettings.json, the parts this film is about; a login's secret comes from the environment.
  stage.routes['/config'] = async () => {
    const file = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (String(file.BifrostQL.Metadata) !== RULE) throw new Error("the host's appsettings.json has not the one rule");
    return {body: settingsPage('appsettings.json', 'the BifrostQL host', {BifrostQL: {Metadata: file.BifrostQL.Metadata}, OData: file.OData, Logins: file.Logins},
      {size: 20, mark: [RULE, 'west', 'east']})};
  };
  stage.routes['/term'] = async () => ({body: terminalPage('Terminal')});
  stage.routes['/sql'] = async () => ({body: terminalPage('sqlcmd, on SQL Server', {prompt: '1>'})});
  for (const c of CLIPS) {
    const clip = fs.readFileSync(path.join(here, 'out', 'clips', `${c}.webm`));
    stage.routes[`/clips/${c}.webm`] = async () => ({type: 'video/webm', body: clip});
    stage.routes[`/excel/${c}`] = async () => ({body: clipPage(`/clips/${c}.webm`, {chip: `Excel, recorded on Windows${c === 'connect' ? '' : c === 'east' ? ' · Leo, login east' : ' · Mia, login west'}`, chipAt: 'bottom'})});
  }
  stage.serveFrame(PORTS.frame, {main: '/copy', title: 'Shop'});
});
