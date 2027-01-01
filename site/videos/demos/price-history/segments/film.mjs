// price-history: one continuous take on the stage's frame page.
//
// The tent's price moves twice through the API, and the trail names who and
// when; a price set in SQL leaves no row, and the next row shows the gap.
// Requests go to a real host with each person's token. The take stops when an
// answer is not what the voice says.
import {beat, consoleIn, cut, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const DANA = {name: 'Dana', role: 'manager', color: '#39c5cf'}, SAM = {name: 'Sam', role: 'sales', color: '#e3b341'};
const TRAIL = `{
  productsHistory(filter: { entity_id: { _eq: "{\\"id\\":1}" } }, sort: [id_asc]) {
    data { actor changed_at before after }
  }
}`;
const price = (n) => `mutation {\n  products(update: { id: 1, price: ${n} })\n}`;

// Asked before the recording starts: the film opens on this answer.
export const setup = async (d) => {
  await stageClient(d).act('hook', {price: 219});
  return consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request: 'SELECT id, name, price FROM products ORDER BY id'});
};

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const cf = () => d.cf();
  const main = consoleIn(d, cf);
  const ask = (caller, request, more = {}) => ({title: 'GraphQL', endpoint: 'POST /graphql', caller, action: `graphql-${caller.name.toLowerCase()}`, request, ...more});
  const sql = (request, more = {}) => ({title: 'SQL Server', endpoint: 'shop', action: 'sql-rows', request, ...more});
  const settings = () => cut(d, () => showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark]'), {cover: false}));
  const consoleBack = (c) => cut(d, async () => { await showMain(d, page, () => typeof window.consoleSet === 'function', {cover: false}); await main.set(c); });
  const light = (i) => cf().evaluate((k) => window.mark(k), i);
  const table = () => cf().locator('#res table').first();
  const tent = {sql: 'SELECT price FROM products WHERE id = 1', column: 'price', label: 'SQL Server · tent price'};
  const trail = async (n, what) => {
    const a = await main.run();
    const got = a.data?.productsHistory.data.map((r) => `${r.actor} ${JSON.parse(r.before).price}>${JSON.parse(r.after).price}`);
    must(got?.join() === n.join(), `${what} (${JSON.stringify(a)})`);
  };
  const DANA_ROW = 'dana 249>199', SAM_ROW = 'sam 199>219';
  const show = {rows: {path: 'data.productsHistory.data', title: 'trail rows', tone: {actor: '#3fb950'}}};

  // --- 1. Only the new price --------------------------------------------------------------------
  must(d.prep.rows[0].price === '219.00', 'the table shows 219');
  await main.open(table());
  const n1 = beat(d, 'n1');
  await n1.said;
  await stage.act('hook', {price: 249});

  // --- 2. The rules -------------------------------------------------------------------------------------
  await settings();
  const n2 = beat(d, 'n2');
  await n2.at(6200); await light(0);
  await n2.at(10300); await light(1);
  await n2.said;

  // --- 3. Two changes, two names ------------------------------------------------------------------
  await consoleBack(ask(DANA, price(199), {hero: {path: 'data.products', label: 'product changed', small: true}, check: tent}));
  const n3 = beat(d, 'n3');
  await n3.at(6600);
  must(Number((await main.click()).data?.products) === 1 && await main.checked() === '199.00', 'Dana lowers the price');
  await n3.at(8700);
  await main.set(ask(SAM, price(219), {hero: {path: 'data.products', label: 'product changed', small: true}, check: tent}));
  must(Number((await main.click()).data?.products) === 1 && await main.checked() === '219.00', 'Sam raises it');
  await n3.said;
  await cut(d, () => main.set(ask(DANA, TRAIL, show)));
  const n4 = beat(d, 'n4');
  await n4.at(1500);
  await trail([DANA_ROW, SAM_ROW], 'the trail has both changes');
  await n4.said;
  await d.hold('payoff: who, when, from what to what', 600);

  // --- 5. What it leaves out ----------------------------------------------------------------------
  await cut(d, () => main.set(ask(SAM, 'mutation {\n  a: products(update: { id: 1, stock: 7 })\n  b: products(update: { id: 1, price: 219 })\n}',
    {check: {sql: 'SELECT COUNT(*) AS n FROM dbo.__history', column: 'n', label: 'SQL Server · trail rows'}})));
  const n5 = beat(d, 'n5');
  await n5.at(2400);
  const quiet = await main.click();
  must(!quiet.errors && await main.checked() === '2', `a stock change and the same price write no trail row (${JSON.stringify(quiet)})`);
  await n5.said;

  // --- 6. The name can't be sent ------------------------------------------------------------------
  await cut(d, () => main.set(ask(SAM, 'mutation {\n  products(update: { id: 1, price: 218, actor: "dana" })\n}', {hero: {label: 'refused'}, check: tent})));
  const n6 = beat(d, 'n6');
  await n6.at(1800);
  const forged = await main.click();
  must(/Unknown field/.test(forged.errors?.[0].message) && await main.checked() === '219.00', `a client can't name the actor (${JSON.stringify(forged)})`);
  await n6.said;

  // --- 7. The limit ----------------------------------------------------------------------------------------
  await cut(d, () => main.set(sql('UPDATE products SET price = 1.00 WHERE id = 1;\nSELECT id, name, price FROM products WHERE id = 1', {action: 'sql-price'})));
  const n7 = beat(d, 'n7');
  await n7.at(900);
  must((await main.click()).rows[0].price === '1.00', 'SQL sets the price to 1');
  await n7.at(5200);
  await main.set(ask(DANA, TRAIL, show));
  await trail([DANA_ROW, SAM_ROW], 'the SQL change left no row');
  await n7.said;
  const back = await stage.act('graphql-dana', {query: price(249)});
  must(Number(back.data?.products) === 1, 'Dana sets it back');
  const n8 = beat(d, 'n8');
  await n8.at(1200);
  await trail([DANA_ROW, SAM_ROW, 'dana 1>249'], 'the third row starts at 1');
  await n8.said;
  await d.sleep(500);
  d.mark('tagline');
}
