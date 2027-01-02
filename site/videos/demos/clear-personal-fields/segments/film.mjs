// clear-personal-fields: one continuous take on the stage's frame page.
//
// Ada closes her account, and the accountant still needs her orders. Finn
// signed up and never ordered. Three rules on one table: who reads an email,
// which columns are emptied 30 days after closing, and when a deleted row goes.
// The film moves the two dates back in SQL and says so. The pass line is the
// host's own log. The take stops when an answer is not what the voice says.
import {beat, consoleIn, cut, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const DANA = {name: 'Dana', role: 'manager', color: '#39c5cf'}, SAM = {name: 'Sam', role: 'packing', color: '#e3b341'};
const TRAIL = `SELECT op, JSON_VALUE(after, '$.name') AS name,\n  JSON_VALUE(before, '$.email') AS email_before, JSON_VALUE(after, '$.email') AS email_after\nFROM dbo.__history WHERE entity_id = '{"id":1}' ORDER BY id`;
const ORDERS = 'SELECT o.id AS order_id, c.name AS customer, SUM(i.quantity * p.price) AS amount\nFROM orders o JOIN customers c ON c.id = o.customer_id\n  JOIN order_items i ON i.order_id = o.id JOIN products p ON p.id = i.product_id\nWHERE c.id = 1 GROUP BY o.id, c.name';

// Before the recording starts: Ada's address was corrected once through the
// API, and the first answer, which the film opens on.
export const setup = async (d) => {
  const fix = await stageClient(d).act('graphql-dana', {query: 'mutation { customers(update: { id: 1, email: "ada.park@example.com" }) }'});
  must(Number(fix.data?.customers) === 1, `Ada's address is corrected (${JSON.stringify(fix)})`);
  return consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request: ORDERS}, {width: 1100});
};

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const cf = () => d.cf();
  const main = consoleIn(d, cf);
  const ask = (caller, request, more = {}) => ({title: 'GraphQL', endpoint: 'POST /graphql', caller, action: `graphql-${caller.name.toLowerCase()}`, request, ...more});
  const sql = (request, more = {}) => ({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request, ...more});
  const light = (i) => cf().evaluate((k) => window.mark(k), i);
  const log = {endpoint: 'shop', text: true};
  const settings = () => showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark]'), {cover: false});
  const consoleBack = (c) => cut(d, async () => { await showMain(d, page, () => typeof window.consoleSet === 'function', {cover: false}); await main.set(c); });
  const amounts = (rows) => rows.map((r) => Number(r.amount).toFixed(2)).join();

  must(amounts(d.prep.rows) === '313.00,64.50' && d.prep.rows.every((r) => r.customer === 'Ada Park'), `two orders of Ada's (${JSON.stringify(d.prep)})`);
  await main.open();
  const n1 = beat(d, 'n1');
  await n1.at(8200); // "They're linked"
  await main.set({...log, title: 'SQL Server', request: 'DELETE FROM customers WHERE id = 1', action: 'delete-ada'});
  const refused = await main.click();
  must(refused.text?.includes('REFERENCE constraint') && refused.text.includes('dbo.orders'), `SQL Server refuses to delete Ada (${JSON.stringify(refused)})`);
  await n1.said;

  // --- Hide ---------------------------------------------------------------------------------
  const people = {rows: {path: 'data.customers.data', title: 'customers'}};
  await cut(d, settings);
  const n2 = beat(d, 'n2');
  await n2.at(6000); await light(0); // "we hide emails"
  await n2.said;
  await consoleBack(ask(SAM, '{\n  customers(sort: [id_asc]) { data { id name email } }\n}', people));
  const n3 = beat(d, 'n3');
  await n3.at(900);
  const sam = await main.run();
  must(!sam.errors && sam.data.customers.data.length === 4 && sam.data.customers.data.every((c) => c.name && c.email === null), `Sam gets names and no email (${JSON.stringify(sam)})`);
  await n3.said;

  // --- Ada closes, Finn is deleted --------------------------------------------------------
  const today = new Date().toISOString().slice(0, 10);
  await cut(d, () => main.set(ask(DANA, `mutation {\n  customers(update: { id: 1, closed_at: "${today}" })\n}`)));
  const n4 = beat(d, 'n4');
  await n4.at(1900);
  const closed = await main.click();
  must(Number(closed.data?.customers) === 1, `Ada's account is closed (${JSON.stringify(closed)})`);
  await n4.said;
  await main.set(ask(DANA, 'mutation {\n  customers(delete: { id: 4 })\n}'));
  const n5 = beat(d, 'n5');
  await n5.at(2100);
  const gone = await main.click();
  must(Number(gone.data?.customers) === 1, `Finn is deleted (${JSON.stringify(gone)})`);
  await n5.said;

  await cut(d, () => main.set(sql(TRAIL)));
  const n6 = beat(d, 'n6');
  await n6.at(700);
  const kept = JSON.stringify((await main.run()).rows);
  must(kept.includes('ada@example.com') && kept.includes('ada.park@example.com'), `the history holds both addresses (${kept})`);
  await n6.said;

  // --- The rules ------------------------------------------------------------------------------
  const early = await stage.act('pass'); // the rules go into the settings and the host starts with them
  must(early.text.includes('0 rows purged') && early.text.includes('0 rows cleared'), `nothing is due yet (${early.text})`);
  await cut(d, settings);
  const n7 = beat(d, 'n7');
  await n7.at(1500); await light(1);
  await n7.at(6300); await light(2);
  await n7.said;

  // --- Clear and delete ------------------------------------------------------------------------
  await consoleBack({...log, title: 'SQL Server', request: 'UPDATE customers SET closed_at = DATEADD(day, -31, closed_at),\n  deleted_at = DATEADD(day, -31, deleted_at)', action: 'age'});
  const n8 = beat(d, 'n8');
  await n8.at(3200);
  await main.click();
  await n8.at(6600);
  await main.set({...log, title: 'Terminal', endpoint: 'the host, restarted', request: 'dotnet BifrostHost.dll', action: 'pass'});
  const a = await main.click();
  must(a.text?.includes('1 rows purged, 0 tables skipped, 0 rows failed') && a.text.includes('1 rows cleared'), `the pass deletes one row and clears one (${JSON.stringify(a)})`);
  await n8.said;

  await cut(d, () => main.set(sql('SELECT id, name, email, closed_at FROM customers ORDER BY id')));
  const n9 = beat(d, 'n9');
  await n9.at(600);
  const left = (await main.run()).rows;
  must(left.map((r) => r.id).join() === '1,2,3' && left[0].name === '' && left[0].email === '' && left[1].name === 'Ben Ortiz', `Ada's row is empty and Finn's is gone (${JSON.stringify(left)})`);
  await n9.said;

  await cut(d, () => main.set(sql(ORDERS)));
  const n10 = beat(d, 'n10');
  await n10.at(600);
  const orders = (await main.run()).rows;
  must(amounts(orders) === '313.00,64.50' && orders.every((r) => r.customer === ''), `both orders keep their amounts (${JSON.stringify(orders)})`);
  await n10.said;
  await d.hold('payoff: the orders stay, the person is gone', 500);

  await cut(d, () => main.set(sql(TRAIL)));
  const n11 = beat(d, 'n11');
  await n11.at(600);
  const trail = (await main.run()).rows;
  must(!JSON.stringify(trail).includes('@') && !JSON.stringify(trail).includes('Ada') && trail.at(-1).op === 'clear', `no address is left in the history (${JSON.stringify(trail)})`);
  await n11.said;

  await cut(d, settings);
  const n12 = beat(d, 'n12');
  await n12.at(300); await light(0);
  await n12.at(2200); await light(1);
  await n12.at(3900); await light(2);
  await n12.said;
  await d.sleep(400);
  d.mark('tagline');
}
