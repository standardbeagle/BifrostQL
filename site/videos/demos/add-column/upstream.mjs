// Upstream for add-column: the quickstart's shop behind the repository's own
// host (src/BifrostQL.Host, which mounts POST /_schema-reload), with sign-in on
// and one administrator.
//   sql-alter   an ALTER TABLE or a rename, answered with the table's columns
//   shell       one of the commands of commands.mjs, as the terminal shows it
//   process     the host's process id, so the take can prove nothing restarted
import {spawnSync} from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream, signedIn} from '../../stage/stage.mjs';
import {consolePage, terminalPage} from '../../stage/console-page.mjs';
import {deliveriesPage} from './deliveries-page.mjs';
import {COMMANDS} from './commands.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5381);

await runUpstream('add-column', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: ['src/BifrostQL.Host']});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});
  const people = signedIn({issuer: 'shop', audience: 'shop-api', people: {
    admin: {name: 'Shop admin', roles: ['admin']},
  }});
  // The search rule names a column, so renaming customers.email breaks it. The delivery list
  // doesn't read that column, so it still answers.
  const app = await stage.startHost('app', {db, port: 5382, metadata: [':root { policy-admin-role: admin }', 'dbo.customers { search: email }'],
    ...people.host, readyHeaders: people.headers.admin});
  stage.consoleActions({db, graphql: app.graphql, people});
  stage.actions['sql-alter'] = async ({sql}) => {
    const [table] = sql.match(/customers|products/);
    db.sql(`${sql}\nGO\n`);
    return stage.actions['sql-rows']({sql: `SELECT COLUMN_NAME, DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = '${table}' ORDER BY ORDINAL_POSITION`});
  };
  // The commands the terminal shows, run as they are shown. The administrator's
  // token stands in a header file, so it is in no command and on no screen.
  const shell = path.join(stage.workDir, 'shell');
  fs.mkdirSync(shell, {recursive: true});
  fs.writeFileSync(path.join(shell, 'admin.headers'), `Content-Type: application/json\n${Object.entries(people.headers.admin).map(([k, v]) => `${k}: ${v}`).join('\n')}\n`, {mode: 0o600});
  const pid = () => stage.procs.get('app').child.pid;
  stage.actions.shell = async ({cmd}) => {
    if (!Object.values(COMMANDS).includes(cmd)) throw new Error('not a command of this film');
    const r = spawnSync('bash', ['-c', cmd], {cwd: shell, encoding: 'utf8', timeout: 60000,
      env: {PATH: process.env.PATH, API: app.url, API_PID: String(pid()), SETTINGS: app.appsettings}});
    return {out: r.stdout.trim(), code: r.status};
  };
  stage.actions.process = async () => ({pid: pid(), running: stage.procs.get('app').exited === null});
  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/terminal'] = async () => ({body: terminalPage('Terminal')});
  stage.routes['/deliveries'] = async () => ({body: deliveriesPage()});
  stage.serveFrame(PORT, {main: '/deliveries', title: 'Shop'});
});
