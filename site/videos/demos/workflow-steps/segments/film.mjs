// workflow-steps: one continuous take on the stage's frame page. The request is
// a real curl command, sent with Ana's token, and SQL Server is read again after
// it. The take stops when a claim does not hold.
//
//   1. SQL Server: order 5 is paid, and has two payments.
//   2. workflows.json, the file the host runs, and the route that starts it.
//   3. Ana pays order 4: one payment, and the order is paid.
//   4. The same request again: refused on the second step.
//   5. SQL Server again: still one payment for order 4, and number 4 went to the one rolled back.
//   6. The amount in the file: what a workflow can't work out.
import {consoleTake, must, RED, AMBER} from '../../../stage/console-take.mjs';

// The payment first: a row is lit by its first column.
const BOOKS = `SELECT p.id AS payment, o.id AS order_id, o.status AS status, p.amount AS amount
FROM orders o LEFT JOIN payments p ON p.order_id = o.id
WHERE o.id IN (4, 5)
ORDER BY o.id`;
// The number SQL Server last gave to a payment: a payment that was rolled back keeps its number used.
const NUMBERS = `SELECT id AS payment, order_id,
  IDENT_CURRENT('payments') AS last_number_given
FROM payments`;

// Cues in ms after a line starts, at about 2.5 spoken words a second.
const CUES = {file: [10200, 11200, 12600, 14000], run: 3000, refused: 8800};

export default async function run(d) {
  const c = await consoleTake(d, {colors: {ana: '#58a6ff'}});
  const {beat, cut} = c;
  const books = (answer, want, what) => {
    const have = answer.rows.map((r) => `${r.order_id} ${r.status} ${r.payment}`).join(', ');
    must(have === want, `${what} (${have})`);
  };
  const pay = () => c.stage.act('pay-order');
  const {cmd} = await c.stage.act('pay-command');

  // --- 1. Two payments for one order ---------------------------------------------------------
  await c.sql(BOOKS);
  books(await c.runUnseen(), '4 open NULL, 5 paid 1, 5 paid 2', 'order 5 is paid twice, order 4 is open');
  await d.stage();
  const opening = await c.open(0, 0, 900, 3200);
  const n1 = beat('n1');
  await opening.done;
  await c.lightRows([1, 2], RED);
  await n1.said;
  await beat('n2').said;

  // --- 2. The workflow file --------------------------------------------------------------------
  await cut(() => c.code());
  const n3 = beat('n3');
  for (const [i, ms] of CUES.file.entries()) { await n3.at(ms); await c.mark(i); }
  await n3.said;

  // --- 3. The route that starts it ---------------------------------------------------------------
  await cut(() => c.file('/program'));
  const n4 = beat('n4');
  await n4.at(1200);
  await c.mark(0);
  await n4.at(CUES.run);
  await c.mark(1);
  await n4.said;

  // --- 4. Ana pays order 4 --------------------------------------------------------------------------
  await cut(() => c.terminal([{t: 'cmd', s: cmd}], {sql: BOOKS}));
  const n5 = beat('n5');
  await n5.at(1800);
  const once = await pay();
  must(once.status === 200 && JSON.parse(once.body).paid === 4, `order 4 is paid (${JSON.stringify(once)})`);
  const sent = [{t: 'cmd', s: cmd}, {t: 'ok', s: `${once.status} ${once.body}`}];
  await c.termSet(sent);
  books(await c.runSide(), '4 paid 3, 5 paid 1, 5 paid 2', 'order 4 is paid, with one payment');
  await c.lightRows([3]);
  await n5.said;

  // --- 5. The second press -----------------------------------------------------------------------------
  const n6 = beat('n6');
  await n6.at(1200);
  await c.termSet([...sent, {t: 'cmd', s: cmd}]);
  const twice = await pay();
  must(twice.status === 409 && JSON.parse(twice.body).message === 'Workflow row was not found.', `the second call is refused (${JSON.stringify(twice)})`);
  await n6.at(CUES.refused);
  await c.termSet([...sent, {t: 'cmd', s: cmd}, {t: 'err', s: `${twice.status} ${twice.body}`}]);
  await n6.said;

  // --- 6. One payment ------------------------------------------------------------------------------------
  const n7 = beat('n7');
  await c.side().evaluate((request) => window.consoleSet({title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows', request}), NUMBERS);
  await n7.at(900);
  const numbers = (await c.runSide()).rows;
  must(numbers.map((r) => `${r.payment} ${r.order_id}`).join(', ') === '1 5, 2 5, 3 4', `order 4 still has one payment (${JSON.stringify(numbers)})`);
  must(numbers.every((r) => r.last_number_given === '4'), `payment number 4 was given out and rolled back (${JSON.stringify(numbers)})`);
  await c.lightRows([3]);
  await n7.said;

  // --- 7. What the file can't do ----------------------------------------------------------------------------
  await cut(() => c.code());
  const n8 = beat('n8');
  await n8.at(1000);
  await c.mark(4);
  await c.light('{{ inputs.amount }}', AMBER);
  await n8.said;
  await d.sleep(500);
  d.mark('tagline');
}
