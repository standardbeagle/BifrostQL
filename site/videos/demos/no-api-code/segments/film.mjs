// no-api-code: one continuous take in the returns desk, a web page that talks
// to BifrostQL and nothing else. The take stops when a claim does not hold.
//
//   1. The returns desk as the clerk sees it, and the server behind it.
//   2. The rules.
//   3. A refund that's too high, then one that waits, beside the requests and the table.
//   4. The manager: another button, and the approval.
import {showMain} from '../../../stage/take.mjs';
import {spoken} from '../../../stage/spoken.mjs';

export default async function run(d) {
  const {stage, line, cut, must} = spoken(d, import.meta.url);
  const cf = () => d.cf();
  const show = (path, ready) => showMain(d, `${stage.base}${path}`, ready, {cover: false});
  const desk = (who) => show(`/${who}`, () => window.ready === true);
  const last = () => cf().evaluate(() => window.calls.at(-1));
  const buttons = () => cf().evaluate(() => [...document.querySelectorAll('#order button')].map((b) => b.textContent));
  const light = (...a) => cf().evaluate((x) => window.light(...x), a);
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const said = (text) => cf().waitForFunction((t) => document.getElementById('say').textContent.includes(t), text, {timeout: 8000});
  const rows = () => cf().evaluate(() => window.rows.length);
  const type = async (id, text) => { await d.click(cf().locator(id), {after: 80}); await d.page.keyboard.press('Control+A'); await d.page.keyboard.type(text, {delay: 55}); };

  // --- 1. The desk, and the server behind it ------------------------------------------------
  await desk('omar');
  must((await buttons()).join() === 'Ship', `the clerk may only ship (${await buttons()})`);
  await d.stage();
  await d.hideCursor();
  const opening = d.push({x: 0, y: 0, width: 1920, height: 1080}, {from: {x: 800, y: 0, width: 1120, height: 630}, ms: 5200, scale: 1});
  await d.sleep(450);
  d.mark('open');
  const n1 = line('n1');
  await opening;
  await n1.done;
  await cut(() => show('/server', () => !!document.querySelector('[data-mark="1"]')));
  const shown = await stage.act('counts');
  must(shown.program === 14 && shown.rules === 7, `fourteen lines and seven rules (${JSON.stringify(shown)})`);
  const n2 = line('n2');
  await n2.at('whole server');
  await mark(0);
  await d.sleep(900);
  await mark(1);
  await n2.done;

  // --- 2. The rules ----------------------------------------------------------------------------
  await cut(() => show('/rules', () => !!document.querySelector('[data-mark="2"]')));
  const n3 = line('n3');
  await n3.at('ship');
  await mark(0);
  await n3.at('200');
  await mark(1);
  await n3.at('has to approve');
  await mark(2);
  await n3.at('nobody approves');
  await mark(3);
  await n3.done;

  // --- 3. Omar asks for a refund -----------------------------------------------------------------
  await cut(() => desk('omar-refund'));
  const n4 = line('n4');
  await type('#amount', '320');
  await type('#reason', 'Cracked headlamp');
  await d.click(cf().locator('#send'), {after: 100});
  await said('at most 200');
  must((await last()).answer.errors?.[0].message === 'amount must be at most 200.', `the limit's own message (${JSON.stringify((await last()).answer)})`);
  await d.hideCursor();
  await n4.done;
  const n5 = line('n5');
  await type('#amount', '32');
  await d.click(cf().locator('#send'), {after: 100});
  await said('Waiting for a manager');
  must((await stage.act('sql-rows', {sql: 'SELECT COUNT(*) AS n FROM refunds'})).rows[0].n === '0', 'nothing is written yet');
  must(await rows() === 0, 'the page shows the empty table');
  await d.hideCursor();
  await n5.done;

  // --- 4. Ruth ---------------------------------------------------------------------------------------
  const own = await stage.act('graphql-omar', {query: 'mutation { approve(pendingChangeId: 1) }'});
  must(own.errors, `Omar can't approve it (${JSON.stringify(own)})`);
  await cut(() => desk('ruth-refund'));
  must((await buttons()).join() === 'Ship,Cancel order', `the manager may cancel too (${await buttons()})`);
  const n6 = line('n6');
  await n6.at('which steps', 100);
  await light('#answer');
  await n6.at('Cancel order');
  await light('#order button', 'Cancel order');
  await n6.at('Waiting for approval');
  await light('main section', 'Waiting for approval');
  await n6.done;
  await light();
  const n7 = line('n7');
  await n7.at('approves');
  await d.click(cf().getByRole('button', {name: 'Approve'}), {after: 100});
  await said('Approved.');
  await cf().waitForFunction(() => document.getElementById('order').textContent.includes('Refunded'));
  must((await stage.act('sql-rows', {sql: 'SELECT amount AS amount FROM refunds'})).rows[0].amount === '32.00', 'the refund is in the table');
  await cf().waitForFunction(() => window.rows.length === 1);
  await d.hideCursor();
  await n7.done;
  // Said with the rules: a manager can't approve their own refund either.
  const second = await stage.act('graphql-ruth', {query: 'mutation { refunds(insert: {order_id: 4, amount: 10, reason: "Late parcel"}) }'});
  must(second.errors?.[0].extensions.code === 'PENDING_APPROVAL', `a manager's refund waits too (${JSON.stringify(second)})`);
  const self = await stage.act('graphql-ruth', {query: 'mutation { approve(pendingChangeId: 2) }'});
  must(/cannot approve their own/.test(self.errors?.[0].message), `nobody approves their own (${JSON.stringify(self)})`);
  const n8 = line('n8');
  await n8.done;
  await cut(() => desk('omar'));
  await d.hold('payoff: the refund on the desk', 1200);
  d.mark('tagline');
}
