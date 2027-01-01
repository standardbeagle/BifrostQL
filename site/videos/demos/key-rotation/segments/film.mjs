// key-rotation: one continuous take on the stage's frame page.
//
//   1. Dana's customers through the API, and the same rows encrypted in SQL.
//   2. The one key file behind them, and the 1,200 rows it locks.
//   3. The shop's traffic starts: two readers and a writer, every answer checked.
//   4. Kim makes key 2. No process restarts. Ada on key 1 and a new customer on
//      key 2 are both readable.
//   5. Kim has the old rows moved while the writer works, the traffic's counts,
//      and the key files that have to stay.
//
// The take stops when an answer is not the one the narration claims. Counts on
// screen are this take's own.
import {beat, consoleIn, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const DANA = {name: 'Dana', role: 'support', color: '#e3b341'}, KIM = {name: 'Kim', role: 'key-admin', color: '#39c5cf'};
const VERSIONS = 'SELECT LEFT(email, 4) AS starts_with, COUNT(*) AS customers\nFROM customers GROUP BY LEFT(email, 4) ORDER BY starts_with;';
const byKey = (a) => Object.fromEntries(a.rows.map((r) => [r.starts_with, Number(r.customers)]));
const FIRST = {title: 'GraphQL', endpoint: 'POST /graphql', caller: DANA, action: 'graphql-dana', rows: [{path: 'data.customers.data', title: 'customers'}],
  request: '{\n  customers(filter: { id: { _lte: 3 } }, sort: [id_asc]) {\n    data { id name email }\n  }\n}'};

// Asked before the recording starts: the film opens on this answer.
export const setup = (d) => consoleIn(d, () => d.cf()).first(FIRST, {width: 1000});

export default async function run(d) {
  const stage = stageClient(d);
  const main = consoleIn(d, () => d.cf());
  const sql = (request, more = {}) => ({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows', request, ...more});
  const admin = (what, more = {}) => ({title: 'Admin', endpoint: "the host's own endpoint", caller: KIM, action: 'admin-kim', request: `POST /admin/keys/${what}`, ...more});
  const keyFiles = {title: 'Key directory', endpoint: "the host's disk", action: 'keys', request: 'ls keys/'};
  const started = (await stage.state()).host.readyMs; // a restart would set it anew

  // --- 1. Readable for Dana, not in the table -----------------------------------------------
  await main.open(null, {ms: 4000});
  const n1 = beat(d, 'n1');
  must(d.prep.data?.customers.data[0]?.email === 'ada@example.com', `Dana reads the addresses (${JSON.stringify(d.prep)})`);
  await n1.said;
  await main.set(sql("SELECT TOP 3 id, name, CONCAT(LEFT(email, 26), '...') AS email\nFROM customers ORDER BY id;"));
  const n2 = beat(d, 'n2');
  await n2.at(700);
  const rows = (await main.run()).rows;
  must(rows.length === 3 && rows.every((r) => r.email.startsWith('AgEA')), `the addresses are encrypted under key 1 (${JSON.stringify(rows)})`);
  await n2.said;

  // --- 2. The key, and what it locks ---------------------------------------------------------
  await main.set(keyFiles);
  const n3 = beat(d, 'n3');
  await n3.at(700);
  must((await main.run()).rows.length === 1, 'there is one key file');
  await n3.said;
  await main.set(sql(VERSIONS));
  const n4 = beat(d, 'n4');
  await n4.at(700);
  const start = byKey(await main.run());
  must(start.AgEA === 1200 && Object.keys(start).length === 1, `all 1,200 rows are on key 1 (${JSON.stringify(start)})`);
  await n4.said;

  // --- 3. Traffic -----------------------------------------------------------------------------
  const TRAFFIC = {title: "The shop's traffic", endpoint: 'POST /graphql', request: 'two readers: read an address, then look it up\none writer: store an address again'};
  await stage.act('traffic-start');
  await main.set({...TRAFFIC, action: 'traffic'});
  const n5 = beat(d, 'n5');
  for (const at of [700, 2000, 3300, 4600, 5900]) { await n5.at(at); await main.run(); }
  await n5.said;

  // --- 4. A new key ----------------------------------------------------------------------------
  await main.set(admin('rotate', {hero: {path: 'now', label: 'current key'}}));
  const n6 = beat(d, 'n6');
  await n6.at(6700); // "She runs rotate"
  const turned = await main.click();
  must(turned.status === 200 && turned.before === 1 && turned.now === 2, `Kim moves from key 1 to key 2 (${JSON.stringify(turned)})`);
  await n6.said;
  await d.hold('payoff: a new key, nothing restarted', 500);
  await main.set({title: 'GraphQL', endpoint: 'POST /graphql', caller: DANA, action: 'graphql-dana',
    request: 'mutation {\n  customers(insert: { name: "Dev Shah", email: "dev@example.com" })\n}'});
  const n7 = beat(d, 'n7');
  await n7.at(900);
  const dev = await main.run();
  must(!dev.errors && Number(dev.data.customers) > 1200, `Dev is added (${JSON.stringify(dev)})`);
  await n7.at(3800);
  await main.set({title: 'GraphQL', endpoint: 'POST /graphql', caller: DANA, action: 'graphql-dana', rows: [{path: 'data.customers.data', title: 'customers', tone: {email: '#3fb950'}}],
    request: '{\n  customers(filter: { email: { _in: ["ada@example.com", "dev@example.com"] } }) {\n    data { name email }\n  }\n}'});
  const both = await main.run();
  must(both.data?.customers.data.map((c) => c.email).sort().join() === 'ada@example.com,dev@example.com', `Ada and Dev are both readable (${JSON.stringify(both)})`);
  const mixed = byKey(await stage.act('sql-rows', {sql: VERSIONS}));
  must(mixed.AgEA > 0 && mixed.AgIA > 0, `both keys are in the table (${JSON.stringify(mixed)})`);
  await n7.said;

  // --- 5. The old rows ---------------------------------------------------------------------------
  await main.set(admin('sweep', {rows: [{path: 'batches', title: 'batches'}]}));
  const n8 = beat(d, 'n8');
  await n8.at(1400);
  const swept = await main.click();
  const sum = (k) => swept.batches.reduce((n, b) => n + b[k], 0);
  must(swept.status === 200 && sum('reEncrypted') > 0 && sum('affected') < sum('reEncrypted'), `the old rows move, and a row the writer changed meanwhile is left alone (${JSON.stringify(swept)})`);
  await n8.at(7000);
  await main.set(sql(VERSIONS));
  const end = byKey(await main.run());
  must(end.AgIA === 1201 && !end.AgEA, `every row is on key 2 (${JSON.stringify(end)})`);
  await n8.said;
  await main.set({...TRAFFIC, action: 'traffic-stop'});
  const n9 = beat(d, 'n9');
  await n9.at(500);
  const {count} = await main.run();
  must(count.reads + count.lookups > 2000 && count.writes > 50 && count.wrong === 0 && count.failed === 0, `no read was wrong and no write failed (${JSON.stringify(count)})`);
  must((await stage.state()).host.readyMs === started, 'the host is the one the film began with');
  await n9.said;
  await main.set(keyFiles);
  const n10 = beat(d, 'n10');
  await n10.at(700);
  must((await main.run()).rows.length === 2, 'both key files are still there');
  await n10.said;
  await d.hold('payoff: every customer on key 2', 500);
  d.mark('tagline');
}
