// save-order: one continuous take on the stage's frame page. Every request is
// a real one, sent with Dana's token, and SQL Server is read again after it.
// The take stops when a claim does not hold.
//
//   1. The order desk sends each line by itself: the second is refused, and
//      order 6 stays behind with one.
//   2. What that costs.
//   3. One save that carries an order and its lines.
//   4. The same mistake in a save: refused, and nothing of it is stored.
//   5. What the refusal doesn't say.
//   6. Corrected: the order and both lines are there.
//   7. Order 6 gets its missing line; the line the save doesn't name stays.
import {consoleTake, must, AMBER, RED} from '../../../stage/console-take.mjs';

// The outer joins show an order without lines too.
const ORDERS = `SELECT i.id AS line, o.id AS order_id,
  p.name AS product, i.quantity AS quantity
FROM orders o
LEFT JOIN order_items i ON i.order_id = o.id
LEFT JOIN products p ON p.id = i.product_id
WHERE o.id > 5
ORDER BY o.id, i.id`;
const ORDER = 'mutation { orders(insert: { customer_id: 3, region: "west", status: "open" }) }';
const ONE_BY_ONE = `mutation {
  tent: order_items(insert: {
    order_id: 6, product_id: 1, quantity: 1
  })
  lamp: order_items(insert: {
    order_id: 6, product_id: 3, quantity: 0
  })
}`;
const save = (lamps) => `mutation {
  orders(save: {
    customer_id: 1, region: "west", status: "open"
    order_items: [
      { product_id: 1, quantity: 1 }
      { product_id: 3, quantity: ${lamps} }
    ]
  })
}`;
const REPAIR = `mutation {
  orders(save: {
    id: 6, status: "open"
    order_items: [
      { product_id: 3, quantity: 2 }
    ]
  })
}`;
const REFUSED = 'The change does not satisfy a rule the database checks.';

export default async function run(d) {
  const c = await consoleTake(d, {colors: {dana: '#58a6ff'}});
  const {beat, cut} = c;
  const holds = (answer, want, what) => {
    const got = answer.rows.map((r) => `${r.order_id}: ${r.product} x${r.quantity}`).join(', ');
    must(got === want, `${what} (${got})`);
    return answer.rows.map((r) => r.line);
  };
  const HALF = '6: Trail tent x1';
  const WHOLE = `${HALF}, 8: Trail tent x1, 8: Headlamp x2`;

  // --- 1. Line by line --------------------------------------------------------------------
  const placed = await c.unseen('dana', ORDER);
  must(placed.data?.orders === 6, `the desk's order is number 6 (${JSON.stringify(placed)})`);
  await c.both({who: 'dana', request: ONE_BY_ONE, sql: ORDERS});
  await d.stage();
  const opening = await c.openOn('main');
  const n1 = beat('n1');
  await opening.done;
  const single = await c.run();
  must(single.data?.tent === 8 && single.data.lamp === null && single.errors?.[0]?.message === REFUSED, `the tent is in, the lamp is refused (${JSON.stringify(single)})`);
  await c.light('quantity: 0', RED);
  await n1.at(7400);
  await c.look(640, 0, 640);
  await n1.at(8000);
  const half = holds(await c.runSide(), HALF, 'order 6 has one line');
  await c.lightRows(half, RED);
  await n1.said;

  // --- 2. What it costs ------------------------------------------------------------------------
  await beat('n2').said;

  // --- 3. One request for the order and its lines -------------------------------------------
  await cut(() => c.graphql('dana', save(0)));
  const n3 = beat('n3');
  await n3.at(9200);
  await c.light('order_items');
  await n3.said;

  // --- 4. The same mistake ---------------------------------------------------------------------
  await cut(async () => {
    await c.both({who: 'dana', request: save(0), sql: ORDERS});
    holds(await c.runSideUnseen(), HALF, 'only order 6 before the save');
  });
  const n4 = beat('n4');
  await n4.at(3400);
  const zero = await c.run();
  must(zero.errors?.[0]?.message === REFUSED && zero.data.orders === null, `the save is refused (${JSON.stringify(zero)})`);
  await c.light(['quantity: 0', REFUSED], RED);
  await n4.at(5200);
  holds(await c.runSide(), HALF, 'no new order and no new line');
  await n4.said;

  // --- 5. What the refusal doesn't say ----------------------------------------------------------
  const n5 = beat('n5');
  await n5.at(300);
  await c.look(0, 180, 800, 1100);
  await n5.said;

  // --- 6. Corrected -------------------------------------------------------------------------------
  await cut(() => c.ask('dana', save(2)));
  const n6 = beat('n6');
  await n6.at(400);
  await c.light('quantity: 2');
  await n6.at(1700);
  const saved = await c.run();
  must(!saved.errors && saved.data.orders === 8, `the new order is number 8 (${JSON.stringify(saved)})`);
  const whole = holds(await c.runSide(), WHOLE, 'order 8 has both lines');
  await c.lightRows(whole.slice(1));
  await n6.said;

  // --- 7. Order 6 gets its line -----------------------------------------------------------------------
  await cut(() => c.ask('dana', REPAIR));
  const n7 = beat('n7');
  await n7.at(1600);
  const repaired = await c.run();
  must(!repaired.errors && repaired.data.orders === 6, `order 6 is saved (${JSON.stringify(repaired)})`);
  const after = await c.runSide();
  const six = after.rows.filter((r) => String(r.order_id) === '6');
  must(six.map((r) => `${r.product} x${r.quantity}`).sort().join(', ') === 'Headlamp x2, Trail tent x1' && after.rows.length === 4, `order 6 has both lines (${JSON.stringify(after.rows)})`);
  must(six.find((r) => r.product === 'Trail tent').line === half[0], 'the tent keeps its line number');
  // green for the line that came in, amber for the tent that stayed as it was
  await c.lightRows(six.filter((r) => r.line !== half[0]).map((r) => r.line));
  await c.lightRows(half, AMBER);
  await n7.at(8200);
  await c.look(640, 150, 640, 900); // the table of both orders, whole
  await n7.said;
  await d.sleep(600);
  d.mark('tagline');
}
