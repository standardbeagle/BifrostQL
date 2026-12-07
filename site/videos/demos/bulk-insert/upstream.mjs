// Upstream for bulk-insert: the engine spawns this, waits for the frame page
// on PORT, records, then SIGTERMs it.
//
// Off camera it builds the films' host (hosts/BifrostHost) and creates the
// Gridwise SQL Server database on the shared test container, with 200 meters
// and last week's readings for two utilities. The host starts through the
// actions below, so its ready time is measured.
//
// The host runs with auth on: JwtSettings:Bearer with a signing key made for
// this take, read by the host from its environment (never written to a
// file). The importer's token carries its utility as a `utility` claim; the
// metadata names that claim (tenant-context-key) and puts tenant-filter on
// dbo.Reading, so the server stamps every inserted row with it.
//
// Tonight's readings come from one deterministic list (readingAt). The
// console's write actions send real requests to the host as the importer:
//   loop-insert   the first LOOP readings, one GraphQL insert request each,
//                 in order, as a row-at-a-time importer does;
//   batch-insert  the next BATCH readings as one reading_batch document;
//   bad-batch     BATCH more, one of them (BAD_INDEX) naming a meter that
//                 does not exist.
// The console times each Run in the browser; nothing here reports a speed.
// The host logs BifrostQL.BulkBatch at Debug, so the take can show which
// path the batch ran (bulk-log).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
import {runUpstream, devToken, HOST_PROJECT} from '../../stage/stage.mjs';
import {consolePage, settingsPage} from '../../stage/console-page.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORTS = {frame: Number(process.env.PORT || 5331), host: 5333};
export const WORK = path.join(here, 'out', '.work', 'stage');
export const LOOP = 500;
export const BATCH = 5000;
export const BAD_INDEX = 3117;
export const NIGHT = '2026-12-05';
export const UTILITY = 2;

// The metadata, as it appears in the host's appsettings.json.
export const TENANT_KEY = ':root { tenant-context-key: utility }';
export const BATCH_RULE = 'dbo.Reading { batch-max-size: 5000; tenant-filter: UtilityId }';
export const STAMP_RULE = 'dbo.Reading.LoadedOn { populate: created-on }';
export const METADATA = [TENANT_KEY, BATCH_RULE, STAMP_RULE];

// Reading i of tonight: 200 meters, one reading each per 15-minute slot.
const pad = (n) => String(n).padStart(2, '0');
export function readingAt(i) {
  const meter = (i % 200) + 1, slot = Math.floor(i / 200);
  const readAt = `${NIGHT}T${pad(Math.floor(slot / 4) % 24)}:${pad((slot % 4) * 15)}:00`;
  const kwh = (0.1 + ((meter * 53 + slot * 17) % 900) / 1000).toFixed(3);
  return {meterId: meter, readAt, kwh};
}
const literal = (r) => `{ meterId: ${r.meterId}, readAt: "${r.readAt}", kwh: ${r.kwh} }`;
const NOTE = '  # no UtilityId, no LoadedOn: the server sets both';
export const singleDoc = (r) => `mutation {\n  reading(insert: ${literal(r)})\n}`;
const batchDoc = (rows) => `mutation {\n${NOTE}\n  reading_batch(actions: [\n${rows.map((r) => `    { insert: ${literal(r)} }`).join(',\n')}\n  ])\n}`;
// A batch as the console shows it: the first two and the last action, the
// rest elided with their count (the request sent holds every one); `bad`
// shows the bad action in its place instead of the second.
function batchShown(rows, bad = -1) {
  const head = bad >= 0
    ? [`    { insert: ${literal(rows[0])} },`, `    … ${fmt(bad - 1)} more …`, `    { insert: ${literal(rows[bad])} },  # no meter ${rows[bad].meterId}`, `    … ${fmt(rows.length - bad - 2)} more …`]
    : [`    { insert: ${literal(rows[0])} },`, `    { insert: ${literal(rows[1])} },`, `    … ${fmt(rows.length - 3)} more readings …`];
  // (the bad action's comment names its meter only: a longer one wrapped the line; its index, as the server
  // counts from 0, is the error's actionIndex and the readout)
  return `mutation {\n${NOTE}\n  reading_batch(actions: [\n${head.join('\n')}\n    { insert: ${literal(rows.at(-1))} }\n  ])\n}`;
}
const fmt = (n) => n.toLocaleString('en-US');
const range = (from, n) => Array.from({length: n}, (_, k) => readingAt(from + k));
const BATCH_ROWS = range(LOOP, BATCH);
const BAD_ROWS = range(LOOP + BATCH, BATCH).map((r, k) => (k === BAD_INDEX ? {...r, meterId: 9999} : r));

