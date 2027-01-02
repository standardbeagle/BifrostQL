// The Bifrost stage: everything a narrated demo needs running behind the
// camera, brought up for one take and torn down after it.
//
//   - a database on the shared test containers (docker-compose.test.yml:
//     SQL Server 51433, Postgres 55440, MySQL 53306) under a TestDatabases-style
//     name (bft_<utc>_<host>_<pid>_<seq>_<purpose>, so the test sweep reaps one a
//     crashed take leaves behind), or a SQLite file in the demo's work dir;
//   - BifrostQL hosts (src/BifrostQL.Host, or any host project) with their own
//     appsettings.json in a per-take content root, restartable on camera after a
//     metadata edit;
//   - the desktop UI (bifrostui --headless) bound to the same database;
//   - a Vite dev server for a demo's own web app;
//   - the frame page the agnt engine records: it holds the app in an iframe
//     named `app`; a segment names it with "contentFrame": "app", so the
//     engine's stagecraft (labels, camera, lane, wipe) targets it and a raw
//     segment gets the full toolbox with no agnt proxy in front of BifrostQL. A second iframe gives a split screen.
//
// A demo's upstream.mjs builds a Stage, starts what it needs, then calls
// stage.serveFrame(PORT) and stage.holdUntilSignal(). The engine spawns that
// upstream, waits on the frame page, records, and SIGTERMs it; the stage then
// stops every process it started and drops its database.
//
// Segments reach the stage over HTTP on the frame port (GET /__stage/state,
// POST /__stage/<action>), so a take can restart a host, run SQL or read a row
// count without importing the upstream's process state.
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import {spawn, spawnSync} from 'node:child_process';
import {fileURLToPath} from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
export const REPO = path.resolve(here, '..', '..', '..');

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const log = (...a) => console.log('[stage]', ...a);

// --- database engines -------------------------------------------------------

export const ENGINES = {
  sqlserver: {
    container: process.env.BIFROST_MSSQL_CONTAINER || 'bifrost-mssql',
    port: Number(process.env.BIFROST_MSSQL_PORT || 51433),
    user: 'sa',
    password: process.env.BIFROST_MSSQL_PASSWORD || 'Bifrost!CI!Test1234',
  },
  postgres: {
    container: process.env.BIFROST_PG_CONTAINER || 'bifrost-pg',
    port: Number(process.env.BIFROST_PG_PORT || 55440),
    user: 'postgres',
    password: process.env.BIFROST_PG_PASSWORD || 'bifrost_ci_test',
  },
  mysql: {
    container: process.env.BIFROST_MYSQL_CONTAINER || 'bifrost-mysql',
    port: Number(process.env.BIFROST_MYSQL_PORT || 53306),
    user: 'root',
    password: process.env.BIFROST_MYSQL_PASSWORD || 'bifrost_ci_test',
  },
};

// TestDatabaseName's shape (tests/BifrostQL.TestDb/TestDatabaseName.cs), so the
// shared sweep treats a stage database like a test database: dropped when its
// owner pid is gone and it is older than the grace period.
let seq = 0;
export function testDbName(purpose) {
  const t = new Date().toISOString().replace(/[-:T]/g, '').slice(0, 14);
  const host = crypto.createHash('sha256').update(os.hostname().toUpperCase()).digest('hex').slice(0, 6);
  const p = purpose.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 20) || 'db';
  return `bft_${t}_${host}_${process.pid}_${(seq++ & 0xffff).toString(16).padStart(4, '0')}_${p}`;
}

// The `docker` arguments that run an engine's own client inside its container.
// Every client is told the bytes are UTF-8: node writes stdin as UTF-8, and a
// client left to its own default reads them in that. The mysql client's latin1
// default double-encoded every non-ASCII seed value ("Søren" stored as
// "SÃ¸ren"); sqlcmd and psql follow the container's locale, which an image
// need not set.
export function sqlClientArgs(engine, {db} = {}) {
  const e = ENGINES[engine];
  if (engine === 'sqlserver') {
    return ['exec', '-i', e.container, '/opt/mssql-tools18/bin/sqlcmd', '-S', 'localhost', '-U', e.user, '-P', e.password,
      '-C', '-b', '-I', '-h', '-1', '-W', '-s', '\t', '-f', '65001', ...(db ? ['-d', db] : []), '-i', '/dev/stdin'];
  }
  if (engine === 'postgres') {
    return ['exec', '-i', '-e', 'PGCLIENTENCODING=UTF8', e.container, 'psql', '-U', e.user, '-v', 'ON_ERROR_STOP=1', '-qtAX', '-F', '\t', ...(db ? ['-d', db] : [])];
  }
  if (engine === 'mysql') {
    return ['exec', '-i', '-e', `MYSQL_PWD=${e.password}`, e.container, 'mysql', '--default-character-set=utf8mb4', '-u', e.user, '-N', '-B', ...(db ? [db] : [])];
  }
  throw new Error(`runSql: unknown engine ${engine}`);
}

