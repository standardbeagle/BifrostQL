// Upstream for invoice-link: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds hosts/InvoiceLinkHost, creates the Shop database (the
// quickstart film's shop.sql plus db/invoice-link.sql) and starts the host with
// auth on. Order 1's secret is the database's own default; staff's login token
// is made for this take and reaches curl only through its environment.
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream, signedIn} from '../../stage/stage.mjs';
import {runClient} from '../../stage/doors.mjs';
import {codePage, settingsPage, sourcePage} from '../../stage/console-page.mjs';
import {bigHeader, browserPage, drawingPage, requestsPage, terminalPage} from './pages.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const PORTS = {frame: Number(process.env.PORT || 5467), host: 5468, without: 5469};
const WORK = path.join(here, 'out', '.work', 'stage');
const HOST = 'site/videos/hosts/InvoiceLinkHost';
const LINK_SQL = path.join(here, 'db', 'invoice-link.sql');
const RULES = [
  ':root { link-paths: /i/ }',
  'dbo.invoice_link { link-read: token }',
  'dbo.invoice_link_items { link-read: token }',
  'dbo.orders.link_token { visibility: hidden }',
];
const SQL = {
  rotate: 'UPDATE orders\nSET link_token =\n  CONVERT(VARCHAR(64), CRYPT_GEN_RANDOM(32), 2)\nWHERE id = 1;',
  read: 'SELECT LEFT(link_token, 14) FROM orders\nWHERE id = 1;', // as much of it as the address bar shows
};

