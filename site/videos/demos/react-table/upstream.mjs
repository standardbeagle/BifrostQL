// Upstream for react-table: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the shared host (hosts/BifrostHost) and this checkout's
// @bifrostql/react and @bifrostql/types, packs both as npm would publish them,
// and installs the packs in a plain Vite app (app/, copied to the take's work
// dir). The database is the quickstart film's shop.sql plus db/orders.sql.
//
// app/ holds the guide's own files. During the take the `write` action puts
// them into the running app one step at a time, and answers with the text that
// is on disk, which is what the code pages show.
import {spawnSync} from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {HOST_PROJECT, REPO, runUpstream, selectColumns} from '../../stage/stage.mjs';
import {deskPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5641), host: 5642, vite: 5643};
const WORK = path.join(here, 'out', '.work', 'stage');
const APP = path.join(WORK, 'app');
const RULES = [
  'dbo.orders.status { enum-values: open,paid,shipped,cancelled }',
  'dbo.orders { constraint-messages: CK_orders_region[region] = We ship to west, east and north only. }',
];
const source = (name) => fs.readFileSync(path.join(here, 'app', name), 'utf8');

// OrdersScreen.tsx before Sam adds the saving: the same file without the lines that save.
function readOnly(screen) {
  const lines = screen.split('\n');
  const cut = (from, n) => { const i = lines.findIndex((l) => l.includes(from)); if (i < 0) throw new Error(`OrdersScreen.tsx has no ${from}`); lines.splice(i, n); };
  cut('const update =', 4);
  cut('onRowUpdate=', 3);
  return lines.join('\n').replace('{ BifrostTable, buildUpdateMutation, useBifrostMutation }', '{ BifrostTable }');
}
const APP_TSX = source('src/App.tsx'), SCREEN = source('src/OrdersScreen.tsx');
const WITH_SCREEN = APP_TSX.replaceAll('OrdersTable', 'OrdersScreen');
const STEPS = {
  empty: {'src/App.tsx': 'export default function App() {\n  return null;\n}\n'},
  table: {'src/OrdersTable.tsx': source('src/OrdersTable.tsx'), 'src/App.tsx': APP_TSX},
  search: {'src/OrdersScreen.tsx': readOnly(SCREEN), 'src/App.tsx': WITH_SCREEN},
  save: {'src/OrdersScreen.tsx': SCREEN, 'src/App.tsx': WITH_SCREEN},
};

function installApp() {
  const run = (cmd, args, cwd = REPO) => {
    console.log('[stage] $', cmd, args.join(' '));
    const r = spawnSync(cmd, args, {cwd, stdio: 'inherit'});
    if (r.status !== 0) throw new Error(`${cmd} ${args.join(' ')} failed (exit ${r.status})`);
  };
  run('pnpm', ['--filter', '@bifrostql/react...', 'build']);
  fs.rmSync(APP, {recursive: true, force: true});
  const packed = path.join(APP, 'packed');
  fs.mkdirSync(packed, {recursive: true});
  for (const name of ['react', 'types']) {
    run('pnpm', ['--dir', `packages/@bifrostql/${name}`, 'pack', '--pack-destination', packed]);
    fs.renameSync(path.join(packed, fs.readdirSync(packed).find((f) => f.startsWith(`bifrostql-${name}-`))), path.join(packed, `${name}.tgz`));
  }
  fs.cpSync(path.join(here, 'app'), APP, {recursive: true});
  run('npm', ['install', '--ignore-scripts', '--no-audit', '--no-fund', '--prefer-offline'], APP);
}

await runUpstream('react-table', WORK, async (stage) => {
  stage.build({projects: [HOST_PROJECT], pnpm: true, exit: false});
  if (process.env.BIFROST_STAGE_SKIP_BUILD !== '1') installApp();
  stage.build(); // ends a build-only run
  const sha = (f) => crypto.createHash('sha256').update(fs.readFileSync(f)).digest('hex');
  const dist = 'dist/bifrost-react.js';
  if (sha(path.join(APP, 'node_modules/@bifrostql/react', dist)) !== sha(path.join(REPO, 'packages/@bifrostql/react', dist))) throw new Error("the app's @bifrostql/react is not this checkout's");
  fs.cpSync(path.join(here, 'app'), APP, {recursive: true});

  const db = stage.database('sqlserver', 'react', {schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'orders.sql')]});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: RULES, project: HOST_PROJECT});
  const app = `http://127.0.0.1:${PORTS.vite}`;
  const write = (step) => { for (const [f, text] of Object.entries(STEPS[step])) fs.writeFileSync(path.join(APP, f), text); };
  write('empty');
  await stage.spawn('vite', process.execPath, [path.join(APP, 'node_modules/vite/bin/vite.js'), '--config', 'stage.vite.config.ts', '--port', String(PORTS.vite), '--strictPort', '--host', '127.0.0.1'],
    {cwd: APP, env: {BIFROST_HOST: host.url}, ready: () => fetch(app).then((r) => r.ok, () => false)});
  stage.state.app = {url: app};

  // Writes a step's files, waits until Vite serves them, and answers with what is on disk.
  const served = async (f) => (await fetch(`${app}/${f}`)).text();
  stage.actions.write = async ({step}) => {
    write(step);
    for (let i = 0; ; i++) {
      const same = await Promise.all(Object.entries(STEPS[step]).map(async ([f, text]) => {
        const got = await served(f);
        const words = f.endsWith('App.tsx') ? ['BifrostProvider', '/OrdersTable', '/OrdersScreen'] : ['rowKey', 'searchFields', 'onRowUpdate'];
        return words.every((w) => got.split('//# sourceMapping')[0].includes(w) === text.includes(w));
      }));
      if (same.every(Boolean)) break;
      if (i > 50) throw new Error(`Vite still serves the files from before ${step}`);
      await new Promise((r) => setTimeout(r, 100));
    }
    const main = Object.keys(STEPS[step])[0];
    return {file: main, text: fs.readFileSync(path.join(APP, main), 'utf8')};
  };
  stage.actions.file = ({name}) => ({text: fs.readFileSync(path.join(name.startsWith('db/') ? here : APP, name), 'utf8')});
  // The rules in the host's own appsettings.json.
  stage.actions.rules = () => ({rules: JSON.parse(fs.readFileSync(host.appsettings, 'utf8')).BifrostQL.Metadata});
  stage.actions.sql = ({sql}) => ({columns: selectColumns(sql),
    rows: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.trim()).filter(Boolean).map((l) => l.split('\t'))});

  stage.routes['/desk'] = async () => ({body: deskPage()});
  stage.serveFrame(PORTS.frame, {main: '/desk', title: 'Orders'});
});
