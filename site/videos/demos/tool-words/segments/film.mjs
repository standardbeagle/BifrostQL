// tool-words: one continuous take on the stage's frame page.
//
//   1. A question at the general tools, and the calls it takes.
//   2. The answer, and what had to be worked out for it.
//   3. The tool file: a name, a description, an input.
//   4. The rest of it: where it starts, what comes along, which rows.
//   5. A misspelled column: the host stops at startup and says which.
//   6. The same question: the shop's own tool brings back the orders in one call.
//
// Both sessions and the refusal are real (see upstream.mjs); the take shows
// them at the voice's pace and stops when one did not go the way the voice says.
import {showMain, stageClient} from '../../../stage/take.mjs';

const OWN = 'orders_a_customer_is_waiting_for';
const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// ms into a line at which each thing it names appears.
const CUES = {ask: 1600, calls: 6000, answer: 5000, assumed: 8300, file: 7700, words: [8700, 9300, 11700], rows: [500, 2200, 3200, 5600], typo: 300, log: 3000, again: 1500, own: 3000};

export default async function run(d) {
  const stage = stageClient(d);
  const {sessions: {before, after}} = await stage.state();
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
  // From the whole page, close in on the text of these lines. A line's box is as wide as the page, so the text's own width is measured in the page.
  const zoom = async (...marks) => {
    let x0 = Infinity, y0 = Infinity, x1 = 0, y1 = 0;
    for (const k of marks) {
      const line = cf().locator(`[data-mark="${k}"] span`), box = await d.box(line);
      const [from, to] = await line.evaluate((el) => {
        const all = el.getBoundingClientRect(), range = document.createRange();
        range.selectNodeContents(el);
        const text = range.getBoundingClientRect();
        return [(text.left - all.left) / all.width, (text.right - all.left) / all.width];
      });
      x0 = Math.min(x0, box.x + from * box.width); x1 = Math.max(x1, box.x + to * box.width);
      y0 = Math.min(y0, box.y); y1 = Math.max(y1, box.y + box.height);
    }
    const width = Math.min(1920, Math.max(1050, x1 - x0 + 100)), height = width * 9 / 16;
    // Film pixels, 1920 wide. The caption bar lies over the last tenth of the picture, so the lines sit in the middle of what's above it.
    const clamp = (v, max) => Math.max(0, Math.min(max, v));
    await d.frame([{x: clamp(x0 - 50, 1920 - width), y: clamp((y0 + y1) / 2 - height * 0.45, 1080 - height), width, height}], {ms: 900, pad: 0});
  };
  const marked = () => !!document.querySelector('[data-mark="0"]');
  const step = (n, from = 0) => cf().evaluate((a) => window.step(a[0], 0, a[1]), [n, from]);
  const calls = (s) => s.steps.filter((x) => x.t === 'call').map((x) => x.tool);
  const right = (s) => { const t = s.steps.at(-1).text; return /\b4\b/.test(t) && /\b1\b/.test(t) && !/(order\s*#?|#)5\b/i.test(t) && /\bopen\b/i.test(t); };

  // What the voice claims about the sessions.
  must(calls(before)[0] === 'bifrost_schema_overview' && calls(before).includes('bifrost_query') && !calls(before).includes(OWN), `the general tools read the tables, then the rows (${calls(before)})`);
  // The assistant may check the rows once more afterwards. That stays on screen, and the counter counts it.
  const brought = after.steps.find((s) => s.t === 'answer')?.data?.data?.stillOpen?.map((o) => o.id);
  must(calls(after)[0] === OWN && brought?.join() === '4,1', `the shop's tool comes first and its one call brings back orders 4 and 1 (${calls(after)}: ${brought})`);
  must(right(before) && right(after), `both answers name orders 1 and 4 (${before.steps.at(-1).text} / ${after.steps.at(-1).text})`);

  const {refusal} = await stage.state();
  must(refusal.includes(OWN) && refusal.includes("'staus'"), `the host's log names the tool and the column (${refusal})`);

  // --- 1 and 2. The general tools -----------------------------------------------------------------------
  await cf().waitForFunction(() => typeof window.session === 'function', null, {timeout: 20000});
  await cf().evaluate((s) => window.session(s), before.steps);
  await d.stage();
  await d.hideCursor();
  const n1 = beat('n1');
  const opened = d.push({x: 0, y: 0, width: 1280, height: 720}, {from: {x: 0, y: 0, width: 560, height: 315}, ms: 3600, scale: 1});
  await n1.at(CUES.ask);
  await step(1);
  await opened;
  await n1.at(CUES.calls);
  const last = before.steps.length - 1;
  const show = (n) => step(n, n > 4 ? n - 3 : 0);
  await show(2); await d.sleep(700); await show(3);
  await n1.said;
  const n2 = beat('n2');
  // The tables stay while the voice names them; then each call comes with its answer.
  await n2.at(1100);
  const pairs = Array.from({length: Math.ceil((last - 3) / 2)}, (_, i) => Math.min(last, 5 + 2 * i));
  for (const n of pairs) { await show(n); await d.sleep(3700 / pairs.length); }
  await n2.at(CUES.answer);
  await step(before.steps.length, last);
  d.mark('general');
  // The assistant's own words on what it took open or waiting to mean, when its answer has them.
  const assumed = before.steps.at(-1).text.split(/(?<=[.!?:])\s+|\n/).find((l) => /\b(taken?|taking|assum\w*|treat\w*|count\w*|read(ing)?)\b/i.test(l) && /\b(open|waiting|mean\w*|deliver\w*|ship\w*)\b/i.test(l));
  await n2.at(CUES.assumed);
  if (!assumed || !await cf().evaluate((t) => window.hitSentence(t), assumed.replace(/[*`]/g, '').trim())) await cf().evaluate(() => window.hit(['open']));
  await n2.said;

  // --- 3 and 4. The file --------------------------------------------------------------------------------
  await cut(() => page('/file', marked));
  const n3 = beat('n3');
  await n3.at(CUES.file); await zoom(0, 1, 2);
  for (const [i, ms] of CUES.words.entries()) { await n3.at(ms); await light(i); }
  d.mark('words');
  await n3.said;
  const n4 = beat('n4');
  await n4.at(CUES.rows[0]); await light(3); await d.unfocus({ms: 700});
  await n4.at(CUES.rows[1]); await light(4); await zoom(4, 5, 6);
  await n4.at(CUES.rows[2]); await light(5);
  await n4.at(CUES.rows[3]); await light(5, 6);
  d.mark('rows');
  await n4.said;

  // --- 5. A misspelled column ------------------------------------------------------------------------------------
  await cut(() => page('/typo', marked));
  await light(0);
  const n5 = beat('n5');
  await n5.at(CUES.typo); await zoom(0);
  await n5.at(CUES.log);
  await cut(() => page('/refusal', marked));
  await light(0, 1);
  d.mark('refusal');
  await n5.said;

  // --- 6. The same question ---------------------------------------------------------------------------
  await cut(() => page('/file', marked));
  const n6 = beat('n6');
  await light(6); await zoom(6);
  await n6.at(CUES.again);
  await cut(async () => { await page('/after', () => typeof window.session === 'function'); await cf().evaluate((s) => window.session(s), after.steps); await step(1); });
  await n6.at(CUES.own);
  await step(2); await d.sleep(900); await step(3);
  await cf().evaluate(() => window.hit(['"stillOpen"', '"id": 4, "status": "open"', '"id": 1, "status": "open"']));
  for (let n = 4; n < after.steps.length; n++) { await d.sleep(700); await step(n); }
  d.mark('one-call');
  await n6.said;
  const n7 = d.say('n7', {wait: false});
  await step(after.steps.length);
  d.mark('answer');
  await n7;
  await d.hold("payoff: the same answer, by the shop's meaning", 600);
  d.mark('tagline');
}