// The runners stop a test database nothing has used for a while
// (docker-compose.test.yml), so a stage starts the engine it needs, as a bare
// `dotnet test` does (LocalTestServices). A container named by
// BIFROST_*_CONTAINER is the caller's own: never started here.
const started = new Set();
export function ensureEngine(engine) {
  const e = ENGINES[engine];
  if (started.has(engine) || e.container !== {sqlserver: 'bifrost-mssql', postgres: 'bifrost-pg', mysql: 'bifrost-mysql'}[engine]) return;
  const up = spawnSync('docker', ['inspect', '-f', '{{.State.Health.Status}}', e.container], {encoding: 'utf8'});
  if (up.stdout?.trim() !== 'healthy') {
    log('starting', e.container);
    const r = spawnSync('docker', ['compose', '-f', path.join(REPO, 'docker-compose.test.yml'), 'up', '-d', '--wait', engine], {encoding: 'utf8'});
    if (r.status !== 0) throw new Error(`could not start ${e.container} (exit ${r.status}):\n${(r.stderr || '').slice(-2000)}`);
  }
  started.add(engine);
}

// Run SQL inside the engine's container (its own client, no driver needed on
// the host). Throws with the client's output on failure.
export function runSql(engine, sql, {db} = {}) {
  const args = sqlClientArgs(engine, {db});
  const r = spawnSync('docker', args, {input: sql, encoding: 'utf8', maxBuffer: 64 << 20});
  if (r.status !== 0) throw new Error(`${engine} SQL failed (exit ${r.status}):\n${(r.stdout || '').slice(-2000)}\n${(r.stderr || '').slice(-2000)}`);
  return r.stdout;
}

// A fresh database. Returns {engine, name, conn (ADO.NET connection string),
// display (the same with the password masked), sql(text) → stdout, drop()}.
//
// `name` gives the database a fixed name the viewer can read (e.g. Hartwell)
// instead of the test-sweep name: a leftover from a crashed take is dropped
// first, so only one take at a time may use it (renders hold a lock).
export function createDatabase(engine, purpose, {name: fixed} = {}) {
  if (engine === 'sqlite') {
    throw new Error('createDatabase: use stage.sqliteDb(file) for SQLite');
  }
  ensureEngine(engine);
  const e = ENGINES[engine];
  const name = fixed || testDbName(purpose);
  if (fixed && !/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(fixed)) throw new Error(`createDatabase: bad database name ${fixed}`);
  if (fixed && engine === 'sqlserver') {
    runSql(engine, `IF DB_ID('${name}') IS NOT NULL BEGIN ALTER DATABASE [${name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [${name}]; END\nGO\n`);
  } else if (fixed && engine === 'postgres') {
    runSql(engine, `DROP DATABASE IF EXISTS "${name}" WITH (FORCE);`);
  } else if (fixed) {
    runSql(engine, `DROP DATABASE IF EXISTS \`${name}\`;`);
  }
  if (engine === 'sqlserver') {
    runSql(engine, `CREATE DATABASE [${name}];\nGO\nALTER DATABASE [${name}] SET RECOVERY SIMPLE;\nGO\n`);
  } else if (engine === 'postgres') {
    runSql(engine, `CREATE DATABASE "${name}";`);
  } else {
    runSql(engine, `CREATE DATABASE \`${name}\`;`);
  }
  const conn = engine === 'sqlserver'
    ? `Server=127.0.0.1,${e.port};Database=${name};User Id=${e.user};Password=${e.password};TrustServerCertificate=True;Encrypt=False`
    : engine === 'postgres'
      ? `Host=127.0.0.1;Port=${e.port};Database=${name};Username=${e.user};Password=${e.password}`
      : `Server=127.0.0.1;Port=${e.port};Database=${name};User Id=${e.user};Password=${e.password};AllowPublicKeyRetrieval=True;SslMode=Preferred`;
  // Which database this take made: a fixed name may belong to the next take by
  // the time this one's teardown runs, and that one must stay.
  // MySQL keeps no creation time or id of a database, so the stage notes its own.
  const note = `${process.pid}-${Date.now()}`;
  const mine = !fixed ? '' : engine === 'sqlserver'
    ? `name = '${name}' AND CONVERT(varchar(23), create_date, 126) = '${/\d{4}-\d\d-\d\dT[\d:.]+/.exec(runSql(engine, `SELECT CONVERT(varchar(23), create_date, 126) FROM sys.databases WHERE name = '${name}';\nGO\n`))[0]}'`
    : engine === 'postgres'
      ? `oid = ${/\b\d+\b/.exec(runSql(engine, `SELECT 'oid ' || oid FROM pg_database WHERE datname = '${name}';`))[0]}`
      : `name = '${name}' AND note = '${note}'`;
  if (fixed && engine === 'mysql') {
    runSql(engine, `CREATE DATABASE IF NOT EXISTS bifrost_stage; CREATE TABLE IF NOT EXISTS bifrost_stage.made (name VARCHAR(64) PRIMARY KEY, note VARCHAR(64) NOT NULL); REPLACE INTO bifrost_stage.made VALUES ('${name}', '${note}');`);
  }
  const catalog = {sqlserver: 'sys.databases', postgres: 'pg_database', mysql: 'bifrost_stage.made'}[engine];
  const stillMine = () => !fixed || /\bstill-mine\b/.test(runSql(engine, `SELECT 'still-mine' FROM ${catalog} WHERE ${mine};${engine === 'sqlserver' ? '\nGO\n' : ''}`));
  const db = {
    engine, name, conn,
    display: conn.replace(/(Password=)[^;]*/i, '$1•••'),
    sql: (text) => runSql(engine, text, {db: name}),
    drop: () => {
      try {
        if (!stillMine()) return log('not dropped, a later take made its own:', name);
        if (engine === 'sqlserver') runSql(engine, `ALTER DATABASE [${name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;\nGO\nDROP DATABASE [${name}];\nGO\n`);
        else if (engine === 'postgres') runSql(engine, `DROP DATABASE IF EXISTS "${name}" WITH (FORCE);`);
        else runSql(engine, `DROP DATABASE IF EXISTS \`${name}\`;`);
        log('dropped', name);
      } catch (err) { log('drop failed (the test sweep will reap it):', name, err.message.split('\n')[0]); }
    },
  };
  log('created', engine, name);
  return db;
}

