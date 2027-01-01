// two-apis-profiles: one continuous take on the stage's frame page.
//
//   1. The two tables in SQL Server, the purchase cost beside the price.
//   2. The closed base and the two profiles in the host's own
//      appsettings.json.
//   3. Sam as the storefront: products, then cost, then customers. Dana as the
//      back office: the same products with cost and supplier.
//   4. Dana lowers a price; the storefront and SQL Server show it. The same
//      change through the storefront, the back office without the role, and a
//      request without the header are each answered as the narration says.
//
// The take stops when an answer is not the one the narration claims.
import {beat, consoleIn, cut, showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const AMBER = '#e3b341', TEAL = '#39c5cf';
const SAM = {name: 'Sam', role: 'storefront', color: AMBER}, DANA = {name: 'Dana', role: 'staff', color: TEAL};
const LIST = '{\n  products(sort: [id_asc]) { data { name price } }\n}';
const COST = '{\n  products(sort: [id_asc]) { data { name price cost } }\n}';
const FULL = '{\n  products(sort: [id_asc]) {\n    data { name price cost suppliers { name } }\n  }\n}';
const price = (to) => `mutation {\n  products(update: { id: 3, price: ${to} })\n}`;
const PRICE = {sql: 'SELECT price FROM products WHERE id = 3', column: 'price', label: 'SQL Server · headlamp price'};
const noField = (a, field, type) => a.errors?.[0].message.startsWith(`Cannot query field '${field}' on type '${type}'.`);

// Asked before the recording starts: the film opens on this answer.
export const setup = (d) => consoleIn(d, () => d.cf()).first({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows',
  request: 'SELECT p.name AS name, p.price AS price, p.cost AS cost, s.name AS supplier\nFROM products p JOIN suppliers s ON s.id = p.supplier_id\nORDER BY p.id;'}, {width: 1260});

export default async function run(d) {
  const stage = stageClient(d);
  const page = `${stage.base}/console`;
  const main = consoleIn(d, () => d.cf());
  const cf = () => d.cf();
  const light = (i) => cf().evaluate((k) => window.mark(k), i);
  // profile: the value of X-BifrostQL-Profile, shown beside the address.
  const ask = (caller, profile, request, more = {}) => ({title: 'GraphQL', endpoint: `POST /graphql${profile ? `  ·  X-BifrostQL-Profile: ${profile}` : '  ·  no profile header'}`,
    caller, action: `graphql-${caller.name.toLowerCase()}${profile ? `-${profile}` : ''}`, request, ...more});
  const products = {rows: [{path: 'data.products.data', title: 'products', tone: {cost: '#3fb950'}}]};

  // --- 1. One database -------------------------------------------------------------------
  await main.open(null, {ms: 5000});
  const table = d.prep;
  const n1 = beat(d, 'n1');
  must(table.rows.length === 3 && Number(table.rows[0].cost) === 131, `SQL Server holds the costs (${JSON.stringify(table)})`);
  await n1.said;

  // --- 2. The rules -----------------------------------------------------------------------
  await cut(d, () => showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark="0"]'), {cover: false}));
  const n2 = beat(d, 'n2');
  await n2.at(7400);
  await light(0);
  await n2.said;
  await cut(d, () => showMain(d, `${stage.base}/profiles`, () => !!document.querySelector('[data-mark="5"]'), {cover: false}));
  const n3 = beat(d, 'n3');
  await n3.at(4900);
  await light(0);
  await n3.at(7100);
  await cf().evaluate(() => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', Number(l.dataset.mark) > 0)));
  await n3.said;

  // --- 3. The same address, two shapes ----------------------------------------------------
  await cut(d, async () => {
    await showMain(d, `${page}?profiles`, () => typeof window.consoleSet === 'function', {cover: false});
    await main.set(ask(SAM, 'storefront', LIST, products));
  });
  const n4 = beat(d, 'n4');
  await n4.at(700);
  const list = await main.run();
  must(!list.errors && list.data.products.data.length === 3 && Number(list.data.products.data[2].price) === 32, `the storefront lists names and prices (${JSON.stringify(list)})`);
  await n4.at(4900);
  await main.set(ask(SAM, 'storefront', COST, {hero: {label: 'no such field'}}));
  const cost = await main.run();
  must(noField(cost, 'cost', 'products'), `the storefront has no cost (${JSON.stringify(cost)})`);
  await n4.at(8000);
  await main.set(ask(SAM, 'storefront', '{\n  customers { data { name email } }\n}', {hero: {label: 'no such table'}}));
  const people = await main.run();
  must(noField(people, 'customers', 'database'), `the storefront has no customers (${JSON.stringify(people)})`);
  await n4.said;

  await main.set(ask(DANA, 'back-office', FULL));
  const n5 = beat(d, 'n5');
  await n5.at(2600);
  const full = await main.click();
  const tent = full.data?.products.data[0];
  must(!full.errors && Number(tent.cost) === 131 && tent.suppliers.name === 'Northwind Canvas', `the back office gets cost and supplier (${JSON.stringify(full)})`);
  await n5.said;
  await d.hold('payoff: one address, two shapes', 600);

  // --- 4. One row, and the edges ------------------------------------------------------------
  await main.set(ask(DANA, 'back-office', price('29.50'), {hero: {path: 'data.products', label: 'product changed', small: true}, check: PRICE}));
  const n6 = beat(d, 'n6');
  await n6.at(1200);
  const set = await main.click();
  must(!set.errors && await main.checked() === '29.50', `Dana's price is in SQL Server (${JSON.stringify(set)})`);
  await n6.at(3700);
  await main.set(ask(SAM, 'storefront', LIST, products));
  const after = await main.run();
  must(Number(after.data.products.data[2].price) === 29.5, `the storefront shows it (${JSON.stringify(after)})`);
  await n6.at(6000);
  await main.set({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows', request: "SELECT id, name, price, cost\nFROM products WHERE name = 'Headlamp';"});
  const row = await main.run();
  must(row.rows.length === 1 && Number(row.rows[0].price) === 29.5, `one row, no copy (${JSON.stringify(row)})`);
  await n6.said;

  await main.set(ask(DANA, 'storefront', price(1), {hero: {label: 'refused'}, check: PRICE}));
  const n7 = beat(d, 'n7');
  await n7.at(2000);
  const no = await main.click();
  must(no.errors?.[0].message === 'Access denied by authorization policy.' && await main.checked() === '29.50', `the storefront stays read only (${JSON.stringify(no)})`);
  await n7.said;

  await main.set(ask(SAM, 'back-office', FULL, {hero: {label: 'refused'}}));
  const n8 = beat(d, 'n8');
  await n8.at(1400);
  const role = await main.click();
  must(role.errors?.[0].message === 'Profile requires an additional role.' && !JSON.stringify(role).includes('staff'), `the back office asks for a role (${JSON.stringify(role)})`);
  await n8.said;

  await main.set(ask(DANA, '', LIST, {hero: {label: 'refused'}}));
  const n9 = beat(d, 'n9');
  await n9.at(1500);
  const bare = await main.click();
  must(bare.errors?.[0].message === 'Access denied by authorization policy.', `without the header there is nothing (${JSON.stringify(bare)})`);
  await n9.said;
  await d.hold('payoff: the base opens nothing', 600);
  d.mark('tagline');
}
