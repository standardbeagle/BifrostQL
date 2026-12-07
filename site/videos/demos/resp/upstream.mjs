// Upstream for resp: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// Off camera it builds the RESP host (hosts/RespHost: the template's
// Program.cs plus AddBifrostResp), creates the Pantry SQL Server database on
// the shared test container (two shops, 20,000 products), and makes a
// self-signed certificate for this take (openssl; the PFX and its random
// password stay in the take's work dir, gitignored). The host's RESP
// listener binds loopback only (RespWireOptions.BindAddress default), needs
// TLS and AUTH; the logins' secrets are made per take and reach the host
// only through its environment.
//
// The console's actions speak RESP to the host with the stage's own client
// (stage/resp-client.mjs, pinned to this take's certificate):
//   resp-<login>  the console's lines, one command each, on that login's
//                 session; the replies printed the way redis-cli prints them;
//   resp-bench    BENCH pipelined GETs of the first shop's products over
//                 CONNS connections opened and authenticated beforehand.
// The console times each Run in the browser; nothing here reports a speed.
// Routes: /console and /sql (the console page), /program (Program.cs: the
// RESP lines, read from the file) and /rule
// (the tenant rule, read from the host's appsettings.json).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {execFileSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {consolePage, rulePage, sourcePage} from '../../stage/console-page.mjs';
import {respConnect} from '../../stage/resp-client.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5341), host: 5343, resp: 6390};
export const WORK = path.join(here, 'out', '.work', 'stage');
export const HOST = 'site/videos/hosts/RespHost';
export const BENCH = 20000;
export const CONNS = 4;
export const KEY = 1043; // a Larder & Co product (odd ids are Larder's)
export const TENANT_RULE = 'dbo.Product { tenant-filter: ShopId }';
export const METADATA = [TENANT_RULE];
const LOGINS = [{User: 'larder', UserId: 'larder-storefront', Tenant: '1'}, {User: 'brightside', UserId: 'brightside-storefront', Tenant: '2'}];

// redis-cli's way of printing a reply.
function cli(v, ind = '') {
  if (v === null) return '(nil)';
  if (typeof v === 'number') return `(integer) ${v}`;
  if (v && v.error) return `(error) ${v.error}`;
  if (Array.isArray(v)) return v.length ? v.map((x, i) => `${i ? ind : ''}${i + 1}) ${cli(x, ind + '   ')}`).join('\n') : '(empty array)';
  return JSON.stringify(v);
}
// A console line as a command: words, with "double quoted" words kept whole.
const words = (line) => [...line.matchAll(/"((?:[^"\\]|\\.)*)"|(\S+)/g)].map((m) => (m[1] !== undefined ? JSON.parse(`"${m[1]}"`) : m[2]));

