// ai-change: one continuous take on the stage's frame page.
//
//   1. Wes asks Claude, in the shop's app, to mark an order as shipped.
//   2. The two usual choices, drawn: read only, or write unseen.
//   3. The settings line that allows proposals, for updates only.
//   4. Claude looks the order up and proposes; the order is still open.
//   5. Wes approves; the order is shipped.
//   6. A second proposal, declined with a reason; the order stays open.
//   7. SQL Server's rows.
//
// The conversation is real and so are the statuses (see upstream.mjs): the
// take shows them at the voice's pace and stops when one did not go the way
// the voice says.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// ms into a line at which each thing it names appears.
const CUES = {ask: 2500, ways: [200, 3100], plan: 6300, update: 9800, may: 10600, listed: 12000, contents: 3600, decline: 7900, now: 1900, own: 4700};

export default async function run(d) {
  const stage = stageClient(d);
  const {before, ship, hold, items, changed} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const page = (path, ready) => showMain(d, at(path), ready, {cover: false});
  const app = () => typeof window.play === 'function';
  const orders = (rows) => cf().evaluate((r) => window.orders(r), rows);
  const type = (q, ms) => cf().evaluate(([a, b]) => window.type(a, b), [q, ms]);
  const play = (events, o) => cf().evaluate(([e, x]) => window.play(e, x), [events, o]);
  const status = (rows, id) => rows.find((r) => String(r.order) === String(id))?.status;
  const card = (t) => t.events.findIndex((e) => e.type === 'confirmation');

  // What the voice claims about the conversation.
  for (const [t, id] of [[ship, 4], [hold, 1]]) {
    const c = t.events[card(t)];
    must(c.operation === 'update' && c.table === 'orders' && c.rows.length === 1 && String(c.rows[0].id) === String(id) && c.rows[0].status === 'shipped', `one card, order ${id} to shipped (${JSON.stringify(c)})`);
    must(status(t.waiting, id) === 'open', `order ${id} is open while the card waits (${JSON.stringify(t.waiting)})`);
  }
  must(status(ship.after, 4) === 'shipped' && status(hold.after, 1) === 'open', 'order 4 shipped, order 1 still open');
  must(changed.map(String).join() === '4', `of the five rows in SQL Server only order 4 changed (${changed})`);
  must(items.some((i) => i.name === 'Trail tent'), 'order 1 has a trail tent');
  const reply = hold.events.filter((e) => e.type === 'delta').map((e) => e.text).join('');
  must(/\b(tent|packed)\b/i.test(reply), `Claude's answer shows it got the reason (${reply})`);

  // --- 1. The request ---------------------------------------------------------------------------
  await cf().waitForFunction(app, null, {timeout: 20000});
  await cf().evaluate((r) => { window.orders(r); window.openChat(); }, before);
  await d.stage();
  await d.hideCursor();
  const n1 = beat('n1');
  const opened = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 70, width: 640, height: 360}, ms: 3600, scale: 1});
  await n1.at(CUES.ask);
  await type(ship.question, 2000);
  await opened;
  await n1.said;

  // --- 2. The usual choices ----------------------------------------------------------------------
  await cut(() => page('/choices', () => typeof window.way === 'function'));
  const n2 = beat('n2');
  for (const [i, ms] of CUES.ways.entries()) { await n2.at(ms); await cf().evaluate((k) => window.way(k), i); }
  await d.sleep(500);
  d.mark('choices');
  await n2.said;

  // --- 3. One line -----------------------------------------------------------------------------------
  await cut(() => page('/settings', () => typeof window.may === 'function'));
  const n3 = beat('n3');
  await n3.at(CUES.plan); await cf().evaluate(() => window.rule(1));
  await n3.at(CUES.update); await cf().evaluate(() => window.rule(2));
  await n3.at(CUES.may); await cf().evaluate(() => window.may());
  await d.sleep(900);
  d.mark('line');
  await n3.said;

  // --- 4. The proposal ---------------------------------------------------------------------------------
  await cut(async () => { await page('/app', app); await cf().evaluate((r) => { window.orders(r); window.openChat(); }, before); await type(ship.question, 1); });
  const n4 = beat('n4');
  const c1 = card(ship);
  await play(ship.events.slice(0, c1 + 1), {ms: 4600, words: 900});
  await orders(ship.waiting);
  d.mark('proposal');
  await n4.at(CUES.listed);
  await cf().evaluate(() => window.point(4));
  d.mark('still-open');
  await n4.said;
  await d.hold('the proposal waits', 400);

  // --- 5. Approved ----------------------------------------------------------------------------------------
  const n5 = d.say('n5', {wait: false});
  await cf().evaluate(() => window.press('yes'));
  await play(ship.events, {from: c1 + 1, ms: 900, words: 1400});
  await orders(ship.after);
  d.mark('approved');
  await n5;
  await d.hold('payoff: order 4 is shipped', 500);

  // --- 6. Declined -------------------------------------------------------------------------------------------
  const n6 = beat('n6');
  await type(hold.question, 900);
  const c2 = card(hold);
  await play(hold.events.slice(0, c2 + 1), {ms: 1000, words: 300});
  await n6.at(CUES.contents);
  await cf().evaluate((rows) => window.fact('In order 1', rows), items.map((i) => `${i.quantity} × ${i.name}`));
  await n6.at(CUES.decline);
  await cf().evaluate(() => window.press('no'));
  await cf().evaluate((r) => window.why(r, 1300), hold.events.find((e) => e.type === 'confirmation-resolved').reason);
  await play(hold.events, {from: c2 + 1, ms: 900, words: 1400});
  await orders(hold.after);
  d.mark('declined');
  await n6.said;

  // --- 7. What SQL Server has -------------------------------------------------------------------------------------
  await cut(() => page('/sql', () => typeof window.now === 'function'));
  const n7 = beat('n7');
  await n7.at(CUES.now);
  await cf().evaluate(() => window.now());
  await d.sleep(1300);
  d.mark('stored');
  must(before.length === 3, `Wes's list has three orders (${JSON.stringify(before)})`);
  await n7.at(CUES.own);
  await cf().evaluate(() => window.own('west'));
  await d.sleep(600);
  d.mark('own-region');
  await n7.said;
  await d.sleep(500);
  d.mark('tagline');
}
