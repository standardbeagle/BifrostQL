// Upstream for embed-editor: Priya's React app beside its Admin page's code.
//
// Off camera: the Shop database, BifrostQL.Host on it with one rule (a price
// range), and a small React app in
// ~/.cache/agent-work whose Admin page is empty. The editor is the published
// npm package: the page's own install line runs in the app, and the terminal
// shows that line and what npm answered. The take's `write` action saves the
// Admin page; Vite reloads the app.
import {spawn} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream, selectColumns} from '../../stage/stage.mjs';
import {consolePage, rulePage, sourcePage, terminalPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 5786);
const ROOT = path.join(os.homedir(), '.cache', 'agent-work', 'bifrost-film-embed-editor');
const APP = path.join(ROOT, 'shop-app');
const INSTALL = ['install', '@standardbeagle/edit-db', '@tanstack/react-query'];

const PRICE_RULE = 'dbo.products.price { min: 0; max: 1000 }';

const EMPTY = `export default function Admin() {
  return (
    <p>Nothing here yet.</p>
  );
}
`;
const WITH_EDITOR = `import { Editor } from '@standardbeagle/edit-db';
import '@standardbeagle/edit-db/style.css';

export default function Admin() {
  return (
    <div style={{ height: '100%' }}>
      <Editor uri="/graphql" />
    </div>
  );
}
`;

await runUpstream('embed-editor', path.join(here, 'out', '.work', 'stage'), async (stage) => {
  stage.build({projects: ['src/BifrostQL.Host']});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql')]});
  const host = await stage.startHost('host', {db, port: PORT + 1, provider: 'sqlserver', metadata: [
    PRICE_RULE,
  ]});

  fs.rmSync(ROOT, {recursive: true, force: true});
  fs.mkdirSync(path.join(APP, 'src'), {recursive: true});
  const write = (f, text) => fs.writeFileSync(path.join(APP, f), text);
  const npm = (args) => new Promise((resolve, reject) => {
    const child = spawn('npm', args, {cwd: APP});
    let out = '';
    for (const s of [child.stdout, child.stderr]) s.on('data', (b) => { out += b; });
    child.on('error', reject);
    child.on('exit', (code) => (code === 0 ? resolve(out) : reject(new Error(`npm ${args.join(' ')}: exit ${code}\n${out.slice(-1500)}`))));
  });
  write('package.json', JSON.stringify({name: 'shop-app', private: true, type: 'module'}));
  write('vite.config.mjs', `export default { server: { proxy: { '/graphql': '${host.url}' } } };\n`);
  write('index.html', `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>The shop</title><style>
html, body, #root { height: 100%; margin: 0; } body { font: 16px system-ui, sans-serif; color: #1f2937; background: #fff; }
#root { display: grid; grid-template-rows: auto 1fr; } header { display: flex; gap: 22px; padding: 14px 20px; background: #14532d; color: #fff; }
.page { min-height: 0; } .page > p { padding: 0 20px; color: #6b7280; }</style></head>
<body><div id="root"></div><script type="module" src="/src/main.tsx"></script></body></html>`);
  write('src/main.tsx', `import React from 'react';
import { createRoot } from 'react-dom/client';
import Admin from './Admin';

createRoot(document.getElementById('root')!).render(
  <><header><b>The shop</b><span>Admin</span></header><div className="page"><Admin /></div></>,
);
`);
  write('src/Admin.tsx', EMPTY);
  write('tsconfig.json', JSON.stringify({compilerOptions: {jsx: 'react-jsx'}}));
  await npm(['install', '--no-audit', '--no-fund', 'react', 'react-dom']);
  const answer = await npm([...INSTALL, '--no-audit', '--no-fund']);
  const added = answer.match(/^added \d+ packages.*$/m)?.[0];
  if (!added) throw new Error(`npm did not say what it added:\n${answer.slice(-800)}`);
  stage.state.install = [{t: 'cmd', s: `npm ${INSTALL.join(' ')}`}, {t: 'ok', s: added}];

  const vite = await stage.startVite('app', {config: path.join(APP, 'vite.config.mjs'), port: PORT + 2});
  stage.actions.write = async () => { write('src/Admin.tsx', WITH_EDITOR); return {}; };
  stage.actions['sql-rows'] = async ({sql}) => ({rows: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
    .map((l) => l.split('\t').map((v) => v.trim()))});
  // For the console page, which prints a row by its column names.
  stage.actions['sql-table'] = async ({sql}) => {
    const columns = selectColumns(sql), {rows} = await stage.actions['sql-rows']({sql});
    return {columns, rows: rows.map((r) => Object.fromEntries(columns.map((c, i) => [c, r[i]])))};
  };
  // What the server itself answers, without the form.
  stage.actions.graphql = async ({query}) => (await fetch(host.graphql, {method: 'POST', headers: {'Content-Type': 'application/json'},
    body: JSON.stringify({query})})).json();
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  stage.routes['/graphql-console'] = async () => ({body: consolePage({title: 'GraphQL'})});
  // The price rule alone, read from the host's own settings file.
  stage.routes['/rule'] = async () => {
    const line = (JSON.parse(fs.readFileSync(host.appsettings, 'utf8')).BifrostQL?.Metadata || []).find((m) => m === PRICE_RULE);
    if (!line) throw new Error(`the host's appsettings.json has no ${PRICE_RULE}`);
    return {body: rulePage('appsettings.json', 'the BifrostQL server · BifrostQL:Metadata', line)};
  };
  stage.routes['/code'] = async () => {
    const text = fs.readFileSync(path.join(APP, 'src', 'Admin.tsx'), 'utf8').trimEnd();
    return {body: sourcePage('Admin.tsx', 'shop-app/src', text, [[1, text.split('\n').length]], {size: 21, mark: ['uri="/graphql"']})};
  };
  stage.routes['/terminal'] = async () => ({body: terminalPage('Terminal')});
  stage.serveFrame(PORT, {main: '/code', side: vite.url, title: 'The shop'});
}, {roots: [ROOT]});
