// Upstream for find-it-fix-it: the engine spawns this, waits for the frame
// page on PORT, records, then SIGTERMs it.
//
// The film shows each bug on the build the bug hunt ran against (before.ref,
// 89e63773b) and then on this checkout, with the fix. So it builds the
// desktop UI twice: here, and in the before tree remote.sh puts beside this
// checkout on the runner (../before-<sha>, the commit's own files, built
// with its own SPA). Both builds run at once, on loopback, against the same
// two databases:
//
//   BugHunt (SQL Server) and bughunt (PostgreSQL): the bug hunt's seed (db/),
//   fixed names because the editor shows them.
//
// Four bifrostui --headless processes, each with the HTTP bridge (SQL console,
// the Performance pane): before/after on each engine. The take loads one at a
// time in the frame's side iframe, full frame, and the SQL console (/console)
// joins it on the left to read stored values back with sqlcmd or psql.
//
// Actions (POST /__stage/<name>, body {engine: 'sqlserver'|'postgres', ...}):
//   sql       run a statement, raw client output
//   sql-rows, sql-rows-pg  a SELECT for the console (SQL Server, PostgreSQL)
//   block     SQL Server: hold a row lock in one session, block a second on it
//   unblock   end both sessions (teardown and retakes)
//   workload  run a statement n times (the index advisor's plan cache input)
import fs from 'node:fs';
import path from 'node:path';
import {spawn} from 'node:child_process';
import {fileURLToPath} from 'node:url';
import {runUpstream, REPO, sqlClientArgs} from '../../stage/stage.mjs';
import {consolePage} from '../../stage/console-page.mjs';
import {boardPage} from './board.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5381), msBefore: 5382, msAfter: 5383, pgBefore: 5384, pgAfter: 5385};
export const WORK = path.join(here, 'out', '.work', 'stage');
export const BEFORE_SHA = fs.readFileSync(path.join(here, 'before.ref'), 'utf8').trim();
// remote.sh puts the before tree beside the checkout; BIFROST_BEFORE_ROOT overrides.
export const BEFORE_ROOT = process.env.BIFROST_BEFORE_ROOT || path.resolve(REPO, '..', `before-${BEFORE_SHA}`);

