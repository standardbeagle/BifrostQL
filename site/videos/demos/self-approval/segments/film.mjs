// self-approval: one continuous take on the stage's frame page. Every request
// is a real one, sent with the token of the person named on screen, and SQL
// Server is read again after each. The take stops when a claim does not hold.
//
//   1. Dana's request with the typo, beside the tent's real price.
//   2. The rule in the host's own appsettings.json.
//   3. Dana sends 22.90: held for approval, and the price has not moved.
//   4. It waits as number 1. Dana, a manager, tries to approve it: refused.
//   5. Priya finds it in the queue, and 6. rejects it with a reason.
//   7. Dana sends 229, Priya approves it, and 8. SQL Server lists the new price.
//   9. The queue table's record of both.
import {consoleTake, must, AMBER, RED} from '../../../stage/console-take.mjs';

const PRICES = 'SELECT name, price FROM products';
const PRICE = {sql: 'SELECT price AS price FROM products WHERE id = 1', column: 'price', label: 'SQL Server · Trail tent'};
const QUEUE_SQL = 'SELECT id, requester, state FROM pending_changes';
const CUES = {tent: 900, typo: 4800, manager: 10800, self: 13600, send: 1800, held: 5400, unchanged: 11000, number: 3000, approve: 6200, second: 4800}; // ms into the line
const setPrice = (price) => `mutation {\n  products(update: { id: 1, price: ${price} })\n}`;
const approve = (id) => `mutation {\n  approve(pendingChangeId: ${id})\n}`;
const QUEUE = `{
  pending_changes(filter: { state: { _eq: "pending" } }) {
    data { id table op requester intended_payload }
  }
}`;
const REJECT = `mutation {\n  reject(pendingChangeId: 1, reason: "Did you mean $229?")\n}`;