await runUpstream('bulk-insert', WORK, async (stage) => {
  stage.build({projects: [HOST_PROJECT]});

  const db = stage.database('sqlserver', 'gridwise', {name: 'Gridwise',
    schema: [path.join(here, 'db', 'schema.sql')]});
  stage.state.db = {name: db.name, loop: LOOP, batch: BATCH, night: NIGHT, utility: UTILITY, badIndex: BAD_INDEX,
    single: singleDoc(readingAt(0)), batchShown: batchShown(BATCH_ROWS), badShown: batchShown(BAD_ROWS, BAD_INDEX)};

  // The host's bearer settings (the key reaches it only through its
  // environment) and the importer's token, carrying its utility.
  const bearer = {Issuer: 'gridwise-dev', Audience: 'gridwise-import'};
  const devSigningKey = crypto.randomBytes(32).toString('hex');
  const IMPORTER = devToken({sub: 'nightly-import', issuer: bearer.Issuer, audience: bearer.Audience, key: devSigningKey,
    claims: {utility: String(UTILITY)}});
  const auth = {Authorization: `Bearer ${IMPORTER}`};
  stage.actions['claims'] = async () => ({claims: JSON.parse(Buffer.from(IMPORTER.split('.')[1], 'base64url').toString('utf8'))});

  stage.routes['/console'] = async () => ({body: consolePage({title: 'GraphQL'})});

  let host = null;
  let hostLine = '';
  const startHost = async () => {
    host = await stage.startHost('host', {db, port: PORTS.host, provider: 'sqlserver', metadata: METADATA,
      settings: {BifrostQL: {DisableAuth: false}, JwtSettings: {Bearer: bearer},
        Logging: {LogLevel: {Default: 'Warning', 'Microsoft.Hosting.Lifetime': 'Information', 'BifrostQL.BulkBatch': 'Debug'}}},
      env: {JwtSettings__Bearer__SigningKey: devSigningKey}, readyHeaders: auth, project: HOST_PROJECT});
    hostLine = `$ dotnet BifrostHost.dll  ✓ ready in ${(host.readyMs / 1000).toFixed(1)} s`;
    return {url: host.url, readyMs: host.readyMs, line: hostLine};
  };
  stage.actions['start-host'] = async () => hostReady;
  // The host's appsettings.json as it is on disk, password masked; the two
  // reading lines marked. The signing key is not in the file.
  // Started here, before the frame page is served (its ready time is still
  // the measured one); the film's start-host call gets this host.
  const hostReady = startHost();
  stage.routes['/settings'] = async () => {
    const a = JSON.parse(fs.readFileSync(host.appsettings, 'utf8'));
    if (a.JwtSettings?.Bearer?.SigningKey) throw new Error('the signing key leaked into the host appsettings.json');
    a.ConnectionStrings.bifrost = a.ConnectionStrings.bifrost.replace(/(Password|Pwd)=[^;]*/i, '$1=•••');
    delete a.Logging;
    delete a.BifrostQL.Path; delete a.BifrostQL.Playground;
    return {body: settingsPage('appsettings.json', 'the BifrostQL host · password masked', a,
      {mark: [BATCH_RULE, STAMP_RULE], footer: hostLine, size: 22, collapse: ['ConnectionStrings', 'JwtSettings']})};
  };

  // A SELECT for the console: rows keyed by the select list's column names.
  stage.actions['sql-rows'] = async ({sql}) => {
    const columns = sql.replace(/^SELECT\s+(TOP\s+\d+\s+)?/i, '').split(/\s+FROM\s+/i)[0].split(/,(?![^(]*\))/).map((c) => c.trim().split(/\s+AS\s+/i).pop());
    const out = db.sql(`SET NOCOUNT ON;\n${sql}\nGO\n`);
    const rows = out.split('\n').map((l) => l.replace(/\r$/, '')).filter((l) => l.trim())
      .map((l) => Object.fromEntries(l.split('\t').map((v, i) => [columns[i], v.trim()])));
    return {columns, rows};
  };
  const post = async (query) => (await fetch(`${host.graphql}`, {method: 'POST',
    headers: {'Content-Type': 'application/json', ...auth}, body: JSON.stringify({query})})).json();
  // One request per reading, each awaited before the next. The answer is the
  // last request's, with the count of inserts that returned a new id.
  stage.actions['loop-insert'] = async () => {
    let last = null, inserted = 0;
    for (let i = 0; i < LOOP; i++) {
      last = await post(singleDoc(readingAt(i)));
      if (last.errors) return last;
      if (last.data?.reading != null) inserted++;
    }
    return {data: {reading: last.data.reading}, requests: LOOP, inserted};
  };
  stage.actions['batch-insert'] = async () => post(batchDoc(BATCH_ROWS));
  stage.actions['bad-batch'] = async () => post(batchDoc(BAD_ROWS));
  // What the host logged about the batch's execution path.
  stage.actions['bulk-log'] = async () => ({lines: fs.readFileSync(path.join(WORK, 'host.log'), 'utf8').split('\n').filter((l) => /Bulk batch/.test(l) || /BulkBatch/.test(l))});

  await hostReady;
  stage.serveFrame(PORTS.frame, {main: '/console', title: 'Gridwise'});
});
