// same-query-two-people: one continuous take on the stage's frame page.
//
//   1. Sam's query on a host without rules: every order, and what the shop
//      paid for each product.
//   2. The two rules in the host's own appsettings.json.
//   3. The same query as Dana and as Sam, side by side.
//   4. Sam sorts by the hidden column, changes Priya's order, sets a price;
//      Dana sets the price. SQL Server is read after each write.
//
// Every request carries its person's token to a real host. The take stops when
// an answer is not the one the narration claims.
import {beat, consoleIn, cut, showMain, sideFrame, split, stageClient, unsplit, waitSide} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const QUERY = `{
  orders(sort: [id_asc]) { data { id status sales_rep } }
  products { data { name price cost } }
}`;
const AMBER = '#e3b341', TEAL = '#39c5cf';
const DANA = {name: 'Dana', role: 'manager', color: TEAL}, SAM = {name: 'Sam', role: 'sales', color: AMBER};
const rows = (cost) => [{path: 'data.orders.data', title: 'orders'}, {path: 'data.products.data', title: 'products', tone: {cost}}];
const DENIED = 'Access denied by authorization policy.';

// Asked before the recording starts: the film opens on this answer.
export const setup = (d) => consoleIn(d, () => d.cf()).first({title: 'GraphQL', endpoint: 'POST /graphql', caller: SAM, action: 'graphql-open-sam', request: QUERY, rows: rows('#ff7b72')}, {width: 1260});

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const main = consoleIn(d, () => d.cf());
  const cf = () => d.cf();
  const light = (i) => cf().evaluate((k) => window.mark(k), i);
  const ask = (caller, action, request, more = {}) => ({title: 'GraphQL', endpoint: 'POST /graphql', caller, action, request, ...more});

  // --- 1. No rules: Sam sees everything ---------------------------------------------------
  const all = d.prep.data;
  await main.open();
  const n1 = beat(d, 'n1');
  must(all.orders.data.length === 5 && all.orders.data.filter((o) => o.sales_rep === 'priya').length === 2, `without rules Sam gets five orders, two of them Priya's (${JSON.stringify(all.orders)})`);
  must(all.products.data.every((p) => Number(p.cost) > 0), 'and every cost');
  const table = (i) => cf().locator('#res table').nth(i);
  await n1.at(5200);
  await d.frame([table(0)], {pad: 40, ms: 900, max: 1.5});
  await n1.at(9300);
  await d.frame([table(1)], {pad: 40, ms: 900, max: 1.5});
  await n1.said;
  const n2 = beat(d, 'n2');
  await d.unfocus({ms: 1200});
  await n2.said;

  // --- 2. The rules -----------------------------------------------------------------------------
  await cut(d, () => showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark="1"]'), {cover: false}));
  const n3 = beat(d, 'n3');
  await n3.at(9200);
  await light(0);
  await n3.said;
  const n4 = beat(d, 'n4');
  await n4.at(3800);
  await light(1);
  await n4.said;

  // --- 3. One query, two people ---------------------------------------------------------------
  const other = consoleIn(d, () => sideFrame(d));
  await cut(d, async () => {
    await showMain(d, `${page}?dana`, () => typeof window.consoleSet === 'function', {cover: false});
    await split(d, `${page}?sam`, 0.5);
    await waitSide(d);
    await main.set(ask(DANA, 'graphql-dana', QUERY, {rows: rows('#3fb950')}));
    await other.set(ask(SAM, 'graphql-sam', QUERY, {rows: rows('#ff7b72')}));
  });
  const n5 = beat(d, 'n5');
  await n5.at(1500);
  const dana = (await main.run()).data;
  must(dana.orders.data.length === 5 && dana.products.data.every((p) => Number(p.cost) > 0), `Dana gets five orders and every cost (${JSON.stringify(dana)})`);
  await n5.at(7600);
  const answer = await other.run();
  const sam = answer.data;
  must(!answer.errors && sam.orders.data.map((o) => o.id).join() === '1,3,4' && sam.orders.data.every((o) => o.sales_rep === 'sam'), `Sam gets his own three orders and no error (${JSON.stringify(answer)})`);
  must(sam.products.data.length === 3 && sam.products.data.every((p) => p.cost === null), 'and no cost');
  await n5.said;
  await d.hold('payoff: one query, two answers', 700);

  // --- 4. What Sam can't do, and Dana can -----------------------------------------------------
  await cut(d, async () => {
    await unsplit(d);
    await showMain(d, page, () => typeof window.consoleSet === 'function', {cover: false});
    await main.set(ask(SAM, 'graphql-sam', '{\n  products(sort: [cost_desc]) { data { name price } }\n}', {hero: {label: 'refused'}}));
  });
  const n6 = beat(d, 'n6');
  await n6.at(900);
  const sorted = await main.click();
  must(sorted.errors?.length && !sorted.data?.products, `sorting by cost is refused (${JSON.stringify(sorted)})`);
  await n6.said;

  const order5 = {sql: 'SELECT status FROM orders WHERE id = 5', column: 'status', label: "SQL Server · order 5 (Priya's)"};
  await main.set(ask(SAM, 'graphql-sam', 'mutation {\n  orders(update: { id: 5, status: "cancelled" })\n}', {hero: {path: 'data.orders', label: 'rows changed'}, check: order5}));
  const n7 = beat(d, 'n7');
  await n7.at(2600);
  const none = await main.click();
  must(!none.errors && Number(none.data.orders) === 0 && await main.checked() === 'open', `Priya's order stays open (${JSON.stringify(none)})`);
  await n7.said;

  const price = (caller, who, to, hero) => ask(caller, `graphql-${who}`, `mutation {\n  products(update: { id: 1, price: ${to} })\n}`,
    {hero, check: {sql: 'SELECT price FROM products WHERE id = 1', column: 'price', label: 'SQL Server · tent price'}});
  await main.set(price(SAM, 'sam', 239, {label: 'refused'}));
  const n8 = beat(d, 'n8');
  await n8.at(4800);
  const refused = await main.click();
  must(refused.errors?.[0].message === DENIED && await main.checked() === '249.00', `Sam's price is refused (${JSON.stringify(refused)})`);
  await n8.at(8700);
  await main.set(price(DANA, 'dana', 239, {path: 'data.products', label: 'product changed', small: true}));
  const set = await main.click();
  must(!set.errors && await main.checked() === '239.00', `Dana's price is in SQL Server (${JSON.stringify(set)})`);
  await n8.said;
  await d.hold('payoff: only the manager sets a price', 600);
  d.mark('tagline');
}