await runUpstream('invoice-link', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'shop', {name: 'Shop', schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), LINK_SQL]});
  const read = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`).split('\n').map((l) => l.trim()).filter(Boolean);

  // The host serves wwwroot from its content root.
  const wwwroot = path.join(REPO, HOST, 'wwwroot');
  fs.cpSync(wwwroot, path.join(WORK, 'host', 'wwwroot'), {recursive: true});
  const people = signedIn({issuer: 'shop-dev', audience: 'shop-api', people: {staff: {roles: ['clerk']}}});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: RULES, project: HOST,
    ...people.host, readyHeaders: people.headers.staff});

  // The shop page's own query with a secret nobody has: 64 characters, like a real one.
  const source = fs.readFileSync(path.join(wwwroot, 'i', 'index.html'), 'utf8');
  const query = source.match(/const query = `([^`]*)`/)[1].replace(/\s+/g, ' ');
  const ask = path.join(WORK, 'terminal');
  fs.mkdirSync(ask, {recursive: true});
  fs.writeFileSync(path.join(ask, 'made-up.json'), JSON.stringify({query, variables: {token: 'F'.repeat(64)}}));

  // What the narration says of each rule, tried on the same database with the rule
  // left out: a second host, off camera, stopped again before the take.
  const ask1 = async (url, q, headers = {}) => {
    const r = await fetch(`${url}/graphql`, {method: 'POST', headers: {'Content-Type': 'application/json', ...headers}, body: JSON.stringify({query: q})});
    return {status: r.status, body: await r.json()};
  };
  const claim = (ok, what, got) => { if (!ok) throw new Error(`${what}: ${JSON.stringify(got)}`); };
  const without = async (metadata, check) => {
    const h = await stage.startHost('without', {db, port: PORTS.without, provider: 'sqlserver', metadata, project: HOST,
      ...people.host, readyHeaders: people.headers.staff});
    try { await check(h.url); } finally { await stage.stopProc('without'); delete stage.state.without; }
  };
  const staff = people.headers.staff;
  const status = async (url) => (await fetch(url)).status;
  claim(await status(`${host.url}/i/`) === 200 && await status(`${host.url}/`) === 401, '/i/ opens without sign-in and / does not');
  fs.mkdirSync(path.join(WORK, 'without'), {recursive: true});
  fs.cpSync(wwwroot, path.join(WORK, 'without', 'wwwroot'), {recursive: true});
  await without(RULES.slice(1, 3), async (url) => {
    claim(await status(`${url}/i/`) === 401, 'without link-paths the page needs sign-in');
    const all = await ask1(url, '{ orders { data { link_token } } }', staff);
    claim(all.body.data?.orders.data.filter((o) => /^[0-9A-F]{64}$/.test(o.link_token)).length === 5, "without that rule staff see everybody's secrets", all.status);
  });
  await without(['dbo.orders { link-read: link_token }'], async (url) => {
    const link = (fields) => ask1(url, `{ orders(filter: { link_token: { _eq: "${read('SELECT link_token FROM orders WHERE id = 1;')[0]}" } }) { data { ${fields} } } }`);
    const [plain, joined] = [await link('id'), await link('id customers { name }')];
    claim(plain.status === 200 && plain.body.data.orders.data.length === 1, 'a link request reads its row', plain.status);
    claim(joined.status === 401, "a link request can't join", joined);
  });
  const join = await ask1(host.url, '{ orders(limit: 1) { data { id customers { name } } } }', staff);
  claim(join.body.data?.orders.data[0].customers, 'staff can join orders to customers', join);

  // Runs the line the terminal shows, as it is shown.
  stage.actions.shell = ({cmd}) => runClient(cmd, 'bash', ['-c', `cd '${ask}' && ${cmd}`], {env: {STAFF_TOKEN: people.tokens.staff, API: `${host.url}/graphql`}});
  // Order 1's address as the mail would carry it.
  stage.actions.link = () => ({url: `${host.url}/i/#${read('SELECT link_token FROM orders WHERE id = 1;')[0]}`});
  // Every invoice the secret of order 1 opens: numbers only.
  stage.actions.opens = async () => {
    const secret = read('SELECT link_token FROM orders WHERE id = 1;')[0];
    const r = await ask1(host.url, query.replace('query Invoice($token: String!)', '').replaceAll('$token', JSON.stringify(secret)));
    return {invoices: r.body.data?.invoice_link.data.map((i) => i.number), items: r.body.data?.invoice_link_items.data.length};
  };
  stage.actions.secrets = () => {
    const all = read('SELECT link_token FROM orders;');
    return {count: all.length, different: new Set(all).size, hex64: all.every((t) => /^[0-9A-F]{64}$/.test(t))};
  };
  stage.actions.sql = ({name}) => ({sql: SQL[name], out: db.sql(`${SQL[name]}\nGO\n`).trim()});

  const code = (body) => ({body: bigHeader(body)});
  stage.routes['/drawing'] = async () => ({body: drawingPage()});
  stage.routes['/browser'] = async () => ({body: browserPage()});
  stage.routes['/requests'] = async () => ({body: requestsPage()});
  stage.routes['/terminal'] = async () => ({body: terminalPage(`Terminal, where $API is ${host.url.replace('http://', '')}/graphql`, {size: 27, cmd: 22, verdict: 34})});
  stage.routes['/sql'] = async () => ({body: terminalPage('sqlcmd, on SQL Server', {prompt: '1>', size: 31})});

  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8').trimEnd();
  if (program.split('\n').length !== 12) throw new Error("Program.cs isn't 12 lines");
  stage.routes['/host'] = async () => code(sourcePage('Program.cs', 'the whole host program', program, [[1, 12]], {mark: ['AddBifrostQL', 'UseBifrostQL'], size: 27}));

  const sqlText = fs.readFileSync(LINK_SQL, 'utf8');
  const sqlColor = (h) => h.replace(/\b(ALTER TABLE|ADD|NOT NULL|CONSTRAINT|DEFAULT|CREATE VIEW|AS)\b/g, '<span class="k">$1</span>');
  const sqlPage = (sub, ranges, mark, size) => {
    const all = sqlText.split('\n'), lines = [];
    for (const [a, b] of ranges) { for (let n = a; n <= b; n++) lines.push({n, text: all[n - 1]}); lines.push({gap: true}); }
    return code(codePage('invoice-link.sql', sub, lines, {mark, color: sqlColor, size}));
  };
  const line = (text) => sqlText.split('\n').findIndex((l) => l.trim() === text) + 1;
  stage.routes['/secret'] = async () => sqlPage('a secret for every order', [[1, 4]], ['link_token VARCHAR', 'CRYPT_GEN_RANDOM'], 32);
  const [v1, v2] = ['CREATE VIEW invoice_link', 'CREATE VIEW invoice_link_items'].map(line);
  stage.routes['/views'] = async () => sqlPage('two views', [[v1, v1 + 1], [v2, v2 + 1]],
    ['VIEW invoice_link_items', 'VIEW invoice_link', '(number,', '(id,'], 32);

  // The host's own appsettings.json, the part this film is about.
  const settings = () => {
    const {BifrostQL: b} = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (String(b.Metadata) !== String(RULES) || b.DisableAuth !== false) throw new Error("the host's appsettings.json isn't the one the film tells of");
    return b;
  };
  stage.routes['/config'] = async () => {
    const {DisableAuth, Metadata} = settings();
    return code(settingsPage('appsettings.json', "the host's settings", {BifrostQL: {DisableAuth, Metadata}}, {size: 29, mark: RULES}));
  };
  stage.actions.rule = () => ({line: JSON.stringify(settings().Metadata[3])});

  // The file the host serves at /i/: where it takes the secret from the address and sends it, and its query.
  const at = (text) => { const i = source.split('\n').findIndex((l) => l.includes(text)); if (i < 0) throw new Error(`index.html has no ${text}`); return i + 1; };
  const string = (h) => h.replace(/&#39;([^&]*)&#39;|'([^']*)'/g, '<span class="s">$&</span>');
  const shopPage = (ranges, mark, size) => {
    const all = source.split('\n'), lines = [];
    for (const [a, b] of ranges) { if (a > 1) lines.push({gap: true}); for (let n = a; n <= b; n++) lines.push({n, text: all[n - 1]}); }
    return code(codePage('wwwroot/i/index.html', "the shop's page", lines, {mark, color: string, size}));
  };
  stage.routes['/page-source'] = async () => shopPage([[at('<script'), at('const token')], [at('await fetch'), at('variables: { token }') + 1]], ['location.hash.slice(1)', 'variables: { token }'], 31);
  stage.routes['/query'] = async () => shopPage([[at('const token'), at('const show') - 1]], ['location.hash.slice(1)', '$token } }'], 27);

  stage.serveFrame(PORTS.frame, {main: '/drawing', title: 'Shop'});
});
