// Upstream for quickstart: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// The film does what the quickstart page says, with the packages on nuget.org
// (the only film that does not build this checkout). Off camera there is only
// the Shop database, seeded from db/shop.sql. The project does not exist yet:
// the take's actions make it, in ~/.cache/agent-work, outside the repository so
// that none of its build settings reach the project.
//   create   dotnet new web, then the two dotnet add package commands, for real
//   run      appsettings.json and Program.cs written, then dotnet run
//   measure  the nested request, and what SQL Server's statistics say it ran
//   restart  the same process stopped and started again
// Every line the terminal shows is one that command printed.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {gql, portFree, runUpstream} from '../../stage/stage.mjs';
import {consolePage, settingsPage, sourcePage, terminalPage} from '../../stage/console-page.mjs';
import {queriesPage} from './queries-page.mjs';
import {schemaPage, sqlServerSchema} from '../../stage/schema-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5361);
const WORK = path.join(here, 'out', '.work', 'stage');
const ROOT = path.join(os.homedir(), '.cache', 'agent-work', 'bifrost-film-quickstart');
const APP = path.join(ROOT, 'ShopApi');
const URL_ = 'http://127.0.0.1:5000';
const PROGRAM = `using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;

DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddBifrostQL(o => o.BindStandardConfig(builder.Configuration));
var app = builder.Build();
app.UseBifrostQL();
await app.RunAsync();
`;

