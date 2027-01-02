// server-operation: one continuous take on the stage's frame page. Every
// request is a real one, sent with Kim's token, and SQL Server is read again
// after it. The take stops when a claim does not hold.
//
//   1. Kim's app saves an order with a plain insert, and its lines never follow.
//   2. PlaceOrder.cs, the operation's own file.
//   3. The rule in the host's own appsettings.json.
//   4. Kim's order that fits: the stock went with it.
//   5. Kim's order that is short on its second item: refused.
//   6. SQL Server: number 7 was given out, and there is no order 7.
//   7. What stays open: the plain insert.
import {AMBER, consoleTake, must, RED} from '../../../stage/console-take.mjs';

// The newest orders, and how many lines each one has.
const ORDERS = `SELECT o.id AS order_id, COUNT(i.id) AS order_lines
FROM orders o
LEFT JOIN order_items i ON i.order_id = o.id
WHERE o.id > 4 GROUP BY o.id`;
const STOCK = 'SELECT name, stock FROM products';
// The number SQL Server last gave to an order: one that was rolled back keeps its number used.
const NUMBERS = `SELECT id AS order_id,
  IDENT_CURRENT('orders') AS last_number_given
FROM orders WHERE id > 4`;
const SAVE = `mutation {
  orders(insert: {
    customer_id: 1, region: "west", status: "open"
  })
}`;
const place = (tents, headlamps) => `mutation {
  placeOrder(customerId: 1, region: "west", lines: [
    { productId: 1, quantity: ${tents} }
    { productId: 3, quantity: ${headlamps} }
  ])
}`;
const SHORT = 'Not enough stock of Headlamp: 1 left, 5 ordered.';
// Cues in ms after a line starts. `steps`: save, lock, check, line, stock.
const CUES = {save: 2600, orders: 8800, code: 5200, steps: [7700, 9000, 10200, 12000, 13000], place: 3000, short: 7600};

export default async function run(d) {
  const c = await consoleTake(d, {colors: {kim: '#58a6ff'}});
  const {beat, cut} = c;
  const reads = (answer, want, what) => {
    const got = answer.rows.map((r) => Object.values(r).join(' ')).join(', ');
    must(got === want, `${what} (${got})`);
  };
  const ask = (request) => c.side().evaluate((r) => window.consoleSet({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows', request: r}), request);

  // --- 1. The mess: an order with nothing in it ----------------------------------------------
  await c.both({who: 'kim', request: SAVE, sql: ORDERS});
  await d.stage();
  const opening = await c.open(0, 0, 640, 3200);
  const n1 = beat('n1');
  await opening.done;
  await n1.at(CUES.save);
  const bare = await c.run();
  must(!bare.errors && bare.data.orders === 6, `the plain insert saves order 6 (${JSON.stringify(bare)})`);
  await n1.at(CUES.orders - 800);
  await c.look(640, 0, 640);
  await n1.at(CUES.orders);
  reads(await c.runSide(), '5 2, 6 0', 'order 6 has no lines');
  await c.lightRows([6], RED);
  await n1.said;
  await c.stage.act('start-over');

  // --- 2. The operation ---------------------------------------------------------------------
  await cut(() => c.code());
  const n2 = beat('n2');
  await n2.at(CUES.code);
  await c.mark(0);
  for (const [i, at] of CUES.steps.entries()) { await n2.at(at); await c.mark(i + 1); }
  await n2.said;

  // --- 3. Who may run it -----------------------------------------------------------------------
  await cut(() => c.settings());
  const n3 = beat('n3');
  await n3.at(1200);
  await c.mark(0);
  await n3.said;

  // --- 4. The order that fits --------------------------------------------------------------------
  await cut(() => c.both({who: 'kim', request: place(2, 1), sql: STOCK}));
  reads(await c.runSideUnseen(), 'Trail tent 5, Camp stove 10, Headlamp 2', 'the stock before');
  const n4 = beat('n4');
  await n4.at(CUES.place);
  const placed = await c.run();
  must(!placed.errors && placed.data.placeOrder === 6, `Kim's order is number 6 (${JSON.stringify(placed)})`);
  reads(await c.runSide(), 'Trail tent 3, Camp stove 10, Headlamp 1', 'the stock went with the order');
  await c.lightRows(['Trail tent', 'Headlamp']);
  await n4.said;

  // --- 5. The order that is short --------------------------------------------------------------------
  await c.ask('kim', place(1, 5), {hero: {path: 'errors.0.message', label: 'refused'}});
  const n5 = beat('n5');
  await n5.at(900);
  await c.light('quantity: 5', AMBER);
  await n5.at(CUES.short);
  const short = await c.run();
  must(short.errors?.[0]?.message === SHORT && short.data.placeOrder === null, `the short order is refused (${JSON.stringify(short)})`);
  await c.light(SHORT, RED);
  await n5.said;

  // --- 6. Nothing left behind, read again beside the refusal ------------------------------------------
  await ask(NUMBERS);
  const n6 = beat('n6');
  await n6.at(700);
  reads(await c.runSide(), '5 7, 6 7', 'number 7 was given out, and no order has it');
  await c.lightRows([5, 6]);
  await n6.at(4600);
  await ask(STOCK);
  await n6.at(5300);
  reads(await c.runSide(), 'Trail tent 3, Camp stove 10, Headlamp 1', 'the refused order took no stock');
  await c.lightRows(['Trail tent', 'Headlamp']);
  await n6.said;

  // --- 7. What stays open ------------------------------------------------------------------------------------
  await cut(() => c.graphql('kim', SAVE));
  const n7 = beat('n7');
  await n7.at(900);
  await c.light('orders(insert:', AMBER);
  await n7.said;
  await d.sleep(500);
  d.mark('tagline');
}
