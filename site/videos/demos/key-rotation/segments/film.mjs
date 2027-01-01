// key-rotation: one continuous take on the stage's frame page.
//
//   1. Encrypted addresses in SQL Server, and the key each row is on.
//   2. The shop's traffic starts: two readers and a writer, every answer checked.
//   3. Dana may not rotate the key; Kim does. No process restarts.
//   4. A new customer on key 2 beside Ada on key 1, both readable.
//   5. Kim's sweep moves the old rows while the writer works; a second sweep
//      finds nothing left. The traffic's counts, Ada's row before and now, and
//      the key files that have to stay.
//
// The take stops when an answer is not the one the narration claims. Counts on
// screen are this take's own.
import {beat, consoleIn, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const DANA = {name: 'Dana', role: 'support', color: '#e3b341'}, KIM = {name: 'Kim', role: 'key-admin', color: '#39c5cf'};
const VERSIONS = 'SELECT LEFT(email, 4) AS starts_with, COUNT(*) AS customers\nFROM customers GROUP BY LEFT(email, 4) ORDER BY starts_with;';
const byKey = (a) => Object.fromEntries(a.rows.map((r) => [r.starts_with, Number(r.customers)]));

// Asked before the recording starts: the film opens on this answer.
export const setup = (d) => consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows', request: "SELECT TOP 3 id, name, CONCAT(LEFT(email, 26), '...') AS email\nFROM customers ORDER BY id;"}, {width: 1260});

export default async function run(d) {
  const stage = stageClient(d);
  const main = consoleIn(d, () => d.cf());
  const sql = (request, more = {}) => ({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows', request, ...more});
  const admin = (caller, what, more = {}) => ({title: 'Admin', endpoint: "the host's own endpoint", caller, action: `admin-${caller.name.toLowerCase()}`, request: `POST /admin/keys/${what}`, ...more});
  const started = (await stage.state()).host.readyMs; // a restart would set it anew

  // --- 1. Which key is a row on? ---------------------------------------------------------
  const rows = d.prep;
  await main.open(null, {ms: 5000});
  const n1 = beat(d, 'n1');
  must(rows.rows.length === 3 && rows.rows.every((r) => r.email.startsWith('AgEA')), `the addresses are encrypted under key 1 (${JSON.stringify(rows)})`);
  await n1.said;
  await main.set(sql(VERSIONS));
  const n2 = beat(d, 'n2');
  await n2.at(1500);
  const start = byKey(await main.run());
  must(start.AgEA === 1200 && Object.keys(start).length === 1, `all 1,200 rows are on key 1 (${JSON.stringify(start)})`);
  await n2.said;

  // --- 2. Traffic -------------------------------------------------------------------------
  const TRAFFIC = {title: "The shop's traffic", endpoint: 'POST /graphql', request: 'two readers: read an address, then look it up\none writer: store an address again'};
  await stage.act('traffic-start');
  await main.set({...TRAFFIC, action: 'traffic'});
  const n3 = beat(d, 'n3');
  for (const at of [900, 2200, 3500, 4800]) { await n3.at(at); await main.run(); }
  await n3.said;

  // --- 3. Rotate ----------------------------------------------------------------------------
  await main.set(admin(DANA, 'rotate', {hero: {path: 'status', label: 'HTTP', bad: true, small: true}}));
  const n4 = beat(d, 'n4');
  await n4.at(4300);
  const no = await main.click();
  must(no.status === 403, `Dana may not rotate (${JSON.stringify(no)})`);
  await n4.at(7000);
  await main.set(admin(KIM, 'rotate', {hero: {path: 'now', label: 'current key', small: true}}));
  const turned = await main.click();
  must(turned.status === 200 && turned.before === 1 && turned.now === 2, `Kim rotates from 1 to 2 (${JSON.stringify(turned)})`);
  await n4.said;
  await d.hold('payoff: rotated, nothing restarted', 500);

  // --- 4. Old and new, side by side --------------------------------------------------------
  await main.set({title: 'GraphQL', endpoint: 'POST /graphql', caller: DANA, action: 'graphql-dana',
    request: 'mutation {\n  customers(insert: { name: "Dev Shah", email: "dev@example.com" })\n}'});
  const n5 = beat(d, 'n5');
  await n5.at(900);
  const dev = await main.run();
  must(!dev.errors && Number(dev.data.customers) > 1200, `Dev is added (${JSON.stringify(dev)})`);
  await n5.at(3400);
  await main.set(sql(VERSIONS));
  const mixed = byKey(await main.run());
  must(mixed.AgEA > 0 && mixed.AgIA > 0, `both keys are in the table (${JSON.stringify(mixed)})`);
  await n5.at(6900);
  await main.set({title: 'GraphQL', endpoint: 'POST /graphql', caller: DANA, action: 'graphql-dana', rows: [{path: 'data.customers.data', title: 'customers', tone: {email: '#3fb950'}}],
    request: '{\n  customers(filter: { email: { _in: ["ada@example.com", "dev@example.com"] } }) {\n    data { name email }\n  }\n}'});
  const both = await main.run();
  must(both.data?.customers.data.map((c) => c.email).sort().join() === 'ada@example.com,dev@example.com', `Ada and Dev are both readable (${JSON.stringify(both)})`);
  await n5.said;

  // --- 5. The sweep --------------------------------------------------------------------------
  await main.set(admin(KIM, 'sweep', {rows: [{path: 'batches', title: 'batches'}]}));
  const n6 = beat(d, 'n6');
  await n6.at(1400);
  const swept = await main.click();
  const sum = (a, k) => a.batches.reduce((n, b) => n + b[k], 0);
  must(swept.status === 200 && sum(swept, 'reEncrypted') > 0 && sum(swept, 'affected') < sum(swept, 'reEncrypted'), `the sweep skips rows the writer changed (${JSON.stringify(swept)})`);
  await n6.said;
  await main.set(sql(VERSIONS));
  const n7 = beat(d, 'n7');
  await n7.at(700);
  const end = byKey(await main.run());
  must(end.AgIA === 1201 && !end.AgEA, `every row is on key 2 (${JSON.stringify(end)})`);
  await n7.at(8200);
  await main.set(admin(KIM, 'sweep', {rows: [{path: 'batches', title: 'batches', tone: {reEncrypted: '#3fb950'}}]}));
  const again = await main.run();
  must(sum(again, 'reEncrypted') === 0, `nothing is left (${JSON.stringify(again)})`);
  await n7.said;

  await main.set({...TRAFFIC, action: 'traffic-stop'});
  const n8 = beat(d, 'n8');
  await n8.at(600);
  const {count} = await main.run();
  must(count.reads > 100 && count.lookups > 100 && count.writes > 50 && count.wrong === 0 && count.failed === 0, `no read was wrong and no write failed (${JSON.stringify(count)})`);
  await n8.at(5200);
  await main.set({title: "Ada's row", endpoint: 'SQL Server', action: 'ada', request: 'SELECT email, email_bidx FROM customers WHERE id = 1;'});
  const ada = await main.run();
  must(ada.moved && ada.sameLookup, `Ada's ciphertext changed and her lookup column did not (${JSON.stringify(ada)})`);
  must((await stage.state()).host.readyMs === started, 'the host is the one the film began with');
  await n8.said;
  await main.set({title: 'Key directory', endpoint: "the host's disk", action: 'keys', request: 'ls keys/'});
  const n9 = beat(d, 'n9');
  await n9.at(700);
  const files = await main.run();
  must(files.rows.length === 2, `both key files are still there (${JSON.stringify(files)})`);
  await n9.said;
  await d.hold('payoff: every customer on key 2', 500);
  d.mark('tagline');
}
