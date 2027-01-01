// The take's side of stage/signed-in.mjs: people send requests in a GraphQL
// console (left or full frame), and SQL Server's own answer stands beside it.
//
//   const c = await consoleTake(d, {colors: {dana: '#58a6ff', priya: '#d2a8ff'}});
//   await c.cut(() => c.settings());                     // the host's rules; c.mark(i) lights one
//   await c.cut(() => c.graphql('dana', REQUEST));       // full frame, signed in as dana
//   const answer = await c.run();                        // clicks Run on camera
//   await c.cut(() => c.both({who, request, sql}));      // console left, SQL right
//   await c.cut(() => c.both({who, request, other: {who, request}})); // two people side by side
//   await c.runSide();                                   // clicks Run in the right console
//
// Every Run is a real request; c.must(cond, what) stops the take when a claim
// does not hold.
import {onPage, showMain, sideFrame, split, stageClient, unsplit} from './take.mjs';

export const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export async function consoleTake(d, {colors = {}} = {}) {
  const stage = stageClient(d);
  const {people = {}, db} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const ready = () => typeof window.consoleSet === 'function';
  let side = false;

  // A change of picture behind a still of the last one.
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    await d.hideCursor();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const single = async () => { if (side) { await unsplit(d); side = false; } };
  // `claims: true` prints what the person's token says under the header, decoded as it is sent.
  const caller = (who, claims) => ({name: who[0].toUpperCase() + who.slice(1), role: people[who].role, color: colors[who],
    ...(claims && {claims: people[who].token, keys: ['sub', 'role']})});
  const setGraphql = (who, request, {claims, ...extra} = {}, frame = cf()) => frame.evaluate((c) => window.consoleSet(c),
    {title: 'GraphQL', endpoint: '', action: `graphql-${who}`, request, caller: caller(who, claims), ...extra});
  const setSql = (frame, request, extra = {}) => frame.evaluate((c) => window.consoleSet(c),
    {title: 'SQL Server', endpoint: db.name, action: 'sql-rows', request, ...extra});
  const page = (path) => showMain(d, at(path), ready, {cover: false});
  const answerTo = async (frame, press) => {
    const before = await frame.evaluate(() => window.consoleRuns);
    await press(frame.getByRole('button', {name: /^Run/}));
    await frame.waitForFunction((n) => window.consoleRuns > n, before, {timeout: 20000});
    return frame.evaluate(() => window.consoleLast);
  };
  const termSet = async (lines) => must(await cf().evaluate((l) => {
    window.termSet(l);
    return document.getElementById('m').getBoundingClientRect().bottom <= window.innerHeight;
  }, lines), 'the terminal shows every line');
  // Splits the picture and answers the page on the right, once it is loaded.
  const beside = async (path, frac) => {
    await split(d, at(path), frac);
    side = true;
    for (let i = 0; ; i++) {
      const f = sideFrame(d);
      // By its address: a page that is being replaced still answers.
      if (f?.url() === at(path) && await f.evaluate(ready).catch(() => false)) return f;
      if (i > 200) throw new Error('take: the second console never loaded');
      await d.sleep(100);
    }
  };
  // {marked: false}: a file without the line the film points at yet
  const file = async (path, {marked = true} = {}) => {
    await single();
    await showMain(d, at(path), marked ? () => !!document.querySelector('[data-mark="0"]') : () => !!document.querySelector('.l'), {cover: false});
  };
  const click = async (frame) => {
    const answer = await answerTo(frame, (run) => d.click(run, {after: 100}));
    await d.hideCursor();
    return answer;
  };

  // Text in a console's request or answer, marked with a colour (green unless
  // given). The words may run over several of the page's coloured spans. Words
  // below the edge of a long answer are scrolled into view.
  const light = (frame, words, color = '63,185,80') => frame.evaluate(([ws, rgb]) => {
    let last;
    for (const w of ws) {
      const nodes = [], walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
      for (let n = walk.nextNode(); n; n = walk.nextNode()) if (!document.querySelector('#req') || n.parentElement.closest('#res,#req')) nodes.push(n); // a settings page: anywhere on it
      const from = nodes.map((n) => n.data).join('').indexOf(w), to = from + w.length;
      if (from < 0) throw new Error(`nothing on the page reads ${w}`);
      let start = 0;
      for (const n of nodes) {
        const end = start + n.data.length;
        if (end > from && start < to) {
          const r = document.createRange(), m = document.createElement('mark');
          r.setStart(n, Math.max(0, from - start)); r.setEnd(n, Math.min(n.data.length, to - start));
          m.style.cssText = `background:rgba(${rgb},.32);color:inherit;box-shadow:0 3px rgba(${rgb},.32),0 -3px rgba(${rgb},.32)`;
          r.surroundContents(m); last = m;
        }
        start = end;
      }
    }
    const res = last.closest('#res');
    if (res && last.getBoundingClientRect().bottom > res.getBoundingClientRect().bottom) last.scrollIntoView({block: 'end', behavior: 'smooth'});
  }, [[].concat(words), color]);

  // Whole rows of a table answer, by their first column.
  const lightRows = (frame, ids, color = '63,185,80') => frame.evaluate(([want, rgb]) => {
    for (const id of want) {
      const row = [...document.querySelectorAll('#res tr')].find((tr) => tr.querySelector('td')?.textContent.trim() === String(id));
      if (!row) throw new Error(`no row ${id} in the answer`);
      for (const td of row.cells) td.style.background = `rgba(${rgb},.28)`;
    }
  }, [ids, color]);

  return {
    stage, cut, must, people, cf,
    side: () => sideFrame(d),
    settings: () => file('/settings'),
    file, // a page with marked lines the demo's upstream serves
    code: () => file('/code'),
    mark: (i) => cf().evaluate((k) => window.mark(k), i),
    graphql: async (who, request, extra) => { await single(); await page('/console'); await setGraphql(who, request, extra); },
    ask: (who, request, extra) => setGraphql(who, request, extra), // the console already on screen, another request or person
    sql: async (request, extra) => { await single(); await page('/sql'); await setSql(cf(), request, extra); },
    both: async ({who, request, sql, other, frac = 0.5, extra, sideExtra}) => {
      await single();
      await page('/console');
      await setGraphql(who, request, extra);
      const right = await beside(other ? '/console' : '/sql', frac);
      if (other) await setGraphql(other.who, other.request, sideExtra, right);
      else await setSql(right, sql, sideExtra);
    },
    // A terminal (left), SQL Server beside it. The demo prints what its action answered.
    terminal: async (lines, {sql, frac = 0.5}) => {
      await single();
      await showMain(d, at('/terminal'), () => typeof window.termSet === 'function', {cover: false});
      await termSet(lines);
      await setSql(await beside('/sql', frac), sql);
    },
    termSet,
    run: () => click(cf()),
    // Before the first picture: the film opens on the answer.
    runUnseen: () => answerTo(cf(), (run) => run.evaluate((button) => button.click())),
    runSideUnseen: () => answerTo(sideFrame(d), (run) => run.evaluate((button) => button.click())),
    runSide: () => click(side ? sideFrame(d) : cf()),
    light: (words, color) => light(cf(), words, color),
    lightSide: (words, color) => light(side ? sideFrame(d) : cf(), words, color),
    lightRows: (ids, color) => lightRows(side ? sideFrame(d) : cf(), ids, color),
    // The page's own px (1280 wide), full frame.
    look: (x, y, width, ms = 700) => d.frame([onPage(d, {x, y, width, height: Math.round(width * 9 / 16)})], {pad: 0, ms}),
    // An opening that moves: in on the page's top left corner, `width` px of it. The film starts at the
    // mark `open` (demo.json keeps the take from there), with the page set up and the camera under way.
    // The push runs on; `await opening.done` waits for it.
    open: async (x, y, width, ms) => {
      const done = d.push(onPage(d, {x, y, width, height: Math.round(width * 9 / 16)}), {pad: 0, ms});
      await d.sleep(450);
      d.mark('open');
      return {done};
    },
    // The same with two consoles side by side: the film opens on one and pans to the other when the
    // story goes there. A lit word is too small a change for the strict lint's moving opening.
    openOn: function (pane, ms = 3200) { return this.open(pane === 'side' ? 560 : 0, 0, 720, ms); },
    lookAt: function (pane, ms) { return this.look(pane === 'side' ? 560 : 0, 0, 720, ms); },
    // A real request the picture doesn't show, for a claim the voice makes in passing.
    unseen: (who, query) => stage.act(`graphql-${who}`, {query}),
    // A beat's cues, in ms after its line starts.
    beat: (id) => {
      const start = Date.now();
      return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
    },
  };
}
export const RED = '248,81,73';
export const AMBER = '227,179,65';