// --- processes ---------------------------------------------------------------

// Throws when something already listens on the port (a process a crashed take
// left behind would otherwise answer the readiness probe for this one). Waits
// up to `waitMs` for a port a restart just released.
export async function portFree(port, {waitMs = 5000} = {}) {
  const deadline = Date.now() + waitMs;
  for (;;) {
    const free = await new Promise((resolve) => {
      const s = net.createServer().once('error', () => resolve(false))
        .once('listening', () => s.close(() => resolve(true))).listen(port, '127.0.0.1');
    });
    if (free) return;
    if (Date.now() > deadline) throw new Error(`port ${port} is in use: a process from an earlier take? (ss -ltnp | grep :${port})`);
    await sleep(200);
  }
}

async function httpOk(url,{method = 'GET', body, headers = {}, accept = () => true, timeoutMs = 3000} = {}) {
  try {
    const res = await fetch(url, {method, body, headers, signal: AbortSignal.timeout(timeoutMs)});
    if (!res.ok) return false;
    const text = await res.text();
    return accept(text) ? text : false;
  } catch { return false; }
}

// Whether an anonymous POST is answered with this status.
async function answers(url, status) {
  try { return (await fetch(url, {method: 'POST', signal: AbortSignal.timeout(3000)})).status === status; } catch { return false; }
}

export async function gql(url, query, variables, headers = {}) {
  const res = await fetch(url, {method: 'POST', headers: {'Content-Type': 'application/json', ...headers},
    body: JSON.stringify({query, variables}), signal: AbortSignal.timeout(30000)});
  const json = await res.json();
  if (json.errors?.length) throw new Error(`GraphQL error: ${json.errors.map((e) => e.message).join('; ')}`);
  return json.data;
}

const SCHEMA_PROBE = '{ _dbSchema { dbName } }';

export class Stage {
  constructor({name, workDir, roots = []}) {
    this.name = name;
    this.workDir = workDir;
    this.roots = roots; // other checkouts whose processes reapOrphans may kill
    fs.mkdirSync(workDir, {recursive: true});
    this.procs = new Map();
    this.reapOrphans();
    this.dbs = [];
    this.state = {};       // published to segments at GET /__stage/state
    this.actions = {};     // POST /__stage/<name> handlers a demo registers
    this.routes = {};      // GET <path> → async (url) => {type, body}: a demo's own pages
    this.cores = Number(process.env.FLEET_RUN_CORES || 4);
  }

  // --- build ----------------------------------------------------------------
  // dotnet projects (Release of nothing: Debug, one TFM) and, for the desktop
  // UI, its SPA. Skipped per item when BIFROST_STAGE_SKIP_BUILD=1.
  // `pnpm`: install the workspace (a demo's Vite app imports workspace
  // packages from source); the SPA build installs it too.
  // `root`: another checkout of the repo to build instead of this one (a film
  // that shows an older build beside this one); `exit: false` keeps going in
  // build-only mode, so a second build() call can follow.
  build({projects = [], spa = false, pnpm = false, root = REPO, exit = true} = {}) {
    if (process.env.BIFROST_STAGE_SKIP_BUILD === '1') return;
    const run = (cmd, args, opts = {}) => {
      log('$', cmd, args.join(' '), root === REPO ? '' : `(in ${root})`);
      const r = spawnSync(cmd, args, {cwd: root, stdio: 'inherit', ...opts});
      if (r.status !== 0) throw new Error(`${cmd} ${args.join(' ')} failed (exit ${r.status})`);
    };
    // CI: after a change of packages pnpm replaces node_modules, and without a
    // terminal it refuses to unless told that nobody is there to answer.
    const unattended = {env: {...process.env, CI: 'true'}};
    if (pnpm && !spa) run('pnpm', ['install', '--frozen-lockfile', '--prefer-offline'], unattended);
    if (spa) {
      // The repo's one SPA build (skips itself when its inputs are unchanged).
      // A stale bundle records a grid of NULLs. It hashes inputs with git
      // ls-files, so a synced copy needs `git init` once (remote.sh does it).
      run('bash', ['scripts/build-ui-spa.sh'], unattended);
    }
    for (const p of projects) {
      const [proj, tfm] = Array.isArray(p) ? p : [p, 'net10.0'];
      // At most 4 MSBuild nodes: 8 on a cold build outgrew the render's memory
      // booking and MSBuild lost its child nodes (MSB4166).
      run('dotnet', ['build', proj, '-f', tfm, '-v', 'q', '--nologo', `-m:${Math.min(this.cores, 4)}`]);
    }
    // remote.sh builds first with BIFROST_STAGE_BUILD_ONLY=1, then records with
    // BIFROST_STAGE_SKIP_BUILD=1: the engine gives the upstream 20 s to serve its
    // frame page, and a cold build (after a rebase) takes minutes.
    if (exit && process.env.BIFROST_STAGE_BUILD_ONLY === '1') {
      log('build only: done');
      process.exit(0);
    }
  }