await runUpstream('find-it-fix-it', WORK, async (stage) => {
  if (!fs.existsSync(path.join(BEFORE_ROOT, 'src', 'BifrostQL.UI'))) {
    throw new Error(`no before tree at ${BEFORE_ROOT}: remote.sh sync puts ${BEFORE_SHA} there`);
  }
  stage.build({projects: ['src/BifrostQL.UI'], spa: true, root: BEFORE_ROOT, exit: false});
  stage.build({projects: ['src/BifrostQL.UI'], spa: true});

  const dbs = {
    sqlserver: stage.database('sqlserver', 'bughunt', {name: 'BugHunt', schema: [path.join(here, 'db', 'bughunt.ms.sql')]}),
    postgres: stage.database('postgres', 'bughunt', {name: 'bughunt', schema: [path.join(here, 'db', 'bughunt.pg.sql')]}),
  };
  const ui = async (id, db, port, root) => stage.startUi(id, {db, port, connect: true, httpBridge: true, root});
  const [msBefore, msAfter, pgBefore, pgAfter] = await Promise.all([
    ui('ms-before', dbs.sqlserver, PORTS.msBefore, BEFORE_ROOT),
    ui('ms-after', dbs.sqlserver, PORTS.msAfter, REPO),
    ui('pg-before', dbs.postgres, PORTS.pgBefore, BEFORE_ROOT),
    ui('pg-after', dbs.postgres, PORTS.pgAfter, REPO),
  ]);
  stage.state.ui = {
    sqlserver: {before: msBefore.url, after: msAfter.url},
    postgres: {before: pgBefore.url, after: pgAfter.url},
  };
  stage.state.builds = {before: BEFORE_SHA.slice(0, 9)};
  stage.state.dbs = {sqlserver: dbs.sqlserver.name, postgres: dbs.postgres.name};

  const db = (engine) => {
    const d = dbs[engine || 'sqlserver'];
    if (!d) throw new Error(`no database for engine ${engine}`);
    return d;
  };
  const run = (engine, sql) => (engine === 'postgres' ? db(engine).sql(sql) : db(engine).sql(`SET NOCOUNT ON;\n${sql}\nGO\n`));

  stage.routes['/console'] = async () => ({body: consolePage({title: 'SQL'})});
  const findings = JSON.parse(fs.readFileSync(path.join(here, 'db', 'findings.json'), 'utf8'));
  stage.routes['/board'] = async () => ({body: boardPage(findings, {build: BEFORE_SHA.slice(0, 9)})});
  stage.state.findings = {total: findings.length, fixed: findings.filter((f) => f.fix.length).length,
    p1: findings.filter((f) => f.sev === 'P1').length,
    byId: Object.fromEntries(findings.map((f) => [f.id, {sev: f.sev, fix: f.fix, tests: f.tests}]))};
  stage.actions['sql'] = async ({engine, sql}) => ({out: run(engine, sql)});
  // A SELECT for the console: rows keyed by the select list's column names
  // (the text after AS, else the expression). sql-rows is SQL Server (sqlcmd),
  // sql-rows-pg PostgreSQL (psql): the console sends only {sql}.
  const rows = ({engine, sql}) => {
    const columns = sql.replace(/^\s*SELECT\s+(TOP\s+\d+\s+)?/i, '').split(/\s+FROM\s+/i)[0].split(/,(?![^(]*\))/)
      .map((c) => c.trim().split(/\s+AS\s+/i).pop().replace(/^"|"$/g, ''));
    const out = run(engine, sql);
    const got = out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows: got};
  };
  stage.actions['sql-rows'] = async ({sql}) => rows({engine: 'sqlserver', sql});
  stage.actions['sql-rows-pg'] = async ({sql}) => rows({engine: 'postgres', sql});

  // Two SQL Server sessions: A takes a row lock and holds it, B waits on it.
  // Both are sqlcmd in the container (not bifrostui's sessions, which the
  // Performance pane will not end). Resolves once B is seen waiting.
  const blockers = [];
  const session = (name, sql) => {
    const p = spawn('docker', sqlClientArgs('sqlserver', {db: dbs.sqlserver.name}), {stdio: ['pipe', 'ignore', 'ignore']});
    p.stdin.end(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    blockers.push(p);
    return p;
  };
  stage.actions['block'] = async ({holdSec = 120} = {}) => {
    const upd = 'UPDATE dbo.Product SET InStock = InStock + 1 WHERE ProductId = 2;';
    session('A', `BEGIN TRAN;\n${upd}\nWAITFOR DELAY '00:${String(Math.floor(holdSec / 60)).padStart(2, '0')}:${String(holdSec % 60).padStart(2, '0')}';\nROLLBACK;`);
    await new Promise((r) => setTimeout(r, 800));
    session('B', upd);
    for (let i = 0; i < 100; i++) {
      const out = run('sqlserver', `SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id <> 0 AND database_id = DB_ID('${dbs.sqlserver.name}')`).trim();
      if (Number(out) > 0) return {blocked: Number(out)};
      await new Promise((r) => setTimeout(r, 200));
    }
    throw new Error('block: the second session never waited on the first');
  };
  stage.actions['unblock'] = async () => {
    for (const p of blockers.splice(0)) { try { p.kill('SIGKILL'); } catch { /* gone */ } }
    // The container-side sessions outlive the docker client: end them there.
    run('sqlserver', `DECLARE @k NVARCHAR(MAX) = N'';
SELECT @k += N'KILL ' + CAST(session_id AS NVARCHAR(10)) + N';' FROM sys.dm_exec_sessions
 WHERE database_id = DB_ID('${dbs.sqlserver.name}') AND program_name LIKE N'SQLCMD%' AND session_id <> @@SPID;
EXEC (@k);`);
    return {ok: true};
  };
  stage.actions['workload'] = async ({engine = 'sqlserver', sql, times = 6}) => {
    for (let i = 0; i < times; i++) run(engine, sql);
    return {ran: times};
  };

  stage.serveFrame(PORTS.frame, {main: '/board', side: `${msAfter.url}/product`, solo: true, title: 'BugHunt'});
}, {roots: [BEFORE_ROOT]});
