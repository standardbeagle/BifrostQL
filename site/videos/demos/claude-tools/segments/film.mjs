// claude-tools: one continuous take on the stage's frame page.
//
//   1. The shop's app with Claude in it, and no tools: it can't say.
//   2. What a tool for one table takes: the definition Claude needs.
//   3. A connector on the orders line, and the tools it makes.
//   4. The same question again: the count, and what the database holds.
//   5. A line on products: a picture in the chat.
//   6. customers has no line: Claude has no way in.
//
// The chats are real (see upstream.mjs); the take shows their events at the
// voice's pace and stops when one did not go the way the voice says.
import {showMain, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// ms into a line at which each thing it names appears.
const CUES = {scroll: 4600, columns: 12600, line: 4700, tools: 8100, fact: 4300, media: 6200};

export default async function run(d) {
  const stage = stageClient(d);
  const {without, open, photo, email, noTools, tools, products, inDatabase} = await stage.state();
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
  const chat = () => cut(async () => { await page('/app', app); await cf().evaluate((r) => { window.orders(r, 'Products'); window.openChat(); }, products); });
  const type = (q, ms) => cf().evaluate(([a, b]) => window.type(a, b), [q, ms]);
  const play = (events, o) => cf().evaluate(([e, x]) => window.play(e, x), [events, o]);
  const calls = (turn) => turn.events.filter((e) => e.type === 'tool' && e.phase === 'call').map((e) => e.name);

  // What the voice claims about the chats.
  must(noTools === 0 && calls(without).length === 0, `without a line Claude is offered nothing (${noTools})`);
  must(!/\b[1-5]\b/.test(without.answer), `without tools Claude names no order (${without.answer})`);
  must(tools.includes('aggregate_orders') && tools.includes('media_products') && !tools.some((t) => /customers/.test(t)), `the tools (${tools})`);
  must(calls(open).join() === 'aggregate_orders' && /\b(2|two)\b/i.test(open.answer), `counted with aggregate_orders: two (${calls(open)}: ${open.answer})`);
  must([...inDatabase].sort().join() === 'open=east:1,open=west:2', `three open orders in the database, one of them east's (${inDatabase})`);
  must(calls(photo).includes('media_products'), `the picture came from media_products (${calls(photo)})`);
  const pictures = photo.events.filter((e) => e.type === 'media').flatMap((e) => e.items);
  must(pictures.some((p) => /tent/i.test(p.caption)), `the tent's picture (${pictures.map((p) => p.caption)})`);
  must(!/@/.test(email.answer) && !/ada@/.test(JSON.stringify(email.events)), `no email address (${email.answer})`);

  // --- 1. No tools -----------------------------------------------------------------------------
  await cf().waitForFunction(app, null, {timeout: 20000});
  await cf().evaluate((r) => { window.orders(r, 'Products'); window.openChat(); }, products);
  await d.stage();
  await d.hideCursor();
  const n1 = d.say('n1', {wait: false});
  const opened = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 70, width: 640, height: 360}, ms: 3600, scale: 1});
  await opened;
  await d.sleep(900);
  await type(without.question, 1500);
  await n1;
  const n2 = d.say('n2', {wait: false});
  await play(without.events, {words: 1200});
  d.mark('no-tools');
  await n2;

  // --- 2. A tool by hand ------------------------------------------------------------------------
  await cut(() => page('/definition', () => !!document.querySelector('.l')));
  const n3 = beat('n3');
  await n3.at(CUES.scroll);
  await cf().evaluate((ms) => new Promise((done) => {
    const box = [...document.querySelectorAll('*')].find((e) => e.scrollHeight > e.clientHeight + 40 && /auto|scroll|hidden/.test(getComputedStyle(e).overflowY)) || document.scrollingElement;
    const end = box.scrollHeight - box.clientHeight, t0 = performance.now();
    const go = (t) => { const k = Math.min(1, (t - t0) / ms); box.scrollTop = end * (k < 0.5 ? 2 * k * k : 1 - 2 * (1 - k) ** 2); k < 1 ? requestAnimationFrame(go) : done(); };
    requestAnimationFrame(go);
  }), 6000);
  // Back to the table's own columns, in the definition's list of what can be grouped by.
  await n3.at(CUES.columns);
  const columns = await cf().evaluate(() => {
    const ls = [...document.querySelectorAll('.l')], from = ls.findIndex((l) => l.textContent.includes('"customer_id"')) - 1;
    const list = ls.slice(from, from + 4); list.forEach((l) => l.classList.add('on'));
    ls[Math.max(0, from - 7)].scrollIntoView({behavior: 'smooth', block: 'start'});
    return list.map((l) => l.textContent.match(/"(\w+)"/)?.[1]);
  });
  must(columns.join() === 'id,customer_id,region,status', `the definition lists the table's columns (${columns})`);
  d.mark('definition');
  await n3.said;

  // --- 3. One line --------------------------------------------------------------------------------
  await cut(() => page('/tools', () => typeof window.line === 'function'));
  const n4 = beat('n4');
  await cf().evaluate(() => window.line(0));
  await n4.at(CUES.line); await cf().evaluate(() => window.rule(0));
  await n4.at(CUES.tools); await cf().evaluate(() => window.tools(0));
  await d.sleep(800);
  d.mark('one-line');
  await n4.said;

  // --- 4. The same question --------------------------------------------------------------------------
  await chat();
  const n5 = beat('n5');
  await type(open.question, 900);
  await play(open.events, {ms: 1700, words: 700});
  d.mark('answer');
  await n5.at(CUES.fact);
  await cut(async () => {
    await page('/sql', () => typeof window.consoleSet === 'function');
    await cf().evaluate((x) => window.consoleSet(x), {title: 'SQL Server · Shop', endpoint: 'the database itself', action: 'sql-rows', tint: {column: 'region', colors: {west: '#e3b341', east: '#39c5cf'}},
      request: "SELECT region, COUNT(*) AS open_orders\nFROM orders\nWHERE status = 'open'\nGROUP BY region ORDER BY open_orders DESC"});
  });
  await cf().evaluate(() => document.getElementById('run').click());
  await cf().waitForFunction(() => window.consoleRuns === 1, null, {timeout: 15000});
  const counted = (await cf().evaluate(() => window.consoleLast)).rows.map((x) => `${x.region}:${x.open_orders}`).join();
  must(counted === 'west:2,east:1', `SQL Server counts two open in the west, one in the east (${counted})`);
  await d.frame([cf().locator('#reqText'), cf().locator('#res table')], {pad: 30, ms: 1000, max: 1.4});
  d.mark('fact');
  await n5.said;
  await d.hold('payoff: the same question answered', 500);

  // --- 5. Pictures --------------------------------------------------------------------------------------
  await cut(async () => { await page('/tools', () => typeof window.line === 'function'); await cf().evaluate(() => { window.line(0); window.rule(0); window.tools(0); }); await d.sleep(500); });
  const n6 = beat('n6');
  await cf().evaluate(() => { window.line(1); window.rule(1); });
  await n6.at(CUES.media); await cf().evaluate(() => window.tools(1));
  await d.sleep(600);
  d.mark('second-line');
  await n6.said;
  await chat();
  const n7 = d.say('n7', {wait: false});
  await type(photo.question, 1100);
  await play(photo.events, {ms: 2400, words: 1200});
  d.mark('picture');
  await n7;

  // --- 6. What has no line ---------------------------------------------------------------------------------
  await chat();
  const n8 = d.say('n8', {wait: false});
  await type(email.question, 1300);
  await play(email.events, {ms: 1200, words: 1400});
  d.mark('no-line');
  await n8;
  await d.sleep(1400);
  d.mark('tagline');
}