await runUpstream('resp', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const db = stage.database('sqlserver', 'pantry', {name: 'Pantry', schema: [path.join(here, 'db', 'schema.sql')]});

  // This take's certificate: CN and SAN localhost, a day long.
  const certDir = path.join(WORK, 'cert');
  fs.mkdirSync(certDir, {recursive: true});
  const pfxPassword = crypto.randomBytes(16).toString('hex');
  const key = path.join(certDir, 'resp.key'), crt = path.join(certDir, 'resp.crt'), pfx = path.join(certDir, 'resp.pfx');
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=localhost',
    '-addext', 'subjectAltName=DNS:localhost,IP:127.0.0.1', '-keyout', key, '-out', crt], {stdio: 'ignore'});
  execFileSync('openssl', ['pkcs12', '-export', '-inkey', key, '-in', crt, '-out', pfx, '-passout', `pass:${pfxPassword}`], {stdio: 'ignore'});
  const ca = fs.readFileSync(crt);

  const secrets = Object.fromEntries(LOGINS.map((l) => [l.User, crypto.randomBytes(18).toString('base64url')]));
  const env = {Resp__CertificatePassword: pfxPassword,
    ...Object.fromEntries(LOGINS.map((l, i) => [`Resp__Logins__${i}__Secret`, secrets[l.User]]))};
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA, project: HOST,
    settings: {Resp: {Port: PORTS.resp, CertificatePath: pfx, Logins: LOGINS}}, env});
  const hostLine = `$ dotnet RespHost.dll  ✓ ready in ${(host.readyMs / 1000).toFixed(1)} s · RESP on 127.0.0.1:${PORTS.resp} (TLS)`;
  const shops = Object.fromEntries(db.sql('SET NOCOUNT ON;\nSELECT ShopId, Name FROM dbo.Shop\nGO\n').split('\n').filter((l) => l.trim()).map((l) => l.split('\t').map((v) => v.trim())));
  stage.state.db = {name: db.name, key: KEY, bench: BENCH, conns: CONNS, port: PORTS.resp, shops,
    logins: LOGINS.map((l) => ({user: l.User, tenant: l.Tenant, shop: shops[l.Tenant]}))};

  // One session per login for the console, and the bench's connections, all
  // authenticated before the frame is served (so no AUTH falls inside a
  // timed Run). A failed AUTH fails the take.
  const open = async (user) => {
    const c = await respConnect({port: PORTS.resp, ca});
    const [ok] = await c.send([['AUTH', user, secrets[user]]]);
    if (ok !== 'OK') throw new Error(`resp AUTH ${user}: ${JSON.stringify(ok)}`);
    return c;
  };
  const sessions = Object.fromEntries(await Promise.all(LOGINS.map(async (l) => [l.User, await open(l.User)])));
  const bench = await Promise.all(Array.from({length: CONNS}, () => open('larder')));

  for (const l of LOGINS) {
    stage.actions[`resp-${l.User}`] = async ({query}) => {
      const lines = query.split('\n').map((s) => s.trim()).filter((s) => s && !s.startsWith('#'));
      const replies = await sessions[l.User].send(lines.map(words));
      // cli: each reply as redis-cli prints it ("(nil)", "(integer) 0"), for the hero.
      return {replies, cli: replies.map((r) => cli(r)), text: lines.map((line, i) => `127.0.0.1:${PORTS.resp}> ${line}\n${cli(replies[i])}`).join('\n')};
    };
  }
  // BENCH GETs of Larder's products (odd ids), spread over the bench
  // connections, each pipelined in chunks of 1,000. The answer counts the
  // rows that came back and the nils (there should be none).
  stage.actions['resp-bench'] = async () => {
    const per = BENCH / CONNS, chunk = 1000;
    const counts = await Promise.all(bench.map(async (c, k) => {
      let rows = 0, nil = 0, err = 0;
      for (let s = 0; s < per; s += chunk) {
        const cmds = Array.from({length: chunk}, (_, j) => ['GET', `product:${(((k * per + s + j) * 7919) % 10000) * 2 + 1}`]);
        for (const r of await c.send(cmds)) { if (r === null) nil++; else if (r.error) err++; else rows++; }
      }
      return {rows, nil, err};
    }));
    const t = counts.reduce((a, c) => ({rows: a.rows + c.rows, nil: a.nil + c.nil, err: a.err + c.err}), {rows: 0, nil: 0, err: 0});
    return {...t, ops: BENCH, text: `${BENCH.toLocaleString('en-US')} GETs over ${CONNS} connections\nrows returned  ${t.rows.toLocaleString('en-US')}\n(nil)          ${t.nil}\n(error)        ${t.err}`};
  };

  stage.routes['/console'] = async () => ({body: consolePage({title: 'RESP client'})});
  stage.routes['/sql'] = async () => ({body: consolePage({title: 'SQL Server'})});
  const programSrc = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8').replace(/\r/g, '');
  // The RESP lines alone, in type large enough to read.
  const lineOf = (needle) => programSrc.split('\n').findIndex((l) => l.includes(needle)) + 1;
  const respFrom = lineOf('// The same tables over the Redis wire'), respTo = lineOf('ConfigRespCredentialStore');
  if (!respFrom || !respTo) throw new Error('Program.cs no longer has the RESP lines the film shows');
  stage.routes['/program'] = async () => ({body: sourcePage('Program.cs', 'the host · dotnet add package BifrostQL.Server',
    programSrc, [[respFrom, respTo]],
    {footer: hostLine, size: 26, mark: ['AddBifrostResp', 'X509CertificateLoader', 'IRespCredentialStore']})});
  // The tenant rule alone, read from the host's appsettings.json: the one
  // line that hides the other shop's rows, on every front door.
  stage.routes['/rule'] = async () => {
    const meta = JSON.parse(fs.readFileSync(host.appsettings, 'utf8')).BifrostQL?.Metadata || [];
    const line = meta.find((m) => m === TENANT_RULE);
    if (!line) throw new Error(`the host's appsettings.json has no ${TENANT_RULE}`);
    return {body: rulePage('appsettings.json', 'the BifrostQL host · BifrostQL:Metadata', line)};
  };

  stage.actions['sql'] = async ({sql}) => ({out: db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`)});
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+(TOP\s+\d+\s+)?/i, '').split(/\s+FROM\s+/i)[0].split(/,(?![^(]*\))/).map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const out = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    const rows = out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  // An UPDATE for the SQL console, answered with the row it changed.
  stage.actions['sql-update'] = async ({sql}) => {
    db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    return stage.actions['sql-rows']({sql: `SELECT ProductId, Name, Price FROM dbo.Product WHERE ProductId = ${KEY}`});
  };

  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Pantry'});
});