export default async function run(d) {
  const c = await consoleTake(d, {colors: {dana: '#58a6ff', priya: '#d2a8ff'}});
  const {beat, cut} = c;
  const price = () => c.cf().evaluate(() => window.consoleCheck);
  const queued = (a) => must(a.errors?.[0]?.extensions?.code === 'PENDING_APPROVAL', `the change is held (${JSON.stringify(a)})`);

  // --- 1. The typo ------------------------------------------------------------------------
  await c.both({who: 'dana', request: setPrice('22.90'), sql: PRICES, frac: 0.45});
  const products = await c.runSideUnseen();
  must(products.rows[0].name === 'Trail tent' && products.rows[0].price === '249.00', `the tent costs 249.00 (${JSON.stringify(products.rows)})`);
  await d.stage();
  const opening = await c.open(0, 0, 880, 3600); // both prices stay in the picture
  const n1 = beat('n1');
  await n1.at(CUES.tent);
  await c.lightSide(['Trail tent', '249.00']);
  await n1.at(CUES.typo);
  await c.light('22.90', RED);
  await opening.done;
  await n1.said;

  // --- 2. The rule ------------------------------------------------------------------------
  await cut(() => c.settings());
  const n2 = beat('n2');
  await n2.at(CUES.manager);
  await c.light('approver-role: manager');
  await n2.at(CUES.self);
  await c.light('self-approve: false', AMBER);
  await n2.said;

  // --- 3. Dana's typo ------------------------------------------------------------------------
  await cut(() => c.graphql('dana', setPrice('22.90'), {claims: true, check: PRICE, hero: {path: 'errors.0.extensions.code', label: 'answer'}}));
  const n3 = beat('n3');
  await n3.at(CUES.send);
  queued(await c.run());
  await n3.at(CUES.held);
  await c.light('PENDING_APPROVAL', AMBER);
  await n3.at(CUES.unchanged);
  must(await price() === '249.00', `the tent still costs 249.00 (${await price()})`);
  await d.label(c.cf().locator('#check'), 'price unchanged', {tone: 'good', only: true});
  await n3.said;

  // --- 4. Dana tries to approve it ------------------------------------------------------------
  await cut(async () => {
    await c.both({who: 'dana', request: approve(1), sql: QUEUE_SQL, frac: 0.5, extra: {hero: {label: 'refused'}}});
    const {rows} = await c.runSideUnseen();
    must(rows.length === 1 && rows[0].id === '1' && rows[0].requester === 'dana' && rows[0].state === 'pending', `Dana's request is number 1 (${JSON.stringify(rows)})`);
  });
  const n4 = beat('n4');
  await n4.at(CUES.number);
  await c.lightRows([1], AMBER);
  await n4.at(CUES.approve);
  const own = await c.run();
  must(own.errors?.[0]?.message === 'The requester cannot approve their own change.', `Dana can't approve it (${JSON.stringify(own)})`);
  await n4.said;
  await d.hold('payoff: the refusal', 700);

  // --- 5. Priya finds it -----------------------------------------------------------------------
  await cut(() => c.graphql('priya', QUEUE, {check: PRICE, hero: {path: 'data.pending_changes.data.0.intended_payload', label: 'Dana wants', small: true}}));
  const n5 = beat('n5');
  await n5.at(1800);
  const queue = (await c.run()).data.pending_changes.data;
  must(queue.length === 1 && queue[0].requester === 'dana' && queue[0].table === 'dbo.products' && JSON.parse(queue[0].intended_payload).price === 22.9,
    `Priya sees Dana's one change (${JSON.stringify(queue)})`);
  await n5.at(3300);
  await c.light(['"dana"', '22.90'], AMBER);
  await n5.said;

  // --- 6. Priya rejects it ----------------------------------------------------------------------
  await cut(() => c.ask('priya', REJECT, {check: PRICE, hero: {path: 'data.reject', label: 'reject'}}));
  const n6 = beat('n6');
  await n6.at(1500);
  must((await c.run()).data.reject === true, 'Priya rejects the change');
  must(await price() === '249.00', 'the tent still costs 249.00');
  await n6.said;

  // --- 7. The right price ------------------------------------------------------------------------
  await cut(() => c.ask('dana', setPrice('229'), {check: PRICE, hero: {path: 'errors.0.extensions.code', label: 'answer'}}));
  const n7 = beat('n7');
  queued(await c.run());
  await n7.at(CUES.second);
  await cut(() => c.ask('priya', approve(2), {check: PRICE, hero: {path: 'data.approve', label: 'approve'}}));
  must((await c.run()).data.approve === true, 'Priya approves the change');
  must(await price() === '229.00', `the tent costs 229.00 (${await price()})`);
  await d.label(c.cf().locator('#check'), 'live now', {tone: 'good', only: true});
  await n7.said;

  // --- 8. The price is live ------------------------------------------------------------------------
  await cut(() => c.sql(PRICES));
  const n8 = beat('n8');
  const live = (await c.run()).rows;
  must(live[0].name === 'Trail tent' && live[0].price === '229.00', `SQL Server lists the tent at 229.00 (${JSON.stringify(live)})`);
  await c.light(['Trail tent', '229.00']);
  await n8.said;
  await d.hold('payoff: the approved price is live', 700);

  // --- 9. The record -------------------------------------------------------------------------------
  await cut(() => c.sql('SELECT id, requester, state, approver, reason, CAST(decided_at AS datetime2(0)) AS decided_at\nFROM pending_changes'));
  const n9 = beat('n9');
  const {rows} = await c.run();
  must(rows.length === 2 && rows.every((r) => r.requester === 'dana' && r.approver === 'priya' && r.decided_at !== 'NULL')
    && rows[0].state === 'rejected' && rows[0].reason === 'Did you mean $229?' && rows[1].state === 'approved', `both decisions are on record (${JSON.stringify(rows)})`);
  await n9.at(3000);
  await c.light('rejected', RED);
  await n9.at(5000);
  await c.light('approved');
  await n9.said;
  await d.sleep(600);
  d.mark('tagline');
}
