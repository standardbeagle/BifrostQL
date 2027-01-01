// undo-saved: one continuous take on the stage's frame page. Every request is
// a real one, sent with the token of the person named on screen, and SQL
// Server is read again after it. The take stops when a claim does not hold.
//
//   1. Sam means to cancel order 1; the request cancels 1, 4 and 5.
//   2. The rule in the host's own appsettings.json.
//   3. What BifrostQL recorded: each row before and after.
//   4. Dana refunds order 4: a newer change on one of the three.
//   5. Sam's undo beside the orders' versions: two rows back, one conflict.
//   6. SQL Server: 1 and 5 open, 4 still refunded.
//   7. Sam cancels order 1 alone.
import {consoleTake, must, AMBER, RED} from '../../../stage/console-take.mjs';

const ORDERS = 'SELECT id, region, status, version FROM orders';
const MISTAKE = `mutation {
  orders_batch(actions: [
    { update: { id: 1, status: "canceled", version: 1 } }
    { update: { id: 4, status: "canceled", version: 1 } }
    { update: { id: 5, status: "canceled", version: 1 } }
  ])
}`;
const RECORDED = `SELECT change_set_id,
  JSON_VALUE(pk, '$.id') AS order_id,
  JSON_VALUE(before_image, '$.status') AS before,
  JSON_VALUE(after_image, '$.status') AS after,
  JSON_VALUE(after_image, '$.version') AS version
FROM change_set_deltas`;
const REFUND = `mutation {
  orders(update: {
    id: 4, status: "refunded", version: 2
  })
}`;
const UNDO = `mutation {
  undo(changeSetId: 1) {
    undoneRows
    conflictRows
    conflicts { table key reason }
  }
}`;
const CANCEL_ONE = `mutation {
  orders(update: {
    id: 1, status: "canceled", version: 3
  })
}`;
const CUES = {still: 3200, newer: 7200, undo: 9600}; // ms into n6
const statuses = (rows) => rows.map((r) => `${r.id} ${r.status} ${r.version}`).join(', ');

export default async function run(d) {
  const c = await consoleTake(d, {colors: {sam: '#58a6ff', dana: '#d2a8ff'}});
  const {beat, cut} = c;
  const orders = (answer, want, what) => must(statuses(answer.rows) === want, `${what} (${statuses(answer.rows)})`);
  const sent = (answer, what) => must(answer.data && !answer.errors, `${what} (${JSON.stringify(answer)})`);

  // --- 1. The mistake ---------------------------------------------------------------------
  await c.both({who: 'sam', request: MISTAKE, sql: ORDERS});
  orders(await c.runSideUnseen(), '1 open 1, 2 shipped 1, 3 shipped 1, 4 open 1, 5 open 1', 'orders 1, 4 and 5 are open');
  await d.stage();
  const opening = await c.openOn('main');
  const n1 = beat('n1');
  await n1.at(600);
  await c.light('id: 1');
  await n1.at(6000);
  await c.light(['id: 4', 'id: 5'], RED);
  await n1.at(7600);
  await opening.done;
  sent(await c.run(), "Sam's request goes through");
  await n1.said;
  const n2 = beat('n2');
  await c.look(640, 0, 640);
  orders(await c.runSide(), '1 canceled 2, 2 shipped 1, 3 shipped 1, 4 canceled 2, 5 canceled 2', 'all three are canceled');
  await c.lightRows([1, 4, 5], RED);
  await n2.said;

  // --- 2. The rule ------------------------------------------------------------------------
  await cut(() => c.settings());
  const n3 = beat('n3');
  await n3.at(7600);
  await c.mark(0);
  await n3.said;

  // --- 3. What was recorded ------------------------------------------------------------------
  await cut(() => c.sql(RECORDED));
  const n4 = beat('n4');
  await n4.at(600);
  const deltas = (await c.run()).rows;
  must(deltas.map((r) => `${r.change_set_id} ${r.order_id} ${r.before} ${r.after} ${r.version}`).sort().join(', ')
    === '1 1 open canceled 2, 1 4 open canceled 2, 1 5 open canceled 2', `each row before and after (${JSON.stringify(deltas)})`);
  await c.look(0, 0, 900, 900);
  await n4.said;

  // --- 4. Dana's refund ------------------------------------------------------------------------
  await cut(() => c.both({who: 'dana', request: REFUND, sql: ORDERS}));
  const n5 = beat('n5');
  await n5.at(700);
  sent(await c.run(), 'Dana refunds order 4');
  orders(await c.runSide(), '1 canceled 2, 2 shipped 1, 3 shipped 1, 4 refunded 3, 5 canceled 2', 'order 4 reads refunded');
  await c.lightRows([4], AMBER);
  await n5.said;

  // --- 5. The undo, beside the orders as they are now ---------------------------------------------------
  await cut(async () => {
    await c.both({who: 'sam', request: UNDO, sql: ORDERS});
    orders(await c.runSideUnseen(), '1 canceled 2, 2 shipped 1, 3 shipped 1, 4 refunded 3, 5 canceled 2', 'order 4 is one version further');
  });
  const n6 = beat('n6');
  await n6.at(600);
  await c.light('undo(changeSetId: 1)');
  await n6.at(CUES.still);
  await c.lightRows([1, 5]);
  await n6.at(CUES.newer);
  await c.lightRows([4], AMBER);
  await n6.at(CUES.undo);
  const {undo} = (await c.run()).data;
  must(undo.undoneRows === 2 && undo.conflictRows === 1 && undo.conflicts.length === 1 && undo.conflicts[0].reason === 'CONFLICT'
    && /\b4\b/.test(JSON.stringify(undo.conflicts[0].key)), `two rows back, order 4 in conflict (${JSON.stringify(undo)})`);
  await c.light('"undoneRows": 2');
  await c.light(['"conflictRows": 1', '\\"id\\":4'], AMBER);
  await n6.said;

  // --- 6. The orders now ------------------------------------------------------------------------------
  const n7 = beat('n7');
  orders(await c.runSide(), '1 open 3, 2 shipped 1, 3 shipped 1, 4 refunded 3, 5 open 3', '1 and 5 are open, 4 stays refunded');
  await c.lightRows([1, 5]);
  await c.look(640, 0, 640, 900);
  await n7.at(2600);
  await c.lightRows([4], AMBER);
  await n7.said;
  await d.hold('payoff: two orders are open again, the refund stayed', 400);

  // --- 7. The one Sam meant ------------------------------------------------------------------------------
  await cut(() => c.both({who: 'sam', request: CANCEL_ONE, sql: ORDERS}));
  const n8 = beat('n8');
  sent(await c.run(), 'Sam cancels order 1');
  orders(await c.runSide(), '1 canceled 4, 2 shipped 1, 3 shipped 1, 4 refunded 3, 5 open 3', 'only order 1 is canceled');
  await c.lightRows([1]);
  await n8.said;
  const n9 = beat('n9');
  await c.look(640, 0, 640, 900);
  await n9.at(1900);
  await c.lightRows([4], AMBER);
  await n9.said;
  await d.sleep(600);
  d.mark('tagline');
}