  // --- databases --------------------------------------------------------------
  database(engine, purpose, {schema = [], seed = [], name} = {}) {
    const db = createDatabase(engine, purpose, {name});
    this.dbs.push(db);
    const t0 = Date.now();
    for (const s of [...schema, ...seed]) db.sql(typeof s === 'function' ? s() : fs.existsSync(s) ? fs.readFileSync(s, 'utf8') : s);
    if (schema.length || seed.length) log(`seeded ${db.name} in ${Date.now() - t0} ms`);
    return db;
  }

  sqliteDb(file, {schema = [], seed = []} = {}) {
    fs.rmSync(file, {force: true});
    for (const s of [...schema, ...seed]) {
      const text = typeof s === 'function' ? s() : fs.existsSync(s) ? fs.readFileSync(s, 'utf8') : s;
      const r = spawnSync('sqlite3', [file], {input: text, encoding: 'utf8'});
      if (r.status !== 0) throw new Error(`sqlite3 failed: ${r.stderr}`);
    }
    return {engine: 'sqlite', name: path.basename(file), conn: `Data Source=${file}`, display: `Data Source=${path.basename(file)}`,
      sql: (text) => spawnSync('sqlite3', ['-tabs', file], {input: text, encoding: 'utf8'}).stdout, drop: () => {}};
  }

  // --- generic process --------------------------------------------------------
  // Spawn `cmd args` in its own process group, log to <workDir>/<id>.log, and
  // wait until `ready()` returns truthy. Returns {proc, readyMs}.
  async spawn(id, cmd, args, {env = {}, cwd = REPO, ready, timeoutMs = 120000} = {}) {
    await this.stopProc(id);
    const logFile = path.join(this.workDir, `${id}.log`);
    const fd = fs.openSync(logFile, 'w');
    const t0 = Date.now();
    const child = spawn(cmd, args, {cwd, env: {...process.env, ...env}, stdio: ['ignore', fd, fd], detached: true});
    fs.closeSync(fd);
    const entry = {id, child, logFile, exited: null};
    child.on('exit', (code, sig) => { entry.exited = sig || code; });
    this.procs.set(id, entry);
    fs.writeFileSync(path.join(this.workDir, `${id}.pid`), String(child.pid));
    while (Date.now() - t0 < timeoutMs) {
      if (entry.exited !== null) break;
      const ok = ready ? await ready() : true;
      if (ok) {
        const readyMs = Date.now() - t0;
        log(`${id} ready in ${readyMs} ms`);
        return {child, readyMs, value: ok};
      }
      await sleep(150);
    }
    const tail = fs.readFileSync(logFile, 'utf8').split('\n').slice(-40).join('\n');
    throw new Error(`${id} did not become ready (${entry.exited !== null ? 'exited ' + entry.exited : 'timeout'}); ${logFile}:\n${tail}`);
  }

  // A take the engine aborts can kill this upstream before stop() runs, and
  // the processes it started (their own process groups) live on holding their
  // ports. spawn() leaves <id>.pid in the work dir; at the next bring-up, kill
  // every recorded group whose leader still runs a command from this repo.
  reapOrphans() {
    for (const f of fs.readdirSync(this.workDir).filter((n) => n.endsWith('.pid'))) {
      const pidFile = path.join(this.workDir, f);
      const pid = Number(fs.readFileSync(pidFile, 'utf8'));
      fs.rmSync(pidFile, {force: true});
      let cmdline = '';
      try { cmdline = fs.readFileSync(`/proc/${pid}/cmdline`, 'utf8'); } catch { continue; }
      if (![REPO, ...this.roots].some((r) => cmdline.includes(r))) continue;
      try { process.kill(-pid, 'SIGKILL'); log(`reaped ${f.replace(/\.pid$/, '')} (pid ${pid}) left by an earlier take`); } catch { /* gone */ }
    }
  }

  async stopProc(id) {
    const e = this.procs.get(id);
    if (!e) return;
    this.procs.delete(id);
    fs.rmSync(path.join(this.workDir, `${id}.pid`), {force: true});
    if (e.exited !== null) return;
    try { process.kill(-e.child.pid, 'SIGTERM'); } catch { /* gone */ }
    for (let i = 0; i < 40 && e.exited === null; i++) await sleep(100);
    if (e.exited === null) { try { process.kill(-e.child.pid, 'SIGKILL'); } catch { /* gone */ } }
  }

