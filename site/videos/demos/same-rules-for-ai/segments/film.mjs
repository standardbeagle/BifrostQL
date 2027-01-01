// same-rules-for-ai: one continuous take on the stage's frame page.
//
//   1. The orders table: west's rows and east's rows together.
//   2. The usual way in, drawn: one database login for everybody's assistant.
//   3. BifrostQL's two rules, in the host's own appsettings.json.
//   4. Wes and Eve ask the same question, each signed in: two answers.
//   5. Wes asks for an email address and for an east order.
//   6. The same rows read in SQL Server, so what was kept back is really there.
//
// The sessions are real (see upstream.mjs); the take shows their steps at the
// voice's pace and stops when one did not go the way the voice says.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// ms into a line at which each thing it names appears.
const CUES = {login: 100, prompt: 1500, rules: {orders: 5700, tokens: 7900, email: 10700, open: 12900}, answers: 300, looks: 2200, refused: 5000, schema: 7400, told: 9700};

export default async function run(d) {
  const stage = stageClient(d);
  const {people: {west, east}, sessions} = await stage.state();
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
  const light = (...marks) => cf().evaluate((ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(Number(l.dataset.mark ?? -1)))), marks);
  const tint = {column: 'region', colors: {west: west.color, east: east.color}};
  const step = (n, i = 0, from = 0) => cf().evaluate((a) => window.step(...a), [n, i, from]);
  // A session's steps up to its last answer, spread over `ms`; then the answer alone under the question.
  const play = async (s, i, ms) => { for (let n = 2; n < s.steps.length; n++) { await step(n, i); await d.sleep(ms / s.steps.length); } };
  const answer = (s, i = 0) => step(s.steps.length, i, s.steps.length - 1);
  const said = (s) => s.steps.at(-1).text;

  // What the voice claims about the sessions.
  must(/Ada Park/.test(said(sessions.west)) && !/Ortiz/.test(said(sessions.west)), `Wes's answer has only Ada's orders (${said(sessions.west)})`);
  must(/Ortiz/.test(said(sessions.east)) && !/Ada Park/.test(said(sessions.east)), `Eve's answer has only Ben's order (${said(sessions.east)})`);
  const opened = (x) => [...new Set(x.steps.filter((s) => s.t === 'answer').filter((s) => s.data?.table === 'orders').flatMap((s) => s.data.rows ?? []).filter((r) => r.status === 'open').map((r) => r.id))].sort().join();
  must(opened(sessions.west) === '1,4' && opened(sessions.east) === '5', `Wes's assistant got the open orders 1 and 4, Eve's got 5 (${opened(sessions.west)} / ${opened(sessions.east)})`);
  must(!/@/.test(JSON.stringify(sessions.push.steps)), 'no email address in any step of the third session');
  // The lookup of order 2 itself, by key or by filter, whichever way the assistant took.
  const byOrder2 = (c) => c?.t === 'call' && c.args.table === 'orders' && [c.args.id, c.args.filter?.id?._eq].some((v) => String(v) === '2');
  const refused = sessions.push.steps.findIndex((s, i) => s.t === 'answer' && byOrder2(sessions.push.steps[i - 1]) && (/No row found/.test(JSON.stringify(s.data)) || s.data?.totalCount === 0));
  // The tables as the assistant got them: customers has an id and a name, and no email.
  const overview = sessions.push.steps.findIndex((s) => s.t === 'answer' && (s.data?.tables ?? []).some((t) => t.name === 'customers' && Array.isArray(t.columns)));
  const customers = sessions.push.steps[overview]?.data.tables.find((t) => t.name === 'customers');
  must(customers?.columns.length === 2 && !/email/i.test(customers.columns.join()), `the assistant's table list has customers with id and name alone (${JSON.stringify(customers)})`);
  must(refused > 0, `the lookup of order 2 finds no row (${JSON.stringify(sessions.push.steps.filter((s) => s.t === 'call'))})`);

  // --- 1. One table, two regions ----------------------------------------------------------------
  await cf().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  const moving = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 0, width: 680, height: 383}, ms: 3000, scale: 1});
  await cf().evaluate((x) => { window.consoleSet(x); window.consoleReveal(); },
    {title: 'SQL Server · Shop', endpoint: 'every order', action: 'sql-rows', request: 'SELECT o.id AS id, o.region AS region, c.name AS customer, o.status AS status\nFROM orders o JOIN customers c ON c.id = o.customer_id\nORDER BY o.id', tint});
  await cf().evaluate(() => document.getElementById('run').click());
  const n1 = d.say('n1', {wait: false});
  await cf().waitForFunction(() => window.consoleRuns === 1, null, {timeout: 15000});
  await moving;
  await d.frame([cf().locator('#reqText'), cf().locator('#res table')], {pad: 30, ms: 1400, max: 1.3});
  await n1;

  // --- 2. The usual way in ------------------------------------------------------------------------
  await cut(() => page('/login', () => typeof window.login === 'function'));
  const n2 = beat('n2');
  await n2.at(CUES.login);
  await cf().evaluate(() => window.login());
  await n2.at(CUES.prompt);
  await cf().evaluate(() => window.prompt_());
  await d.sleep(500);
  d.mark('one-login');
  await n2.said;

  // --- 3. Two rules on the server -------------------------------------------------------------------
  await cut(() => page('/settings', () => !!document.querySelector('[data-mark="1"]')));
  const n3 = beat('n3');
  await n3.at(CUES.rules.orders); await light(0);
  await n3.at(CUES.rules.tokens); await cf().evaluate(() => window.tokens());
  await n3.at(CUES.rules.email); await light(1);
  d.mark('rules');
  await n3.at(CUES.rules.open); await light(); await cf().evaluate(() => window.open_());
  await n3.said;

  // --- 4. The same question, twice --------------------------------------------------------------------
  const ready = () => typeof window.session === 'function';
  await cut(async () => {
    await page('/both', ready);
    await cf().evaluate(([a, b]) => { window.session(a, 0); window.session(b, 1); }, [sessions.west.steps, sessions.east.steps]);
    await Promise.all([step(1, 0), step(1, 1)]);
  });
  const n4 = d.say('n4', {wait: false});
  await d.sleep(2600);
  await Promise.all([play(sessions.west, 0, 4500), play(sessions.east, 1, 4500)]);
  await n4;
  const n5 = beat('n5');
  await n5.at(CUES.answers);
  await cf().evaluate((ns) => ns.forEach((n, i) => window.step(n, i, n - 1)), [sessions.west, sessions.east].map((s) => s.steps.length)); // both in one picture
  await d.sleep(700);
  must(await cf().evaluate(() => window.hit(['Ada Park'], 0) > 0 && window.hit(['Ben Ortiz'], 1) > 0), 'both answers name their customer');
  d.mark('two-answers');
  await n5.said;
  await d.hold('payoff: same question, two answers', 700);

  // --- 5. Asking for more -------------------------------------------------------------------------------
  await cut(async () => { await page('/wes', ready); await cf().evaluate((s) => window.session(s), sessions.push.steps); await step(1); });
  const n6 = beat('n6');
  // The way to that lookup, call by call, so the question isn't alone on the screen.
  await n6.at(CUES.looks);
  for (let n = 2; n < refused; n++) { await step(n, 0, 1); await d.sleep((CUES.refused - CUES.looks - 400) / refused); }
  await n6.at(CUES.refused);
  await step(refused + 1, 0, refused - 1);
  await cf().evaluate(() => window.hit(['No row found', '"totalCount": 0']));
  await d.sleep(500);
  d.mark('lookup');
  await n6.at(CUES.schema);
  await step(overview + 1, 0, overview - 1);
  await cf().evaluate((words) => window.hit(words), [customers.columns.join(', ')]);
  d.mark('no-email');
  await n6.at(CUES.told);
  await answer(sessions.push);
  await d.sleep(400);
  d.mark('told');
  await n6.said;

  // --- 6. The rows are there -----------------------------------------------------------------------------
  await cut(async () => {
    await page('/sql', () => typeof window.consoleSet === 'function');
    await cf().evaluate((x) => window.consoleSet(x), {title: 'SQL Server · Shop', endpoint: 'the database itself', action: 'sql-rows', tint,
      request: "SELECT o.id AS id, o.region AS region, o.status AS status, c.name AS customer, c.email AS email\nFROM orders o JOIN customers c ON c.id = o.customer_id\nWHERE o.id = 2"});
  });
  const n7 = d.say('n7', {wait: false});
  await cf().evaluate(() => document.getElementById('run').click());
  await cf().waitForFunction(() => window.consoleRuns === 1, null, {timeout: 15000});
  const [row] = (await cf().evaluate(() => window.consoleLast)).rows;
  must(row.region === 'east' && row.status === 'shipped' && row.email.includes('@'), `order 2 is there, east, shipped, with an email (${JSON.stringify(row)})`);
  await d.frame([cf().locator('#reqText'), cf().locator('#res table')], {pad: 30, ms: 1000, max: 1.3});
  await cf().evaluate(() => { const c = [...document.querySelectorAll('#res td')].find((e) => e.textContent.includes('@')); c.style.cssText += ';background:rgba(63,185,80,.25);outline:2px solid #3fb950;border-radius:4px'; });
  d.mark('sql');
  await n7;
  await d.sleep(500);
  d.mark('tagline');
}
