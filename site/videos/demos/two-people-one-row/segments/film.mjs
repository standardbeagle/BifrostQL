// two-people-one-row: one continuous take on the stage's frame page. Every
// request is a real one, sent with the token of the person named on screen. The
// take stops when a claim does not hold.
//
//   1. No rule yet: Dana marks order 1 paid, and Sam cancels it.
//   2. The orders in SQL Server: nothing says that the customer paid.
//   3. The host's own appsettings.json without the rule, then with it (the host restarts).
//   4. Dana and Sam both read order 4, at version 1.
//   5. Dana marks it paid.
//   6. Sam cancels it with the version they read: refused.
//   7. Sam reads it again, and 8. decides with the new version.
//   9. The limit, over the row as it is now.
import {consoleTake, must, AMBER, RED} from '../../../stage/console-take.mjs';

const ORDERS = 'SELECT id, status, version FROM orders';
const READ = `{
  orders(filter: { id: { _eq: 4 } }) {
    data { id status version }
  }
}`;
const plain = (status) => `mutation {
  orders(update: {
    id: 1, status: "${status}"
  })
}`;
const set = (status, version) => `mutation {
  orders(update: {
    id: 4, status: "${status}", version: ${version}
  })
}`;
const CUES = {dana: 2600, pan: 4800, sam: 8300, rule: 8800, token: 10800, read: 4200}; // ms into the line

export default async function run(d) {
  const c = await consoleTake(d, {colors: {dana: '#58a6ff', sam: '#d2a8ff'}});
  const {beat, cut} = c;
  const reads = (answer, status, version, what) => {
    const row = answer.data?.orders?.data?.[0];
    must(row?.status === status && row.version === version, `${what} (${JSON.stringify(answer)})`);
  };
  const stored = (answer, id, want, what) => {
    const row = answer.rows.find((r) => r.id === String(id));
    must(`${row.status} ${row.version}` === want, `${what} (${row.status} ${row.version})`);
  };
  const saved = (answer, id, what) => must(!answer.errors && answer.data.orders === id, `${what} (${JSON.stringify(answer)})`);

  // --- 1. Two saves, no rule ------------------------------------------------------------
  await c.both({who: 'dana', request: plain('paid'), other: {who: 'sam', request: plain('canceled')}});
  await d.stage();
  const opening = await c.openOn('main');
  const n1 = beat('n1');
  await opening.done;
  await n1.at(CUES.dana);
  saved(await c.run(), 1, 'Dana marks order 1 paid');
  await n1.at(CUES.pan);
  await c.look(640, 0, 640); // Sam's console alone
  await n1.at(CUES.sam);
  saved(await c.runSide(), 1, 'Sam cancels order 1');
  await n1.said;

  // --- 2. What is left --------------------------------------------------------------------
  await cut(() => c.sql(ORDERS));
  const n2 = beat('n2');
  stored(await c.run(), 1, 'canceled 1', "Sam's save wrote over Dana's");
  await c.look(0, 0, 800, 900);
  await c.lightRows([1], RED);
  const guarded = c.stage.act('guard'); // the host restarts while the voice explains
  await n2.said;
  await guarded;

  // --- 3. The rule ------------------------------------------------------------------------
  await cut(() => c.file('/settings-before', {marked: false}));
  const n3 = beat('n3');
  await n3.at(CUES.rule);
  await cut(() => c.settings());
  await n3.at(CUES.token);
  await c.light('concurrency-token: version');
  await n3.said;

  // --- 4. Both of them read order 4 -----------------------------------------------------------
  await cut(() => c.both({who: 'dana', request: READ, other: {who: 'sam', request: READ}}));
  const n4 = beat('n4');
  await n4.at(CUES.read);
  reads(await c.run(), 'open', 1, 'Dana reads version 1');
  reads(await c.runSide(), 'open', 1, 'Sam reads version 1');
  await c.light('"version": 1');
  await c.lightSide('"version": 1');
  await n4.said;

  // --- 5. Dana saves first -----------------------------------------------------------------
  await cut(() => c.both({who: 'dana', request: set('paid', 1), sql: ORDERS}));
  const n5 = beat('n5');
  await n5.at(900);
  saved(await c.run(), 4, 'Dana marks order 4 paid');
  stored(await c.runSide(), 4, 'paid 2', 'order 4 is paid at version 2');
  await c.lightRows([4]);
  await n5.said;

  // --- 6. Sam's save is out of date ------------------------------------------------------------
  await cut(() => c.ask('sam', set('canceled', 1), {hero: {path: 'errors.0.extensions.code', label: 'refused'}}));
  const n6 = beat('n6');
  await n6.at(1800);
  const stale = await c.run();
  must(stale.errors?.[0]?.extensions?.code === 'CONFLICT', `Sam's save is refused (${JSON.stringify(stale)})`);
  stored(await c.runSide(), 4, 'paid 2', "Dana's change stands");
  await c.lightRows([4]);
  await n6.said;
  await d.hold('payoff: the refusal', 500);

  // --- 7. Sam looks again ------------------------------------------------------------------------
  await cut(() => c.graphql('sam', READ));
  const n7 = beat('n7');
  await n7.at(700);
  reads(await c.run(), 'paid', 2, 'Sam reads what Dana saved');
  await c.light(['"status": "paid"', '"version": 2'], AMBER);
  await n7.said;

  // --- 8. and decides --------------------------------------------------------------------------------
  await cut(() => c.both({who: 'sam', request: set('refund due', 2), sql: ORDERS}));
  const n8 = beat('n8');
  await n8.at(700);
  saved(await c.run(), 4, "Sam's second save goes through");
  stored(await c.runSide(), 4, 'refund due 3', 'both saves are in the row');
  await c.lightRows([4]);
  await n8.said;

  // --- 9. The limit ------------------------------------------------------------------------------------
  const n9 = beat('n9');
  await c.look(640, 0, 640, 1200);
  await n9.said;
  await d.sleep(600);
  d.mark('tagline');
}
