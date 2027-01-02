// closed-records: one continuous take on the stage's frame page. Every request
// is a real one, sent with the token of the person named on screen, and SQL
// Server is read again after it. The take stops when a claim does not hold.
//
//   1. No rules yet: Sam changes an order Priya closed, and the report changes.
//   2. The two rules in the host's own appsettings.json.
//   3. Priya closes order 1.
//   4. Sam changes it: refused.
//   5. Sam deletes it, Ana (admin) reopens it: refused.
//   6. Sam adds a line to it: refused.
//   7. The two lines the rules leave open, then the report.
import {AMBER, consoleTake, must, RED} from '../../../stage/console-take.mjs';

const ORDERS = 'SELECT id, customer_id, region, status FROM orders';
const LINES = 'SELECT id, order_id, product_id, quantity FROM order_items WHERE order_id = 1';
const REPORT = "SELECT region, COUNT(*) AS closed_orders FROM orders WHERE status = 'closed' GROUP BY region";
const write = (input) => `mutation {\n  orders(${input})\n}`;
const ADD = `mutation {
  order_items(insert: {
    order_id: 1, product_id: 2, quantity: 1
  })
}`;
const REOPEN = write('update: { id: 1, status: "open" }');
const CLOSED = 'This record can no longer be changed this way.';
const NO_LINES = 'A referenced row can no longer be used.';

export default async function run(d) {
  const c = await consoleTake(d, {colors: {priya: '#58a6ff', sam: '#d2a8ff', ana: '#7ee787'}});
  const {beat, cut} = c;
  const order = (answer, want, what) => {
    const row = answer.rows.find((r) => r.id === '1');
    must(row && `${row.region} ${row.status}` === want, `${what} (${JSON.stringify(row)})`);
  };
  const refused = async (words, what) => {
    const a = await c.run();
    must(a.errors?.[0]?.message === words && a.errors[0].extensions.code === 'order_closed', `${what} (${JSON.stringify(a)})`);
    await c.light(words, RED);
  };

  const report = (answer, region, what) => must(answer.rows.length === 1 && answer.rows[0].region === region
    && answer.rows[0].closed_orders === '1', `${what} (${JSON.stringify(answer.rows)})`);
  const TO_EAST = write('update: { id: 1, region: "east" }');

  // --- 1. Nothing guards a closed order -------------------------------------------------
  const before = await c.unseen('priya', write('update: { id: 1, status: "closed" }'));
  must(before.data?.orders === 1, `Priya closed order 1 last week (${JSON.stringify(before)})`);
  await c.both({who: 'sam', request: TO_EAST, sql: REPORT});
  report(await c.runSideUnseen(), 'west', 'the report Priya sent counts order 1 in the west');
  await d.stage();
  const opening = await c.open(640, 0, 640, 3400); // the report alone
  const n1 = beat('n1');
  await n1.at(600);
  await c.lightSide(['west', '1']);
  await opening.done;
  await n1.at(3800);
  await c.lookAt('main');
  await n1.at(4600);
  const changed = await c.run();
  must(!changed.errors && changed.data.orders === 1, `without rules Sam's change goes through (${JSON.stringify(changed)})`);
  await n1.at(8000);
  await c.look(640, 0, 640);
  await n1.at(8800);
  report(await c.runSide(), 'east', 'the report changed');
  await c.lightSide(['east', '1'], RED);
  // The rules go in while the voice finishes: nothing on screen asks the host.
  const rules = c.stage.act('add-rules');
  await n1.said;
  must((await rules).rules === 2, 'the host runs with both rules');

  // --- 2. The rules --------------------------------------------------------------------
  await cut(() => c.settings());
  const n2 = beat('n2');
  await n2.at(7200);
  await c.mark(0);
  await n2.at(14000);
  await c.mark(1);
  await n2.said;

  // --- 3. Priya closes the order ------------------------------------------------------------
  await cut(() => c.both({who: 'priya', request: write('update: { id: 1, status: "closed" }'), sql: ORDERS}));
  order(await c.runSideUnseen(), 'west open', 'order 1 starts open in the west');
  const n3 = beat('n3');
  await n3.at(1500);
  await c.lightRows([1], AMBER); // what the rule reads: open
  await n3.at(6200);
  const closed = await c.run();
  must(!closed.errors && closed.data.orders === 1, `Priya closes order 1 (${JSON.stringify(closed)})`);
  order(await c.runSide(), 'west closed', 'order 1 reads closed');
  await c.lightRows([1]);
  await n3.said;

  // --- 4. Sam changes it --------------------------------------------------------------------------
  await cut(() => c.graphql('sam', TO_EAST, {hero: {path: 'errors.0.message', label: 'refused'}}));
  const n4 = beat('n4');
  await n4.at(3300);
  await refused(CLOSED, 'a closed order cannot be changed');
  await n4.said;

  // --- 5. Sam deletes it ------------------------------------------------------------------------------
  await c.ask('sam', write('delete: { id: 1 }'), {hero: {path: 'errors.0.message', label: 'refused'}});
  const n5 = beat('n5');
  await n5.at(900);
  await refused(CLOSED, 'a closed order cannot be deleted');
  const sam = await c.unseen('sam', REOPEN);
  must(sam.errors?.[0]?.message === CLOSED, `Sam cannot reopen it either (${JSON.stringify(sam)})`);
  await n5.at(3800);
  await c.ask('ana', REOPEN, {hero: {path: 'errors.0.message', label: 'refused'}});
  await n5.at(7000);
  await refused(CLOSED, 'an admin cannot reopen a closed order');
  await n5.said;

  // --- 6. Sam adds a line -----------------------------------------------------------------------------------
  await cut(() => c.both({who: 'sam', request: ADD, sql: LINES}));
  const n6 = beat('n6');
  await n6.at(2700);
  await refused(NO_LINES, 'a closed order takes no new line');
  await n6.at(8400);
  const lines = (await c.runSide()).rows;
  must(lines.length === 2, `order 1 keeps its two lines (${lines.length})`);
  await c.lightRows([1, 2]);
  await n6.said;

  // --- 7. What the rules leave open, and the report ---------------------------------------
  await cut(() => c.sql(LINES));
  const n7 = beat('n7');
  must((await c.run()).rows.length === 2, 'the two lines are still there');
  await c.lightRows([1, 2], AMBER);
  await n7.said;

  // --- 8. The report Priya sent -----------------------------------------------------------
  await cut(() => c.sql(REPORT));
  const n8 = beat('n8');
  await n8.at(500);
  report(await c.run(), 'west', 'the report still reads as Priya sent it');
  await c.look(0, 0, 720, 900);
  await c.light(['west', '1']);
  await n8.said;
  await d.sleep(600);
  d.mark('tagline');
}
