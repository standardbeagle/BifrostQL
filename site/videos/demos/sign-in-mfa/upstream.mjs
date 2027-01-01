// Upstream for sign-in-mfa: the engine spawns this, waits for the frame page on
// PORT, records, then SIGTERMs it.
//
// The shop with an app_users table and hosts/SignInHost: AddBifrostLocalAuth
// and UseBifrostLocalAuth, a key provider, and a gate on /graphql. Ada's
// browser is a cookie jar here; her authenticator is the standard algorithm
// (RFC 6238) run on the secret the host handed out. The password, the root key
// and the secrets are random per take. The page shows a request as sent except
// for the password, and an answer as received except that the secret is cut
// short.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {REPO, runUpstream} from '../../stage/stage.mjs';
import {consolePage, sourcePage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const WORK = path.join(here, 'out', '.work', 'stage');
const PORTS = {frame: Number(process.env.PORT || 5566), host: 5568};
const HOST = 'site/videos/hosts/SignInHost';
const HIDDEN = '••••••••';

// ASP.NET Core's PasswordHasher, version 3: PBKDF2 with HMAC-SHA512.
function passwordHash(password, iterations = 100000) {
  const salt = crypto.randomBytes(16), head = Buffer.alloc(13);
  head[0] = 1; head.writeUInt32BE(2, 1); head.writeUInt32BE(iterations, 5); head.writeUInt32BE(salt.length, 9);
  return Buffer.concat([head, salt, crypto.pbkdf2Sync(password, salt, iterations, 32, 'sha512')]).toString('base64');
}
const step = () => Math.floor(Date.now() / 30000);
function totp(secret, at) {
  const bits = [...secret.replace(/=+$/, '')].map((c) => 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'.indexOf(c).toString(2).padStart(5, '0')).join('');
  const key = Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2)));
  const count = Buffer.alloc(8);
  count.writeBigUInt64BE(BigInt(at));
  const h = crypto.createHmac('sha1', key).update(count).digest();
  return String((h.readUInt32BE(h[19] & 15) & 0x7fffffff) % 1000000).padStart(6, '0');
}

await runUpstream('sign-in-mfa', WORK, async (stage) => {
  stage.build({projects: [HOST]});
  const password = crypto.randomBytes(18).toString('base64url');
  const db = stage.database('sqlserver', 'shop', {name: 'Shop',
    schema: [path.join(here, '..', 'quickstart', 'db', 'shop.sql'), path.join(here, 'db', 'accounts.sql'),
      `INSERT INTO app_users (id, email, display_name, password_hash, tenant_id, roles) VALUES
(1, 'ben@example.com', 'Ben Ortiz', '${passwordHash(crypto.randomUUID())}', 'south', 'packer'), (2, 'ada@example.com', 'Ada Park', '${passwordHash(password)}', 'north', 'packer');\nGO\n`]});
  const keys = path.join(WORK, 'keys');
  fs.rmSync(keys, {recursive: true, force: true});
  fs.mkdirSync(keys, {recursive: true});
  const host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', project: HOST, readyStatus: 401,
    metadata: [':root { user-audit-key: user_id }', 'dbo.orders { tenant-filter: tenant_id }', 'dbo.orders.updated_by { populate: updated-by }', 'dbo.app_users { visibility: hidden }'],
    env: {Bifrost__RootKey: crypto.randomBytes(32).toString('base64'), Bifrost__KeyDirectory: keys}});
  stage.consoleActions({db, graphql: host.graphql});

  let jar = new Map(), copy = null, secret = '', recovery = [], used = 0;
  const send = async (method, url, body, cookies = jar) => {
    const r = await fetch(host.url + url, {method, redirect: 'manual', headers: {...(cookies.size ? {Cookie: [...cookies].map(([k, v]) => `${k}=${v}`).join('; ')} : {}),
      ...(body ? {'Content-Type': 'application/json'} : {})}, body: body && JSON.stringify(body)});
    let cookie = 'none';
    for (const c of r.headers.getSetCookie()) {
      const [, name, value] = c.match(/^([^=]*)=([^;]*)/);
      if (cookies === jar) value ? jar.set(name, value) : jar.delete(name);
      cookie = value ? 'set' : 'cleared';
    }
    const text = await r.text();
    return {status: r.status, cookie, body: text ? JSON.parse(text) : null};
  };
  // `request` on the page is the HTTP request itself: a line, then its JSON.
  stage.actions['http-ada'] = async ({query}) => {
    const [line, ...rest] = query.trim().split('\n');
    const [method, url] = line.split(' ');
    if (url === '/auth/logout') copy = new Map(jar);
    const body = rest.length ? JSON.parse(rest.join('\n').replace(HIDDEN, password)) : undefined;
    const a = await send(method, url, body);
    if (a.body?.secret) {
      secret = a.body.secret;
      const short = `${secret.slice(0, 6)}…`;
      a.body = {secret: short, otpAuthUri: a.body.otpAuthUri.replace(secret, short)};
    }
    if (a.body?.recoveryCodes) recovery = a.body.recoveryCodes;
    return {status: a.status, cookie: a.cookie, ...a.body};
  };
  stage.actions['graphql-ada'] = async ({query}) => { const a = await send('POST', '/graphql', {query}); return a.body || {status: a.status}; };
  stage.actions['graphql-copy'] = async ({query}) => { const a = await send('POST', '/graphql', {query}, copy); return a.body || {status: a.status}; };
  // Her authenticator's codes: the one that is running out when she enrolls
  // (the host takes it for one step more), and the next one it shows.
  stage.actions['code-first'] = async () => { used = step() - 1; return {code: totp(secret, used)}; };
  stage.actions['code-again'] = async () => ({code: totp(secret, used)});
  stage.actions['code-next'] = async () => ({code: totp(secret, step())});
  // Ada's stored second factor, and whether any of it can be read there.
  stage.actions['stored'] = async () => {
    const [sealed, hashes] = db.sql('SET NOCOUNT ON; SELECT secret_envelope, recovery_code_hashes FROM _bifrost_auth_mfa;\nGO\n').trim().split('\t');
    return {columns: ['column', 'stored'], rows: [{column: 'secret_envelope', stored: `${sealed.slice(0, 44)}…`}, {column: 'recovery_code_hashes', stored: `${hashes.slice(0, 44)}…`}],
      readable: [secret, ...recovery, ...recovery.map((c) => c.replaceAll('-', ''))].some((v) => sealed.includes(v) || hashes.includes(v))};
  };
  stage.routes['/console'] = async () => ({body: consolePage({title: 'Shop'})});
  const program = fs.readFileSync(path.join(REPO, HOST, 'Program.cs'), 'utf8').trimEnd();
  const at = (text) => program.split('\n').findIndex((l) => l.includes(text)) + 1;
  stage.routes['/program'] = async () => ({body: sourcePage('Program.cs', "the shop's host", program, [[at('AddSingleton<IRootKeyProvider>'), at('app.UseBifrostQL();')]],
    {mark: ['AddBifrostLocalAuth', 'UseBifrostLocalAuth', 'IRootKeyProvider', 'UseWhen'], size: 15})});
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Shop'});
});