await runUpstream('quickstart', WORK, async (stage) => {
  stage.build(); // nothing of ours; ends a build-only pass
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, 'db', 'shop.sql')]});
  // The page's connection string: encrypted, with the server's own certificate trusted.
  const encrypted = (s) => s.replace(';Encrypt=False', '');
  fs.rmSync(ROOT, {recursive: true, force: true});
  fs.mkdirSync(ROOT, {recursive: true});

  // One command, run without blocking the frame server: its last line of output.
  const run = (args, cwd) => new Promise((resolve, reject) => {
    const child = spawn('dotnet', args, {cwd, env: {...process.env, DOTNET_NOLOGO: '1', DOTNET_CLI_TELEMETRY_OPTOUT: '1'}});
    let out = '';
    child.stdout.on('data', (b) => { out += b; });
    child.stderr.on('data', (b) => { out += b; });
    child.on('error', reject);
    child.on('exit', (code) => (code === 0 ? resolve(out) : reject(new Error(`dotnet ${args.join(' ')}: exit ${code}\n${out.slice(-1500)}`))));
  });
  const line = (out, re) => {
    const m = out.match(re);
    if (!m) throw new Error(`expected ${re} in:\n${out.slice(-1500)}`);
    return m[0].trim();
  };
  const added = async (pkg) => {
    const out = await run(['add', 'package', pkg], APP);
    return {cmd: `dotnet add package ${pkg}`, ok: line(out, new RegExp(`'${pkg.replace('.', '\\.')}' version '[\\d.]+' added`))};
  };
  // The steps are kept, so a take can start them early and show each when it is done.
  const steps = [];
  stage.actions.create = async () => {
    const made = await run(['new', 'web', '-n', 'ShopApi'], ROOT);
    steps.push({cmd: 'dotnet new web -n ShopApi', ok: line(made, /The template .* was created successfully\./)});
    steps.push(await added('BifrostQL.Server'));
    steps.push(await added('BifrostQL.SqlServer'));
    return {steps};
  };
  stage.actions.steps = async () => ({steps});

  const settings = {
    ConnectionStrings: {bifrost: encrypted(db.conn)},
    BifrostQL: {Path: '/graphql', Playground: '/graphiql', DisableAuth: true},
  };
  const start = async () => {
    await stage.stopProc('app');
    await portFree(5000);
    const {readyMs} = await stage.spawn('app', 'dotnet', ['run', '--project', APP, '--urls', URL_], {
      cwd: APP, timeoutMs: 180000, env: {DOTNET_NOLOGO: '1'},
      ready: () => gql(`${URL_}/graphql`, '{ _dbSchema { graphQlName } }').then((d) => d._dbSchema.length === 4, () => false),
    });
    return {readyMs, listening: line(stage.logTail('app', 40).join('\n'), /Now listening on: \S+/)};
  };
  stage.actions.write = async () => {
    fs.writeFileSync(path.join(APP, 'appsettings.json'), JSON.stringify(settings, null, 2));
    fs.writeFileSync(path.join(APP, 'Program.cs'), PROGRAM);
    return {};
  };
  stage.actions.run = start;
  stage.actions.restart = start;

  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+/i, '').split(/\s+FROM\s+/i)[0].split(',').map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const rows = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  stage.actions['sql-alter'] = async ({sql}) => {
    db.sql(`${sql}\nGO\n`);
    return stage.actions['sql-rows']({sql: 'SELECT COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = \'orders\' ORDER BY ORDINAL_POSITION'});
  };

  // One nested request, and what SQL Server's own statistics say it ran: the
  // tables read, in order, with the rows each query returned.
  const measured = [];
  const measure = async (title, orders) => {
    db.sql('ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;\nGO\n');
    const answer = await gql(`${URL_}/graphql`, `{ orders(limit: ${orders}) { data { id status customers { name } order_items { data { quantity products { name price } } } } } }`);
    if (answer.orders.data.length !== orders) throw new Error(`asked for ${orders} orders, got ${answer.orders.data.length}`);
    const ran = db.sql(`SET NOCOUNT ON;
SELECT CONVERT(varchar(100), s.sql_handle, 1), s.execution_count, s.last_rows, s.last_elapsed_time,
  LEFT(SUBSTRING(q.tail, 1, 200), CHARINDEX(']', q.tail) - 1), REPLACE(REPLACE(LEFT(q.text, 200), CHAR(10), ' '), CHAR(13), ' ')
FROM sys.dm_exec_query_stats s CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) t CROSS APPLY sys.dm_exec_plan_attributes(s.plan_handle) a
CROSS APPLY (SELECT SUBSTRING(t.text, s.statement_start_offset / 2 + 1, (IIF(s.statement_end_offset = -1, DATALENGTH(t.text), s.statement_end_offset) - s.statement_start_offset) / 2 + 1)) p(text)
CROSS APPLY (SELECT p.text, RIGHT(p.text, CHARINDEX(REVERSE('[dbo].['), REVERSE(p.text)) - 1)) q(text, tail) -- from the last table it names, the one it reads
WHERE a.attribute = 'dbid' AND a.value = DB_ID() AND t.text LIKE '%[[]orders]%' AND t.text NOT LIKE '%dm_exec_query_stats%'
ORDER BY s.sql_handle, s.statement_start_offset;
GO
`).split('\n').filter((l) => l.startsWith('0x')).map((l) => {
      const [batch, times, rows, us, table, sql] = l.split('\t');
      return {batch, times: Number(times), rows: Number(rows), us: Number(us), sql, table};
    });
    const run = {title, limit: orders, batches: new Set(ran.map((q) => q.batch)).size, times: ran.map((q) => q.times), tables: ran.map((q) => q.table), us: ran.map((q) => q.us),
      rows: Object.fromEntries(ran.map((q) => [q.table, q.rows]))};
    console.log('queries', JSON.stringify(run), JSON.stringify(ran.map((q) => q.sql)));
    measured.push(run);
    return run;
  };
  // The same request on the shop's five orders, then after 4,995 more
  // orders, removed again: the rest of the film goes on with the five.
  stage.actions.measure = async () => {
    await measure('5 orders', 5);
    db.sql(`SET NOCOUNT ON; SET XACT_ABORT ON; BEGIN TRAN;
SELECT TOP (4995) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS i INTO #n FROM sys.all_objects a CROSS JOIN sys.all_objects b;
INSERT INTO customers (name, email) SELECT CONCAT('Customer ', i), CONCAT('c', i, '@example.com') FROM #n WHERE i <= 997;
INSERT INTO orders (customer_id, region, status) SELECT i % 1000 + 1, IIF(i % 2 = 0, 'west', 'east'), 'open' FROM #n;
INSERT INTO order_items (order_id, product_id, quantity) SELECT id, id % 3 + 1, 1 FROM orders WHERE id > 5 UNION ALL SELECT id, (id + 1) % 3 + 1, 2 FROM orders WHERE id > 5;
COMMIT;
GO
`);
    await measure('5,000 orders', 5000);
    db.sql('DELETE FROM order_items WHERE order_id > 5; DELETE FROM orders WHERE id > 5; DELETE FROM customers WHERE id > 3;\nGO\n');
    return {measured};
  };

  const read = (f) => fs.readFileSync(path.join(APP, f), 'utf8');
  stage.routes['/schema'] = async () => ({body: schemaPage(sqlServerSchema(db), {title: 'Shop', kicker: 'the database behind the store',
    order: ['customers', 'orders', 'products', 'order_items'], columns: 2, zoom: 1.6})});
  stage.routes['/terminal'] = async () => ({body: terminalPage('Terminal')});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/settings'] = async () => {
    const file = JSON.parse(read('appsettings.json'));
    file.ConnectionStrings.bifrost = encrypted(db.display); // the password masked
    return {body: settingsPage('appsettings.json', 'ShopApi', file, {size: 30, mark: [encrypted(db.display), 'DisableAuth']})};
  };
  stage.routes['/program'] = async () => {
    const text = read('Program.cs').trimEnd();
    return {body: sourcePage('Program.cs', 'ShopApi · the whole file', text, [[1, text.split('\n').length]],
      {size: 25, mark: ['DbConnFactoryResolver.Register', 'AddBifrostQL', 'UseBifrostQL']})};
  };
  stage.routes['/queries'] = async () => ({body: queriesPage(measured[0].tables.map((table) => ({table})), measured)});
  stage.state.app = {url: URL_};
  stage.serveFrame(PORT, {main: '/schema', title: 'Shop'});
}, {roots: [ROOT]});
