// A real Miniflux for one take: the pinned image and its own PostgreSQL, both
// on 127.0.0.1 only, and a small proxy in front of it for the camera.
//
// The feed's address holds its token, and Miniflux shows feed addresses. So
// the proxy masks it: the token leaves every page as MASK, and MASK in a form
// posted back becomes the token again. It also signs in as the reader (no
// password on camera) and lets the film's frame page hold Miniflux. Nothing
// else on Miniflux's pages is touched; the dark theme, the order and the text
// size are Miniflux's own user settings.
import crypto from 'node:crypto';
import http from 'node:http';
import {spawnSync} from 'node:child_process';

const IMAGES = {miniflux: 'miniflux/miniflux:2.2.6', postgres: 'postgres:17-alpine'};
export const MASK = '••••••••';
const USER = 'leo';
const STYLE = 'html{font-size:25px} body{max-width:1180px!important} .item{margin-bottom:26px} .item-meta{font-size:.92em} input[type=url]{width:100%;max-width:none;font-size:25px}';

export async function startMiniflux(stage, {ports, token}) {
  for (const image of Object.values(IMAGES)) {
    const pull = spawnSync('docker', ['pull', '-q', image], {encoding: 'utf8', timeout: 300000});
    if (pull.status !== 0) throw new Error(`docker pull ${image}: ${pull.stderr}`);
  }
  const secret = () => crypto.randomBytes(18).toString('base64url');
  const [dbPassword, password] = [secret(), secret()];
  // In the foreground: the stage's SIGTERM reaches a container through the docker client.
  await stage.spawn('miniflux-db', 'docker', ['run', '--rm', '--network', 'host', '--memory', '300m', '-e', 'POSTGRES_PASSWORD', '-e', 'POSTGRES_DB=miniflux',
    '--tmpfs', '/var/lib/postgresql/data', IMAGES.postgres, '-c', 'listen_addresses=127.0.0.1', '-c', `port=${ports.postgres}`], {env: {POSTGRES_PASSWORD: dbPassword},
    // The image starts a throwaway server first, on its socket only; this asks over TCP.
    ready: () => spawnSync('pg_isready', ['-q', '-h', '127.0.0.1', '-p', String(ports.postgres)], {timeout: 5000}).status === 0});

  const origin = `http://127.0.0.1:${ports.miniflux}`;
  const settings = {ADMIN_USERNAME: USER, CREATE_ADMIN: '1', RUN_MIGRATIONS: '1', LISTEN_ADDR: `127.0.0.1:${ports.miniflux}`,
    FETCHER_ALLOW_PRIVATE_NETWORKS: '1', // the feed is on this machine
    DISABLE_SCHEDULER_SERVICE: '1'}; // the film asks for each poll itself
  await stage.spawn('miniflux', 'docker', ['run', '--rm', '--network', 'host', '--memory', '300m',
    ...Object.entries(settings).flatMap(([k, v]) => ['-e', `${k}=${v}`]), '-e', 'DATABASE_URL', '-e', 'ADMIN_PASSWORD', IMAGES.miniflux], {
    env: {ADMIN_PASSWORD: password, DATABASE_URL: `postgres://postgres:${dbPassword}@127.0.0.1:${ports.postgres}/miniflux?sslmode=disable`},
    ready: async () => { try { return (await fetch(`${origin}/healthcheck`)).ok; } catch { return false; } }});

  const auth = {Authorization: `Basic ${Buffer.from(`${USER}:${password}`).toString('base64')}`, 'Content-Type': 'application/json'};
  const api = async (method, path, body) => {
    const r = await fetch(`${origin}/v1${path}`, {method, headers: auth, body: body && JSON.stringify(body)});
    if (!r.ok) throw new Error(`Miniflux ${method} ${path}: ${r.status} ${await r.text()}`);
    return r.status === 204 ? null : r.json();
  };
  const {id} = await api('GET', '/me');
  await api('PUT', `/users/${id}`, {theme: 'dark_sans_serif', stylesheet: STYLE, entry_sorting_direction: 'desc', entry_sorting_order: 'published_at',
    show_reading_time: false, keyboard_shortcuts: false});

  const jar = new Map();
  const call = (method, path, headers, body) => new Promise((resolve, reject) => {
    const req = http.request(`${origin}${path}`, {method, headers: {...headers, host: `127.0.0.1:${ports.miniflux}`, 'accept-encoding': 'identity',
      cookie: [...jar].map(([k, v]) => `${k}=${v}`).join('; '), ...(body ? {'content-length': body.length} : {})}}, async (res) => {
      try {
        const chunks = [];
        for await (const c of res) chunks.push(c);
        for (const c of res.headers['set-cookie'] || []) { const [, k, v] = /^([^=]+)=([^;]*)/.exec(c); jar.set(k, v); }
        resolve({status: res.statusCode, headers: res.headers, body: Buffer.concat(chunks)});
      } catch (e) { reject(e); }
    });
    req.on('error', reject);
    req.end(body);
  });
  const csrf = /name="csrf" value="([^"]+)"/.exec((await call('GET', '/', {})).body.toString())?.[1];
  const login = await call('POST', '/login', {'content-type': 'application/x-www-form-urlencoded'},
    Buffer.from(new URLSearchParams({csrf, username: USER, password}).toString()));
  if (login.status !== 302 || jar.size < 2) throw new Error(`Miniflux sign-in failed (${login.status})`);

  const proxy = http.createServer(async (req, res) => {
    try {
      const chunks = [];
      for await (const c of req) chunks.push(c);
      let body = Buffer.concat(chunks);
      if (/x-www-form-urlencoded/.test(req.headers['content-type'] || '')) body = Buffer.from(body.toString().replaceAll(encodeURIComponent(MASK), token));
      const r = await call(req.method, req.url, req.headers, body.length ? body : undefined);
      const headers = {...r.headers};
      for (const h of ['set-cookie', 'x-frame-options', 'content-security-policy', 'content-length', 'transfer-encoding', 'connection']) delete headers[h];
      let out = r.body;
      if (/^text\/html/.test(headers['content-type'] || '')) {
        out = Buffer.from(out.toString().replaceAll(token, MASK).replace(/<meta http-equiv="Content-Security-Policy"[^>]*>/, ''));
      }
      res.writeHead(r.status, headers);
      res.end(out);
    } catch (e) { res.writeHead(502); res.end(e.message); }
  });
  await new Promise((resolve, reject) => { proxy.on('error', reject); proxy.listen(ports.proxy, '127.0.0.1', resolve); });
  return {url: `http://127.0.0.1:${ports.proxy}`,
    feed: async () => { const [f] = await api('GET', '/feeds'); return f && {etag: f.etag_header, errors: f.parsing_error_count}; }};
}