  // --- BifrostQL host -----------------------------------------------------------
  // Runs a built host project (default src/BifrostQL.Host) with its own content
  // root holding the appsettings.json written here, so the project's checked-in
  // appsettings never leak into a take. `settings` is merged into
  // {ConnectionStrings: {bifrost}, BifrostQL: {...}}; `metadata` is the
  // BifrostQL:Metadata rule list. restartHost(id, {metadata}) rewrites the file
  // and restarts: what an operator does after editing metadata. A host with
  // auth on (settings.BifrostQL.DisableAuth false plus JwtSettings) answers an
  // anonymous probe with 401: pass `readyHeaders` (a bearer token, devToken).
  // A host whose callers sign in on camera has no such token: `readyStatus: 401`.
  async startHost(id, {db, port, provider, metadata = [], settings = {}, project = 'src/BifrostQL.Host', tfm = 'net10.0',
    ports = [], env = {}, environment = 'Development', readyQuery = SCHEMA_PROBE, readyHeaders = {}, readyStatus} = {}) {
    const root = path.join(this.workDir, id);
    fs.mkdirSync(root, {recursive: true});
    const appsettings = {
      ConnectionStrings: {bifrost: db.conn},
      Logging: {LogLevel: {Default: 'Warning', 'Microsoft.Hosting.Lifetime': 'Information'}},
      BifrostQL: {Path: '/graphql', Playground: '/graphiql', DisableAuth: true,
        ...(provider ? {Provider: provider} : {}), Metadata: metadata, ...(settings.BifrostQL || {})},
      ...Object.fromEntries(Object.entries(settings).filter(([k]) => k !== 'BifrostQL')),
    };
    const file = path.join(root, 'appsettings.json');
    fs.writeFileSync(file, JSON.stringify(appsettings, null, 2) + '\n');
    const asm = path.basename(project);
    const dll = path.join(REPO, project, 'bin', 'Debug', tfm, `${asm}.dll`);
    if (!fs.existsSync(dll)) throw new Error(`${dll} is missing: stage.build({projects: ['${project}']}) first`);
    const url = `http://127.0.0.1:${port}`;
    await this.stopProc(id); // a restart: free our own port first
    for (const p of [port, ...ports]) await portFree(p); // ports: the others its settings open
    const spec = {db, port, ports, provider, metadata, settings, project, tfm, env, environment, readyQuery, readyHeaders, readyStatus};
    const {readyMs} = await this.spawn(id, 'dotnet', [dll, '--contentRoot', root, '--urls', url], {
      env: {ASPNETCORE_ENVIRONMENT: environment, DOTNET_NOLOGO: '1', ...env},
      ready: () => readyStatus ? answers(`${url}/graphql`, readyStatus) : httpOk(`${url}/graphql`, {method: 'POST', headers: {'Content-Type': 'application/json', ...readyHeaders},
        body: JSON.stringify({query: readyQuery}), accept: (t) => t.includes('"data"') && !t.includes('"errors"')}),
    });
    // The command as run, relative to the repo, for a lane to show verbatim.
    const command = `dotnet ${path.relative(REPO, dll)} --contentRoot ${path.relative(REPO, root)} --urls ${url}`;
    const host = {id, url, graphql: `${url}/graphql`, appsettings: file, readyMs, spec, command};
    this.state[id] = {url, graphql: host.graphql, readyMs, appsettings: file, metadata};
    this[`_host_${id}`] = host;
    return host;
  }

