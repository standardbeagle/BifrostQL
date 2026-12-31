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
//   restart  the same process stopped and started again
// Every line the terminal shows is one that command printed.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {gql, portFree, runUpstream} from '../../stage/stage.mjs';
import {consolePage, settingsPage, sourcePage, terminalPage} from '../../stage/console-page.mjs';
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
  stage.state.app = {url: URL_};
  stage.serveFrame(PORT, {main: '/schema', title: 'Shop'});
}, {roots: [ROOT]});
