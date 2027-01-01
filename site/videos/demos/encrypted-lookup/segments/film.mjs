// encrypted-lookup: one continuous take on the stage's frame page.
//
//   1. customers in SQL Server, addresses in plain text.
//      Encrypted alone, in a shop of its own, Dana's lookup is refused.
//   2. The one rule in the host's own appsettings.json.
//   3. The three addresses written back through the API; SQL Server has
//      ciphertext and fingerprints.
//   4. Dana finds Ada by her address; Sam sends the same request and sees a
//      masked one.
//   5. The SQL that SQL Server ran for it, and the two limits.
//
// Every request goes to a real host with its person's token; the table is read
// from SQL Server. The take stops when an answer is not what the voice says.
import {beat, consoleIn, cut, showMain, sideFrame, split, stageClient, unsplit, waitSide} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const PLAIN = ['ada@example.com', 'ben@example.com', 'chloe@example.com'];
const TABLE = 'SELECT id, name, LEFT(email, 30) AS email, LEFT(email_bidx, 16) AS email_bidx\nFROM customers ORDER BY id';
const FIND = `{
  customers(filter: { email: { _eq: "ada@example.com" } }) {
    data { id name email }
  }
}`;
const WRITE = `mutation {
  a: customers(update: { id: 1, email: "ada@example.com" })
  b: customers(update: { id: 2, email: "ben@example.com" })
  c: customers(update: { id: 3, email: "chloe@example.com" })
}`;
const DANA = {name: 'Dana', role: 'support', color: '#39c5cf'}, SAM = {name: 'Sam', role: 'warehouse', color: '#e3b341'};

// Asked before the recording starts: the film opens on this answer.
export const setup = (d) => consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request: 'SELECT id, name, email FROM customers ORDER BY id'});

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const cf = () => d.cf();
  const main = consoleIn(d, cf);
  const ask = (caller, request, more = {}) => ({title: 'GraphQL', endpoint: 'POST /graphql', caller, action: `graphql-${caller.name.toLowerCase()}`, request, ...more});
  const sql = (request, more = {}) => ({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request, ...more});

  // --- 1. Plain text ------------------------------------------------------------------------------
  const before = d.prep;
  must(before.rows.map((r) => r.email).join() === PLAIN.join(), `three addresses in plain text (${JSON.stringify(before.rows)})`);
  await main.open(cf().locator('#res table'), {pad: 50});
  const n1 = beat(d, 'n1');
  await n1.said;

  // --- 2. Encryption alone: the lookup is refused ---------------------------------------------------
  await cut(d, () => main.set({title: 'SQL Server', endpoint: 'shop · first try', action: 'sql-alone', request: 'SELECT id, name, LEFT(email, 40) AS email\nFROM customers ORDER BY id'}));
  const n2 = beat(d, 'n2');
  await n2.at(700);
  const alone = await main.run();
  must(alone.rows.length === 3 && alone.rows.every((r) => !r.email.includes('@')), `the first try holds ciphertext only (${JSON.stringify(alone.rows)})`);
  await n2.at(3800);
  await main.set({...ask(DANA, FIND, {hero: {label: 'refused'}}), endpoint: 'POST /graphql · first try', action: 'alone-dana'});
  const lost = await main.click();
  must(lost.errors?.[0].message === 'A requested column may not be used in a filter, sort, or aggregate.', `Dana's lookup is refused (${JSON.stringify(lost)})`);
  await n2.said;

  // --- 3. The rule --------------------------------------------------------------------------------------
  await cut(d, () => showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark="0"]'), {cover: false}));
  const n3 = beat(d, 'n3');
  await n3.at(8500);
  await cf().evaluate(() => window.mark(0));
  await n3.said;

  // --- 4. Written once through the API ----------------------------------------------------------
  await cut(d, async () => {
    await showMain(d, page, () => typeof window.consoleSet === 'function', {cover: false});
    await main.set(ask(DANA, WRITE));
  });
  const n4 = beat(d, 'n4');
  await n4.at(4700);
  const written = await main.click();
  must(!written.errors && [written.data.a, written.data.b, written.data.c].map(Number).join() === '1,2,3', `the three rows are written (${JSON.stringify(written)})`);
  await n4.at(6900);
  await main.set(sql(TABLE));
  const after = await main.run();
  must(after.rows.length === 3 && after.rows.every((r) => !r.email.includes('@') && /^[0-9a-f]{16}$/.test(r.email_bidx)), `ciphertext and fingerprints (${JSON.stringify(after.rows)})`);
  await n4.said;
  await d.hold('payoff: no address left in the table', 600);

  // --- 5. Dana finds her, Sam sees a mask --------------------------------------------------------
  await cut(d, () => main.set(ask(DANA, FIND, {hero: {path: 'data.customers.data.0.email', label: 'email', small: true}})));
  const n5 = beat(d, 'n5');
  await n5.at(2600);
  const dana = await main.click();
  must(dana.data?.customers.data.length === 1 && dana.data.customers.data[0].name === 'Ada Park' && dana.data.customers.data[0].email === PLAIN[0], `Dana finds Ada with her address (${JSON.stringify(dana)})`);
  await n5.said;

  const other = consoleIn(d, () => sideFrame(d));
  await cut(d, async () => {
    await split(d, `${page}?sam`, 0.5);
    await waitSide(d);
    await other.set(ask(SAM, FIND, {hero: {path: 'data.customers.data.0.email', label: 'email', small: true}}));
  });
  const n6 = beat(d, 'n6');
  await n6.at(4200);
  const sam = await other.run();
  must(!sam.errors && sam.data.customers.data.length === 1 && sam.data.customers.data[0].name === 'Ada Park' && sam.data.customers.data[0].email === 'a••••@example.com', `Sam finds Ada with a masked address (${JSON.stringify(sam)})`);
  await n6.said;
  await d.hold('payoff: one lookup, two views', 600);

  // --- 6. What SQL Server ran, and the limits ------------------------------------------------------
  await cut(d, async () => {
    await unsplit(d);
    await showMain(d, `${page}?sql`, () => typeof window.consoleSet === 'function', {cover: false});
    await main.set(sql("-- the last lookup, from SQL Server's plan cache", {action: 'sql-ran', text: true}));
  });
  const n7 = beat(d, 'n7');
  await n7.at(700);
  const ran = (await main.run()).text;
  must(/\[email_bidx\] = @p0/.test(ran) && !ran.includes('@example.com'), `the lookup compares the fingerprint (${ran})`);
  await n7.said;

  await cut(d, () => main.set(ask(DANA, '{\n  customers(filter: { email: { _contains: "ada" } }) {\n    data { id name }\n  }\n}', {hero: {label: 'refused'}})));
  const n8 = beat(d, 'n8');
  await n8.at(3600);
  const part = await main.click();
  must(part.errors?.[0].extensions?.code === 'ACCESS_DENIED', `searching for a part is refused (${JSON.stringify(part)})`);
  await n8.said;
  await d.sleep(500);
  d.mark('tagline');
}
