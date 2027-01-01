// n-plus-one: one continuous take on the stage's frame page. The order list is
// filled twice from the same database, by hand-written code and by BifrostQL,
// and SQL Server's own statistics say what each of them sent. The take stops
// when a claim does not hold.
//
//   1. The order list: 100 orders, filled by the hand-written code.
//   2. That code, then what it sent: 101 trips.
//   3. The list with items: 398 trips.
//   4. One GraphQL request for the same page: 4 queries, 1 trip, the same rows.
import {onPage, showMain} from '../../../stage/take.mjs';
import {spoken} from '../../../stage/spoken.mjs';

const REQUEST = `{
  orders(limit: 100, sort: [id_asc]) {
    data {
      id status customers { name }
      order_items { data { quantity products { name } } }
    }
  }
}`;

export default async function run(d) {
  const {stage, line, cut, must} = spoken(d, import.meta.url);
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const show = (path, ready) => showMain(d, at(path), ready, {cover: false});
  const hasList = () => typeof window.load === 'function';
  const hasTrips = () => typeof window.show === 'function';
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const list = async (way, items) => {
    await show('/orders', hasList);
    await cf().evaluate(([w, i]) => window.load(w, {items: i}), [way, items]);
    return cf().evaluate(() => window.rows);
  };
  const scroll = (ms) => cf().evaluate((t) => window.scrollList(t), ms);
  const count = (k, ms) => cf().evaluate(([i, t]) => window.show(i, t), [k, ms]);

  // --- What the film claims, measured before it is said ------------------------------------
  const trips = await stage.act('trips');
  const sum = (way) => trips[way].times.reduce((a, b) => a + b, 0);
  const per = (way) => Object.fromEntries(trips[way].tables.map((t, i) => [t, trips[way].times[i]]));
  const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
  must(trips.hand.trips === 101 && same(per('hand'), {orders: 1, customers: 100}), `by hand: 101 trips (${JSON.stringify(trips.hand)})`);
  must(trips['hand-items'].trips === 398 && per('hand-items').order_items === 100 && per('hand-items').products === 197, `by hand with items: 398 trips (${JSON.stringify(trips['hand-items'])})`);
  must(trips.graphql.trips === 1 && sum('graphql') === 2, `BifrostQL: 2 queries, 1 trip (${JSON.stringify(trips.graphql)})`);
  must(trips['graphql-items'].trips === 1 && same(Object.keys(per('graphql-items')).sort(), ['customers', 'order_items', 'orders', 'products']) && sum('graphql-items') === 4,
    `BifrostQL with items: 4 queries, 1 trip (${JSON.stringify(trips['graphql-items'])})`);

  // --- 1. The order list -----------------------------------------------------------------
  must((await list('hand', false)).length === 100, 'the list shows 100 orders');
  await d.stage();
  await d.hideCursor();
  const opening = d.push({x: 0, y: 0, width: 1920, height: 1080}, {from: {x: 0, y: 0, width: 1920, height: 1080}, ms: 400, scale: 1});
  await d.sleep(450);
  d.mark('open');
  const n1 = line('n1');
  await opening;
  await scroll(7000);
  await n1.done;

  // --- 2. The code, and what it sent ----------------------------------------------------------
  await cut(() => show('/code', () => !!document.querySelector('[data-mark="2"]')));
  const n2 = line('n2');
  await d.frame([onPage(d, {x: 0, y: 0, width: 1180, height: 664})], {pad: 0, ms: 900});
  await n2.at('It loads the orders');
  await mark(0);
  await n2.at('each row asks');
  await mark(1);
  await n2.at('runs a customer query');
  await mark(2);
  await n2.done;

  await cut(() => show('/trips', hasTrips));
  const n3 = line('n3');
  await n3.at('one query on orders');
  await count(0, 2200);
  await n3.done;

  // --- 3. The list with its items ---------------------------------------------------------------
  let byHand;
  await cut(async () => { byHand = await list('hand-items', true); });
  const n4 = line('n4');
  await d.frame([onPage(d, {x: 0, y: 0, width: 1120, height: 630})], {pad: 0, ms: 2400});
  await n4.done;
  await cut(() => show('/trips-items', hasTrips));
  const n5 = line('n5');
  await d.sleep(300);
  await count(0, 2800);
  await n5.done;

  // --- 4. The setup, then the same page from one GraphQL request ----------------------------------------------------
  await cut(() => show('/setup', () => !!document.querySelector('[data-mark="2"]')));
  const n6 = line('n6');
  await n6.at('Three lines');
  for (const k of [0, 1, 2]) { await mark(k); await d.sleep(1100); }
  await n6.done;
  await cut(async () => {
    await show('/console', () => typeof window.consoleSet === 'function');
    await cf().evaluate((c) => window.consoleSet(c), {title: 'GraphQL', endpoint: 'the same app · /graphql', action: 'graphql', request: REQUEST, rows: null});
  });
  const n6b = line('n6b');
  await d.sleep(700);
  await d.click(cf().getByRole('button', {name: /^Run/}), {after: 100});
  await cf().waitForFunction(() => window.consoleRuns === 1);
  const answer = await cf().evaluate(() => window.consoleLast);
  must(!answer.errors && answer.data.orders.data.length === 100, `one request, 100 orders (${JSON.stringify(answer).slice(0, 200)})`);
  await d.hideCursor();
  await n6b.done;
  await d.hold('the answer', 1200);

  await cut(async () => { await show('/trips-items', hasTrips); await count(0, 1); });
  const n7 = line('n7');
  await n7.at('four queries');
  await count(1, 500);
  await n7.done;

  let viaGraphql;
  const rows = answer.data.orders.data.map((o) => ({id: o.id, status: o.status, customer: o.customers.name, items: o.order_items.data.map((i) => `${i.quantity} ${i.products.name}`)}));
  const fill = async () => {
    await show('/orders', hasList);
    await cf().evaluate((r) => window.draw(r, true), rows);
    return cf().evaluate(() => window.rows);
  };
  await cut(async () => { viaGraphql = await fill(); });
  must(same(viaGraphql, byHand), 'BifrostQL answers the same orders, customers and items');
  const n8 = line('n8');
  await scroll(4500);
  await n8.at('every row matches');
  must(await cf().evaluate((o) => window.compareRows(o, 'rows are the same both ways'), byHand) === 100, '100 rows compared, 100 the same');
  await n8.done;

  must(trips['graphql-10'].trips === 1 && same(per('graphql-10'), per('graphql-items')), `10 orders take the same 4 queries as 100 (${JSON.stringify(trips['graphql-10'])})`);
  await cut(async () => { await show('/more-rows', hasTrips); await count(0, 1); });
  const n9 = line('n9');
  await n9.at('100 orders');
  await count(1, 500);
  await n9.done;
  await cut(fill);
  const n9b = line('n9b');
  await scroll(4200);
  await n9b.done;
  await d.hold("payoff: Maya's list", 700);
  d.mark('tagline');
}