  // A host's appsettings.json as it is on disk, for a settings page: the
  // password masked, and the lines no film is about left out. Throws when a
  // secret from the host's environment stands in the file.
  shownSettings(id) {
    const h = this[`_host_${id}`];
    if (!h) throw new Error(`no host ${id}`);
    const text = fs.readFileSync(h.appsettings, 'utf8');
    for (const [k, v] of Object.entries(h.spec.env)) {
      if (/key|secret|password/i.test(k) && String(v).length > 15 && text.includes(v)) throw new Error(`${k} leaked into ${id}'s appsettings.json`);
    }
    const a = JSON.parse(text.replace(/((?:Password|Pwd)=)[^;"]*/gi, '$1•••'));
    delete a.Logging;
    delete a.BifrostQL.Path; delete a.BifrostQL.Playground;
    return a;
  }

  async restartHost(id, {metadata} = {}) {
    const h = this[`_host_${id}`];
    if (!h) throw new Error(`no host ${id}`);
    return this.startHost(id, {...h.spec, ...(metadata ? {metadata} : {})});
  }

  // The actions a console page's requests go through: `sql` (a SQL Server
  // statement), `sql-rows` (a SELECT, answered as {columns, rows} keyed by the
  // select list's names), and with `people` (signedIn) `graphql-<person>` (the
  // request sent to `graphql` with that person's token) and `claims`.
  consoleActions({db, graphql, people}) {
    const run = (sql) => db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    this.actions['sql'] = async ({sql}) => ({out: run(sql)});
    this.actions['sql-rows'] = async ({sql}) => {
      const columns = selectColumns(sql);
      const rows = run(sql).split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim()).map((l) => l.split('\t'));
      // A list this can't read would film a table with the wrong headings.
      const odd = rows.find((r) => r.length !== columns.length);
      if (odd) throw new Error(`sql-rows read ${columns.length} columns (${columns.join(', ')}) but a row has ${odd.length}: ${odd.join(' | ')}`);
      return {columns, rows: rows.map((r) => Object.fromEntries(r.map((v, i) => [columns[i], v.trim()])))};
    };
    if (!people) return;
    this.actions['claims'] = async () => people.claims;
    for (const [who, headers] of Object.entries(people.headers)) {
      this.actions[`graphql-${who}`] = async ({query}) => (await fetch(graphql, {method: 'POST',
        headers: {'Content-Type': 'application/json', ...headers}, body: JSON.stringify({query})})).json();
    }
  }

  // --- desktop UI ---------------------------------------------------------------
  uiDll(root = REPO) {
    const dll = path.join(root, 'src', 'BifrostQL.UI', 'bin', 'Debug', 'net10.0', 'bifrostui.dll');
    if (!fs.existsSync(dll)) throw new Error(`${dll} is missing: stage.build({projects: ['src/BifrostQL.UI'], spa: true}) first`);
    if (!fs.existsSync(path.join(path.dirname(dll), 'wwwroot', 'index.html'))) throw new Error('BifrostQL.UI has no wwwroot: build with spa: true');
    return dll;
  }

  // The UI's credential vault for this take (its master key is the sibling
  // file, so nothing touches ~/.config/bifrost).
  vaultPath(id) {
    const vault = path.join(this.workDir, id, 'vault.json.enc');
    fs.mkdirSync(path.dirname(vault), {recursive: true});
    return vault;
  }

  // Save `db` in the UI's vault the way an operator does:
  //   bifrostui vault add <name> --provider ... --password-stdin
  // The password goes in on stdin, never argv. Returns the command as typed
  // (the take's vault path left off) and how long it took.
  vaultAdd(id, {db, name, tags = []}) {
    const e = ENGINES[db.engine];
    if (!e) throw new Error(`vaultAdd: unknown engine ${db.engine}`);
    const args = ['vault', 'add', name, '--provider', db.engine, '--host', '127.0.0.1', '--port', String(e.port),
      '--database', db.name, '--username', e.user, '--password-stdin',
      ...(db.engine === 'sqlserver' ? ['--trust-server-certificate'] : []),
      ...tags.flatMap((t) => ['--tag', t])];
    const t0 = Date.now();
    // --vault is a root option: it goes before the subcommand.
    const r = spawnSync('dotnet', [this.uiDll(), '--vault', this.vaultPath(id), ...args], {
      input: `${e.password}\n`, encoding: 'utf8', env: {...process.env, DOTNET_NOLOGO: '1'}});
    if (r.status !== 0) throw new Error(`bifrostui vault add failed: ${(r.stderr || r.stdout || '').trim().split('\n')[0]}`);
    const ms = Date.now() - t0;
    log(`vault add ${name} in ${ms} ms`);
    return {ms, command: `bifrostui ${args.join(' ')}`, out: (r.stdout || '').trim()};
  }

  // bifrostui --headless on loopback, optionally with the HTTP bridge (SQL
  // console). Metadata rules reach it through BifrostQL__Metadata__N keys.
  //
  // With `connect: true` (default) the server starts bound to `db` (the
  // connection string argument), and a fresh tab opens straight on its editor
  // (the health check names the startup connection). To show a first run from
  // the welcome screen, save the database with vaultAdd() and start with
  // `connect: false`; the welcome screen then lists the vault entry and one
  // click connects it.
  // `root`: run the desktop UI built in another checkout (see build()).
  async startUi(id, {db, port, connect = true, httpBridge = false, metadata = [], env = {}, root = REPO} = {}) {
    const dll = this.uiDll(root);
    const url = `http://127.0.0.1:${port}`;
    await this.stopProc(id); // a restart: free our own port first
    await portFree(port);
    const menv = Object.fromEntries(metadata.map((m, i) => [`BifrostQL__Metadata__${i}`, m]));
    const vault = this.vaultPath(id);
    const {readyMs} = await this.spawn(id, 'dotnet', [dll, ...(connect ? [db.conn] : []), '--headless', '--port', String(port), '--vault', vault,
      ...(httpBridge ? ['--enable-http-bridge'] : [])], {
      env: {DOTNET_NOLOGO: '1', ...menv, ...env},
      ready: connect
        ? async () => (await httpOk(`${url}/api/health`, {accept: (t) => t.includes('"connected":true')}))
          && httpOk(`${url}/graphql`, {method: 'POST', headers: {'Content-Type': 'application/json'},
            body: JSON.stringify({query: SCHEMA_PROBE}), accept: (t) => t.includes('"data"') && !t.includes('"errors"')})
        : () => httpOk(`${url}/api/health`),
    });
    this.state[id] = {url, readyMs};
    return {id, url, graphql: `${url}/graphql`, readyMs};
  }

  // --- a demo's web app (Vite dev server) ------------------------------------------
  // `config` is the app's vite config file; Vite comes from the workspace
  // (packages/@bifrostql/react's devDependency), so a demo app needs no
  // package.json or lockfile entry of its own.
  async startVite(id, {config, port, env = {}}) {
    const vite = path.join(REPO, 'packages', '@bifrostql', 'react', 'node_modules', 'vite', 'bin', 'vite.js');
    if (!fs.existsSync(vite)) throw new Error(`${vite} is missing: pnpm install first`);
    const url = `http://127.0.0.1:${port}`;
    await this.stopProc(id); // a restart: free our own port first
    await portFree(port);
    const {readyMs} = await this.spawn(id, process.execPath, [vite, '--config', config, '--port', String(port), '--strictPort', '--host', '127.0.0.1'], {
      cwd: path.dirname(config), env,
      ready: () => httpOk(`${url}/`),
    });
    this.state[id] = {url, readyMs};
    return {id, url, readyMs};
  }

  // The last `n` lines a started process printed (e.g. Vite's hmr line, to show
  // it as it really appeared).
  logTail(id, n = 5) {
    const f = path.join(this.workDir, `${id}.log`);
    if (!fs.existsSync(f)) return [];
    // eslint-disable-next-line no-control-regex
    return fs.readFileSync(f, 'utf8').replace(/\x1b\[[0-9;]*m/g, '').split('\n').filter((l) => l.trim()).slice(-n);
  }

  // --- frame page + control channel -------------------------------------------------
  // `solo`: the take opens on the side app alone, full frame (as __stage.solo()).
  serveFrame(port, {main, side = '', title = 'BifrostQL', solo = false} = {}) {
    const page = FRAME_HTML(main, side, title, solo);
    const server = http.createServer(async (req, res) => {
      try {
        const u = new URL(req.url, 'http://x');
        if (u.pathname === '/' || u.pathname === '/index.html') {
          res.writeHead(200, {'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store'});
          return res.end(page);
        }
        if (this.routes[u.pathname]) {
          // A demo's own page (e.g. a schema view), served beside the frame.
          const r = await this.routes[u.pathname](u);
          const type = r.type || 'text/html; charset=utf-8';
          // A binary body (a clip) answers byte ranges: Chromium seeks a
          // <video> only when the server does, and resets to 0 otherwise.
          if (Buffer.isBuffer(r.body)) {
            const size = r.body.length;
            const m = /^bytes=(\d*)-(\d*)$/.exec(req.headers.range || '');
            if (m && (m[1] || m[2])) {
              const start = m[1] ? Number(m[1]) : Math.max(0, size - Number(m[2]));
              const end = m[1] && m[2] ? Math.min(Number(m[2]), size - 1) : size - 1;
              if (start >= size || start > end) { res.writeHead(416, {'Content-Range': `bytes */${size}`}); return res.end(); }
              res.writeHead(206, {'Content-Type': type, 'Accept-Ranges': 'bytes', 'Content-Range': `bytes ${start}-${end}/${size}`,
                'Content-Length': end - start + 1, 'Cache-Control': 'no-store'});
              return res.end(r.body.subarray(start, end + 1));
            }
            res.writeHead(200, {'Content-Type': type, 'Accept-Ranges': 'bytes', 'Content-Length': size, 'Cache-Control': 'no-store'});
            return res.end(r.body);
          }
          res.writeHead(200, {'Content-Type': type, 'Cache-Control': 'no-store'});
          return res.end(r.body);
        }
        if (u.pathname === '/__stage/log') {
          res.writeHead(200, {'Content-Type': 'application/json'});
          return res.end(JSON.stringify(this.logTail(u.searchParams.get('id'), Number(u.searchParams.get('n') || 5))));
        }
        if (u.pathname === '/__stage/state') {
          res.writeHead(200, {'Content-Type': 'application/json'});
          return res.end(JSON.stringify(this.state));
        }
        const m = u.pathname.match(/^\/__stage\/([\w-]+)$/);
        if (m && req.method === 'POST' && this.actions[m[1]]) {
          let body = '';
          for await (const c of req) body += c;
          const out = await this.actions[m[1]](body ? JSON.parse(body) : {});
          res.writeHead(200, {'Content-Type': 'application/json'});
          return res.end(JSON.stringify(out ?? {}));
        }
        res.writeHead(404); res.end();
      } catch (e) {
        log('action failed:', e.message);
        res.writeHead(500, {'Content-Type': 'application/json'});
        res.end(JSON.stringify({error: e.message}));
      }
    });
    server.listen(port, '127.0.0.1');
    this.frameServer = server;
    log(`frame page on http://127.0.0.1:${port}/  main=${main}${side ? ' side=' + side : ''}`);
    return `http://127.0.0.1:${port}/`;
  }

  // --- lifetime ---------------------------------------------------------------------
  async stop() {
    if (this._stopping) return;
    this._stopping = true;
    this.frameServer?.close();
    // All at once: the engine exits right after its SIGTERM, and a slow
    // one-by-one teardown can be cut off (reapOrphans covers that case).
    await Promise.all([...this.procs.keys()].map((id) => this.stopProc(id)));
    for (const db of this.dbs) db.drop();
    log('stopped');
  }

  // Keep the upstream alive until the engine SIGTERMs it, then tear down.
  holdUntilSignal() {
    const bye = async (sig) => { log('signal', sig); await this.stop(); process.exit(0); };
    for (const s of ['SIGTERM', 'SIGINT', 'SIGHUP']) process.on(s, () => bye(s));
    process.on('uncaughtException', async (e) => { console.error(e); await this.stop(); process.exit(1); });
  }
}

// The films' shared BifrostQL host project (hosts/BifrostHost: the
// template's Program.cs, the whole app) and that file, for a page to show.
export const HOST_PROJECT = 'site/videos/hosts/BifrostHost';
export const hostProgram = () => fs.readFileSync(path.join(REPO, HOST_PROJECT, 'Program.cs'), 'utf8').replace(/\r/g, '');

// An HS256 JWT for a host whose JwtSettings:Bearer holds a development
// SigningKey (with its Issuer and Audience): `sub` and `role` claims, which
// the host maps to the caller's id and roles (a role is also a grant, so a
// column's write-requires accepts it). For takes only: the key is made per
// take and never leaves it.
// `claims`: extra claims (a tenant, a display name) signed into the token.
export function devToken({sub, roles = [], issuer, audience, key, ttlSec = 3600, name, claims = {}}) {
  const b64 = (o) => Buffer.from(typeof o === 'string' ? o : JSON.stringify(o)).toString('base64url');
  const now = Math.floor(Date.now() / 1000);
  const body = `${b64({alg: 'HS256', typ: 'JWT'})}.${b64({sub, ...(name ? {name} : {}), ...claims, role: roles, iss: issuer, aud: audience, iat: now, nbf: now, exp: now + ttlSec})}`;
  return `${body}.${crypto.createHmac('sha256', key).update(body).digest('base64url')}`;
}

// The people a film signs in as, for a host with auth on. `people` maps an
// action name to {name, roles, claims}; the returned `tokens`, `headers` and
// `claims` (decoded from the token itself) have the same keys. Pass `host`
// ({settings, env}) to startHost: the signing key is random per take and
// reaches the host only through its environment, never its appsettings.json.
export function signedIn({issuer, audience, people}) {
  const key = crypto.randomBytes(32).toString('hex');
  const each = (f) => Object.fromEntries(Object.entries(people).map(([sub, p]) => [sub, f(sub, p)]));
  const tokens = each((sub, p) => devToken({sub, issuer, audience, key, ...p}));
  return {
    tokens,
    headers: each((sub) => ({Authorization: `Bearer ${tokens[sub]}`})),
    claims: each((sub) => JSON.parse(Buffer.from(tokens[sub].split('.')[1], 'base64url').toString('utf8'))),
    host: {
      settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: {Issuer: issuer, Audience: audience}}},
      env: {JwtSettings__Bearer__SigningKey: key},
    },
  };
}

// The column names of a SELECT list: the text after AS, else the expression.
export const selectColumns = (sql) => sql.replace(/^\s*SELECT\s+(TOP\s+\d+\s+)?/i, '').split(/\s+FROM\s+/i)[0]
  .split(/,(?![^(]*\))/).map((c) => c.trim().split(/\s+AS\s+/i).pop());

// The settings and environment that let a host's chat call a real model through
// model-proxy.mjs, which has to be running. The host trusts the proxy's
// certificate beside the machine's own; the key it sends is this run's token.
export function modelAccess(model, port = 5440) {
  const dir = path.join(os.homedir(), 'work/scratch/bifrost-videos/model-proxy');
  if (!fs.existsSync(path.join(dir, 'token'))) throw new Error('no model proxy: start site/videos/stage/model-proxy.mjs first');
  const bundle = path.join(dir, 'bundle.crt');
  fs.writeFileSync(bundle, fs.readFileSync('/etc/ssl/certs/ca-certificates.crt', 'utf8') + fs.readFileSync(path.join(dir, 'proxy.crt'), 'utf8'));
  return {
    chat: {Model: model, MaxTokens: 4096, BaseUrl: `https://localhost:${port}`},
    env: {ANTHROPIC_API_KEY: fs.readFileSync(path.join(dir, 'token'), 'utf8').trim(), SSL_CERT_FILE: bundle},
  };
}

// Bring a stage up from a demo's upstream script with teardown on any failure.
export async function runUpstream(name, workDir, up, {roots = []} = {}) {
  const stage = new Stage({name, workDir, roots});
  stage.holdUntilSignal();
  try {
    await up(stage);
  } catch (e) {
    console.error('[stage] bring-up failed:', e.stack || e.message);
    await stage.stop();
    process.exit(1);
  }
  return stage;
}

// The page the engine records. #main is the content frame the engine's
// stagecraft targets; #side is a second app for split screens. window.__stage
// switches layouts from a segment (d.page.evaluate).
const FRAME_HTML = (main, side, title, solo = false) => `<!DOCTYPE html><html><head><meta charset="utf-8"><title>${title}</title>
<style>
  html,body{margin:0;height:100%;background:#0b0e14;overflow:hidden}
  iframe{position:fixed;top:0;border:0;background:#fff;height:100%}
  #main{left:0;width:100%}
  #side{display:none;right:0;width:50%}
  #rule{display:none;position:fixed;top:0;bottom:0;width:6px;background:#0b0e14;z-index:5}
  body.split #main{width:calc(var(--split,50%) - 3px)}
  body.split #side{display:block;width:calc(100% - var(--split,50%) - 3px)}
  body.split #rule{display:block;left:calc(var(--split,50%) - 3px)}
  body.solo-side #main{display:none} body.solo-side #side{display:block;width:100%;left:0}
  body.preload #side{display:block;left:100%;right:auto;width:calc(100% - var(--split,50%) - 3px)}
  #cover{position:fixed;left:0;top:0;width:100%;height:100%;z-index:4;pointer-events:none;display:none;transition:opacity .12s}
</style></head><body${solo ? ' class="solo-side"' : ''}>
<iframe id="main" name="app" src="${main}"></iframe>
<div id="rule"></div>
<iframe id="side" name="__stage_side" src="${side || 'about:blank'}"></iframe>
<img id="cover" alt="">
<script>
  window.__stage = {
    split(url, frac) {
      const s = document.getElementById('side');
      if (url && s.getAttribute('src') !== url) s.setAttribute('src', url);
      document.body.style.setProperty('--split', Math.round((frac || 0.5) * 1000) / 10 + '%');
      document.body.className = 'split';
    },
    unsplit() { document.body.className = ''; },
    // The side app alone, full frame (after preload(url, 0) it is ready at that width).
    solo() { document.body.className = 'solo-side'; },
    // Same URL: a no-op unless reload is set (a page whose content changed on disk).
    show(url, reload = false) {
      const m = document.getElementById('main');
      if (m.getAttribute('src') !== url) m.setAttribute('src', url);
      else if (reload) m.contentWindow.location.reload();
    },
    side(url) { document.getElementById('side').setAttribute('src', url); },
    // Load the side app off screen at its split width, so split() later
    // reveals it ready instead of loading on camera.
    preload(url, frac) {
      const s = document.getElementById('side');
      if (url && s.getAttribute('src') !== url) s.setAttribute('src', url);
      document.body.style.setProperty('--split', Math.round((frac || 0.5) * 1000) / 10 + '%');
      document.body.className = 'preload';
    },
    // Hold a still of the current frame over the apps while one navigates
    // (no blank frame on camera); uncover() fades it out.
    cover(src) { const c = document.getElementById('cover'); c.src = src; c.style.opacity = '1'; c.style.display = 'block'; },
    uncover() { const c = document.getElementById('cover'); c.style.opacity = '0'; setTimeout(() => { c.style.display = 'none'; }, 130); },
  };
</script></body></html>`;
