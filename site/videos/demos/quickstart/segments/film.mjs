// quickstart: one continuous take on the stage's frame page, following the
// quickstart page step by step. The commands, the build, the queries and the
// restart are real; the take stops when a claim does not hold.
//
//   1. The Shop database, from its own catalog.
//   2. dotnet new web and the two packages.
//   3. appsettings.json, then Program.cs, then dotnet run.
//   4. GraphiQL: the nested orders query, and the same order read in SQL.
//   5. What SQL Server ran for that request, for five orders and for five thousand.
//   6. A gift_note column added in SQL: refused until a restart, then it answers.
import {onPage, showMain, sideFrame, split, stageClient, unsplit} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const NESTED = `{
  orders(sort: [id_asc]) {
    data {
      id
      status
      customers { name }
      order_items {
        data {
          quantity
          products { name price }
        }
      }
    }
  }
}`;
// ms into the line at which each column of the queries page fills in.
const QUERIES = {few: 1900, many: 6900};
const NOTE = 'Happy birthday';
const WRITE_NOTE = `mutation {
  orders(update: {
    id: 1
    gift_note: "${NOTE}"
  })
}`;
const READ_NOTE = NESTED.replace('status', 'status\n      gift_note');

export default async function run(d) {
  const stage = stageClient(d);
  const {app} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const term = (lines) => cf().evaluate((l) => window.termSet(l), lines);
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  // A change of picture behind a still of the last one.
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const hasTerm = () => typeof window.termSet === 'function';
  const hasConsole = () => typeof window.consoleSet === 'function';

  // GraphiQL, driven as a person would: the text typed in its editor, its own
  // play button pressed, its result pane read.
  const EDITOR = '.graphiql-query-editor .CodeMirror';
  const RESULT = '.result-window .CodeMirror';
  const typeQuery = (text, ms = 1500) => cf().evaluate(async ([sel, t, total]) => {
    const cm = document.querySelector(sel).CodeMirror;
    const steps = 45;
    for (let i = 1; i <= steps; i++) {
      cm.setValue(t.slice(0, Math.ceil((t.length * i) / steps)));
      await new Promise((r) => setTimeout(r, total / steps));
    }
  }, [EDITOR, text, ms]);
  const execute = async (expect) => {
    await d.click(cf().locator('.graphiql-execute-button'), {after: 100});
    await cf().waitForFunction(([sel, e]) => document.querySelector(sel)?.CodeMirror.getValue().includes(e), [RESULT, expect], {timeout: 20000});
    const answer = JSON.parse(await cf().evaluate((sel) => document.querySelector(sel).CodeMirror.getValue(), RESULT));
    must(!answer.errors, `GraphiQL answers without errors (${JSON.stringify(answer).slice(0, 300)})`);
    return answer.data;
  };
  // GraphiQL's two halves, close enough to read: the query with its play button, the top of the answer.
  const onQuery = (ms = 700) => d.frame([onPage(d, {x: 60, y: 10, width: 640, height: 360})], {pad: 0, ms});
  const onAnswer = (ms = 700) => d.frame([onPage(d, {x: 655, y: 30, width: 610, height: 343})], {pad: 0, ms});
  // Point at what the voice names: these words are marked in GraphiQL's answer (green, or the color given), or their cells in the SQL console's table.
  const light = (words, color = '63,185,80') => cf().evaluate(([sel, ws, rgb]) => {
    const cm = document.querySelector(sel).CodeMirror, text = cm.getValue();
    for (const w of ws) {
      const i = text.indexOf(w);
      if (i < 0) throw new Error(`the answer has no ${w}`);
      cm.markText(cm.posFromIndex(i), cm.posFromIndex(i + w.length), {css: `background:rgba(${rgb},.3)`});
    }
  }, [RESULT, [].concat(words), color]);
  const lightCells = (frame, selector) => frame.evaluate((s) => document.querySelectorAll(s).forEach((td) => td.classList.add('hit')), selector);
  const openGraphiql = async (reload = false) => {
    const ready = `!!document.querySelector('${EDITOR}')`;
    await showMain(d, `${app.url}/graphiql`, ready, {cover: false, reload});
    if (await cf().evaluate(() => localStorage.getItem('graphiql:theme')) !== 'dark') { // GraphiQL's own dark theme
      await cf().evaluate(() => { localStorage.setItem('graphiql:theme', 'dark'); location.reload(); });
      await d.waitFor(`document.body.classList.contains('graphiql-dark') && ${ready}`);
    }
    await cf().evaluate((sels) => { // a size that reads on a phone, and still fits order 1 on the page
      for (const s of sels) {
        const cm = document.querySelector(s)?.CodeMirror;
        cm?.getWrapperElement().style.setProperty('font-size', '17px', 'important');
        cm?.getWrapperElement().style.setProperty('line-height', '1.42', 'important');
        cm?.refresh();
      }
      document.querySelector(sels[0]).CodeMirror.setValue('');
    }, [EDITOR, RESULT]);
  };

  // --- 1. The database -------------------------------------------------------------------
  await cf().waitForFunction(() => !!document.querySelector('[data-table="orders"]'), null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  const created = stage.act('create'); // the commands run now; the terminal shows each when it is done
  const n1 = d.say('n1', {wait: false});
  // Opens close on orders and draws back to all four tables.
  await d.push({x: 0, y: 0, width: 1280, height: 720}, {from: cf().locator('[data-table="orders"]'), ms: 3600, scale: 1});
  await n1;

  // --- 2. dotnet new web, and the packages ----------------------------------------------------
  await cut(() => showMain(d, at('/terminal'), hasTerm, {cover: false}));
  const n2 = d.say('n2', {wait: false});
  const spoken = Date.now();
  const shown = [];
  for (const cmd of ['dotnet new web -n ShopApi', 'dotnet add package BifrostQL.Server', 'dotnet add package BifrostQL.SqlServer']) {
    if (shown.length === 3) await d.sleep(Math.max(0, 6400 - (Date.now() - spoken))); // the packages come when the voice does
    await term([...shown, {t: 'cmd', s: cmd}]);
    let done;
    for (let t = 0; !done; t += 200) {
      done = (await stage.act('steps')).steps.find((s) => s.cmd === cmd);
      if (t > 90000) throw new Error(`take: ${cmd} never finished`);
      if (!done) await d.hold('the command runs', 200);
    }
    await d.sleep(900);
    shown.push({t: 'cmd', s: cmd}, {t: 'ok', s: done.ok});
    if (shown.length === 2) shown.push({t: 'cmd', s: 'cd ShopApi'});
    await term(shown);
    await d.sleep(700);
  }
  await created;
  await stage.act('write');
  const running = stage.act('run'); // restored and compiled while the two files are on screen
  await n2;

  // --- 3. The two files, and dotnet run -------------------------------------------------------
  await cut(() => showMain(d, at('/settings'), () => !!document.querySelector('[data-mark="1"]'), {cover: false}));
  const n3 = d.say('n3', {wait: false});
  await d.sleep(400);
  await mark(0);
  await d.sleep(3200);
  await mark(1);
  await n3;

  await cut(() => showMain(d, at('/program'), () => !!document.querySelector('[data-mark="2"]'), {cover: false}));
  const n4 = d.say('n4', {wait: false});
  await d.frame([cf().locator('main')], {pad: 20, ms: 900, max: 1.25});
  await mark(0);
  await d.sleep(3600);
  await mark(1);
  await d.sleep(1500);
  await mark(2);
  await n4;

  await cut(() => showMain(d, at('/terminal'), hasTerm, {cover: false}));
  await term([{t: 'cmd', s: 'dotnet run --urls http://127.0.0.1:5000'}]);
  const n5 = d.say('n5', {wait: false});
  const up = await running;
  await d.sleep(1300);
  await term([{t: 'cmd', s: 'dotnet run --urls http://127.0.0.1:5000'}, {t: 'ok', s: up.listening}]);
  await n5;

  // --- 4. The nested query ------------------------------------------------------------------
  await cut(() => openGraphiql());
  const n6 = d.say('n6', {wait: false});
  await onQuery(900);
  await typeQuery(NESTED, 3000);
  await d.sleep(500);
  const {orders} = await execute('Trail tent');
  const first = orders.data[0];
  must(orders.data.length === 5 && first.customers.name === 'Ada Park', `five orders, the first Ada Park's (${JSON.stringify(first)})`);
  must(JSON.stringify(first.order_items.data.map((i) => [i.quantity, i.products.name])) === JSON.stringify([[1, 'Trail tent'], [2, 'Headlamp']]),
    `order 1 holds a trail tent and two headlamps (${JSON.stringify(first.order_items)})`);
  await d.hideCursor();
  await d.unfocus({ms: 900}); // the whole query beside its answer
  const measuring = stage.act('measure'); // off camera; its page follows the SQL answer
  await n6;

  await cut(async () => {
    await cf().evaluate((sel) => { // the answer alone, in the half it gets
      document.querySelector('.graphiql-editors').parentElement.style.display = 'none';
      const cm = document.querySelector(sel).CodeMirror;
      cm.getWrapperElement().style.setProperty('font-size', '20px', 'important');
      cm.refresh();
      cm.scrollTo(0, cm.heightAtLine(cm.getValue().split('\n').findIndex((l) => l.includes('"id": 1')), 'local'));
    }, RESULT);
    await split(d, at('/sql'), 0.5);
    const side = await waitSide(d, hasConsole);
    await side.evaluate((c) => window.consoleSet(c), {title: 'SQL Server', endpoint: 'Shop', action: 'sql-rows',
      request: 'SELECT o.id AS id, c.name AS customer, i.quantity AS qty, p.name AS product\nFROM orders o\nJOIN customers c ON c.id = o.customer_id\n'
        + 'JOIN order_items i ON i.order_id = o.id\nJOIN products p ON p.id = i.product_id\nWHERE o.id = 1'});
  });
  const n7 = d.say('n7', {wait: false});
  await d.sleep(400);
  await d.click(sideFrame(d).getByRole('button', {name: /^Run/}), {after: 100});
  await sideFrame(d).waitForFunction(() => window.consoleRuns === 1);
  const sql = await sideFrame(d).evaluate(() => window.consoleLast);
  must(JSON.stringify(sql.rows.map((r) => [r.customer, Number(r.qty), r.product])) === JSON.stringify([['Ada Park', 1, 'Trail tent'], ['Ada Park', 2, 'Headlamp']]),
    `SQL has the same two items (${JSON.stringify(sql.rows)})`);
  await light(['"Ada Park"', '"quantity": 1', '"Trail tent"', '"quantity": 2', '"Headlamp"']);
  await lightCells(sideFrame(d), 'td:nth-child(n+2)'); // customer, qty, product
  await d.hideCursor();
  await n7;

  // --- 5. Four tables, four queries -----------------------------------------------------------
  // SQL Server's own statistics for the same request, on five orders and then five thousand.
  const TABLES = ['customers', 'order_items', 'orders', 'products'];
  const {measured} = await measuring;
  for (const m of measured) {
    must(m.batches === 1 && m.times.every((t) => t === 1), `${m.title}: one batch, run once (${JSON.stringify(m)})`);
    must(JSON.stringify([...m.tables].sort()) === JSON.stringify(TABLES), `${m.title}: one query per table (${JSON.stringify(m.tables)})`);
  }
  must(measured[0].rows.orders === 5 && measured[1].rows.orders === 5000, `5 orders, then 5,000 (${JSON.stringify(measured)})`);
  await cut(async () => {
    await unsplit(d);
    await showMain(d, at('/queries'), () => typeof window.runs === 'function', {cover: false});
  });
  const n8 = d.say('n8', {wait: false});
  await d.sleep(QUERIES.few);
  await cf().evaluate(() => window.runs(0));
  await d.sleep(QUERIES.many - QUERIES.few);
  await cf().evaluate(() => window.runs(1));
  await n8;

  // --- 6. A new column ------------------------------------------------------------------------
  await cut(async () => {
    await showMain(d, at('/sql'), hasConsole, {cover: false});
    await cf().evaluate((c) => window.consoleSet(c), {title: 'SQL Server', endpoint: 'Shop · the columns of orders', action: 'sql-alter',
      request: 'ALTER TABLE orders ADD gift_note NVARCHAR(200) NULL'});
  });
  const n9 = d.say('n9', {wait: false});
  await d.sleep(1300);
  await d.click(cf().getByRole('button', {name: /^Run/}), {after: 100});
  await cf().waitForFunction(() => window.consoleRuns === 1);
  must((await cf().evaluate(() => window.consoleLast)).rows.some((r) => r.COLUMN_NAME === 'gift_note'), 'orders has a gift_note column');
  await lightCells(cf(), 'tr:last-child td'); // the new column is the last
  await d.hideCursor();
  await d.frame([onPage(d, {x: 0, y: 0, width: 800, height: 450})], {pad: 0, ms: 700});
  await n9;

  await cut(() => openGraphiql(true));
  const n10 = d.say('n10', {wait: false});
  await onQuery(500);
  await typeQuery(READ_NOTE, 900);
  await d.click(cf().locator('.graphiql-execute-button'), {after: 100});
  await cf().waitForFunction((sel) => document.querySelector(sel).CodeMirror.getValue().includes('Cannot query field'), RESULT, {timeout: 20000});
  await d.hideCursor();
  await light("Cannot query field 'gift_note'", '248,81,73');
  await onAnswer();
  // The app restarts while the voice explains the refusal: a slow start leaves no dead air.
  const restarted = stage.act('restart');
  await d.sleep(2200);
  await cut(async () => {
    await showMain(d, at('/terminal'), hasTerm, {cover: false});
    await term([{t: 'cmd', s: 'dotnet run --urls http://127.0.0.1:5000'}, {t: 'ok', s: up.listening}]);
  });
  await d.sleep(500);
  const stopped = [{t: 'cmd', s: 'dotnet run --urls http://127.0.0.1:5000'}, {t: 'ok', s: up.listening}, {t: 'out', s: '^C'}];
  await term(stopped);
  await d.sleep(500);
  await term([...stopped, {t: 'cmd', s: 'dotnet run --urls http://127.0.0.1:5000'}]);
  const back = await restarted;
  await term([...stopped, {t: 'cmd', s: 'dotnet run --urls http://127.0.0.1:5000'}, {t: 'ok', s: back.listening}]);
  await n10;
  await d.sleep(300);

  await cut(() => openGraphiql(true));
  const n11 = d.say('n11', {wait: false});
  await onQuery(500);
  await typeQuery(READ_NOTE, 700);
  must((await execute('"gift_note"')).orders.data[0].gift_note === null, 'the new field answers, empty so far');
  await d.hideCursor();
  await light('"gift_note": null');
  await onAnswer(600);
  await n11;
  await d.sleep(300);

  const n12 = d.say('n12', {wait: false});
  await onQuery(500);
  await typeQuery(WRITE_NOTE, 1200);
  must((await execute('"orders": 1')).orders === 1, 'the note is written to order 1');
  await d.hideCursor();
  await onAnswer(400);
  await d.sleep(900);
  await onQuery(400);
  await typeQuery(READ_NOTE, 500);
  const noted = (await execute(NOTE)).orders.data[0];
  must(noted.id === 1 && noted.gift_note === NOTE, `order 1 reads back its note (${JSON.stringify(noted)})`);
  await d.hideCursor();
  await light(`"gift_note": "${NOTE}"`);
  await onAnswer(600);
  await n12;
  await d.hold('payoff: the new column answers', 1200);
  d.mark('tagline');
}

async function waitSide(d, ready) {
  for (let i = 0; i < 200; i++) {
    const f = sideFrame(d);
    if (f && await f.evaluate(ready).catch(() => false)) return f;
    await d.sleep(100);
  }
  throw new Error('take: the side frame never loaded');
}
