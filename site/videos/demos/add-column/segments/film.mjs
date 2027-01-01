// add-column: one continuous take on the stage's frame page. A column is added
// to a live API: the request that asks for it is refused, the schema is
// reloaded, and the same request answers, in the same process. The take stops
// when a claim does not hold.
//
//   1. The driver's delivery list, without a phone.
//   2. Left the database, right the API: ALTER TABLE, and the refusal.
//   3. Left the terminal: POST /_schema-reload; right the same request answers.
//   4. A mutation writes a phone, a filter finds it.
//   5. A misspelled rename breaks a rule: the reload fails, the API stays.
//   6. The delivery list with the number.
import {showMain, sideFrame, split, unsplit} from '../../../stage/take.mjs';
import {spoken} from '../../../stage/spoken.mjs';
import {COMMANDS} from '../commands.mjs';

const TABLE = 'SELECT id, name, email\nFROM customers;';
const ALTER = 'ALTER TABLE customers\n  ADD phone NVARCHAR(30) NULL;';
const RENAME = "EXEC sp_rename\n  'customers.email', 'emial', 'COLUMN';";
const BACK = "EXEC sp_rename\n  'customers.emial', 'email', 'COLUMN';";
const LIST = '{\n  customers(sort: [id_asc]) {\n    data { id name email }\n  }\n}';
const PHONE = '{\n  customers(sort: [id_asc]) {\n    data { id name phone }\n  }\n}';
const WRITE = 'mutation {\n  customers(update: {\n    id: 1, phone: "555-0101"\n  })\n}';
const FILTER = '{\n  customers(\n    filter: {phone: {_null: false}}\n  ) {\n    data { name phone }\n  }\n}';

export default async function run(d) {
  const {stage, line, cut, must} = spoken(d, import.meta.url);
  const db = () => d.cf(), api = () => sideFrame(d);
  const isConsole = () => typeof window.consoleSet === 'function';
  const set = (f, title, endpoint, action, request, more = {}) => f.evaluate((c) => window.consoleSet(c), {title, endpoint, action, request, ...more});
  const press = async (f) => {
    const before = await f.evaluate(() => window.consoleRuns);
    await d.click(f.getByRole('button', {name: /^Run/}), {after: 100});
    await f.waitForFunction((n) => window.consoleRuns === n + 1, before);
    await d.hideCursor();
    return f.evaluate(() => window.consoleLast);
  };
  const sql = (request, action = 'sql-alter') => set(db(), 'SQL Server', 'shop', action, request);
  const gql = (request, more = {rows: {path: 'data.customers.data'}}) => set(api(), 'GraphQL', '/graphql', 'graphql-admin', request, more);
  const customers = (a) => { must(!a.errors, `an answer, not ${JSON.stringify(a).slice(0, 300)}`); return a.data.customers.data; };
  const left = (path, ready) => showMain(d, `${stage.base}${path}`, ready);
  const terminal = async () => {
    await left('/terminal', () => typeof window.termSet === 'function');
    await db().evaluate(() => Object.assign(document.getElementById('m').style, {padding: '24px', fontSize: "19px"}));
  };
  const lines = [];
  const term = async (l) => { lines.push(l); await db().evaluate((x) => window.termSet(x), lines); };
  const command = async (name, hot = []) => {
    await term({t: 'cmd', s: COMMANDS[name]});
    const r = await stage.act('shell', {cmd: COMMANDS[name]});
    await d.sleep(350);
    lines.at(-1).dim = true;
    await term({t: 'out', s: r.out.replaceAll(',"', ',\u200b"'), hot}); // a long answer wraps between its fields
    return r.out;
  };
  const deliveries = async (phone) => {
    await showMain(d, `${stage.base}/deliveries`, () => typeof window.load === 'function', {cover: false});
    await d.cf().evaluate((p) => window.load(p), phone);
    const a = await d.cf().evaluate(() => window.last);
    must(!a.errors && a.data.orders.data.length === 3, `the delivery list answers (${JSON.stringify(a).slice(0, 300)})`);
    return a.data.orders.data.map((o) => o.customers);
  };

  // --- 1. The driver's list ---------------------------------------------------------------------
  const started = await stage.act('process');
  must((await deliveries(false)).every((c) => !('phone' in c)), 'a list without phones');
  await d.stage();
  await d.hideCursor();
  const opening = d.push({x: 0, y: 0, width: 1920, height: 1080}, {from: {x: 760, y: 0, width: 1160, height: 652}, ms: 4200, scale: 1});
  await d.sleep(450);
  d.mark('open');
  const n1 = line('n1');
  await opening;
  await n1.done;

  // --- 2. The database and the API, side by side --------------------------------------------------
  await cut(async () => {
    await showMain(d, `${stage.base}/sql`, isConsole, {cover: false});
    await split(d, `${stage.base}/console`, 0.5);
    for (let i = 0; !(api() && await api().evaluate(isConsole).catch(() => false)); i++) { must(i < 60, 'the API pane loads'); await d.sleep(200); }
    await sql(TABLE, 'sql-rows');
    await db().getByRole('button', {name: /^Run/}).evaluate((b) => b.click()); // before the cut, under the recording's cover
    await db().waitForFunction(() => window.consoleRuns === 1);
    await gql(LIST);
  });
  const n2 = line('n2');
  await n2.at('query');
  const first = customers(await press(api()));
  must(first.map((c) => c.name).join() === 'Ada Park,Ben Ortiz,Chloe Webb' && !('phone' in first[0]), 'three customers without a phone');
  await n2.done;

  await sql(ALTER);
  const n3 = line('n3');
  await d.sleep(500);
  const columns = await press(db());
  must(columns.rows.at(-1).COLUMN_NAME === 'phone', `phone is the last column (${JSON.stringify(columns.rows)})`);
  await n3.done;

  await gql(PHONE);
  const n4 = line('n4');
  await d.sleep(300);
  const refused = await press(api());
  must(refused.errors?.[0].message === "Cannot query field 'phone' on type 'customers'.", `phone is refused (${JSON.stringify(refused)})`);
  await n4.done;

  // --- 3. The reload ------------------------------------------------------------------------------
  await terminal();
  const before = await command('process', [String(started.pid)]);
  must(before.includes(String(started.pid)), `the process before the reload (${before})`);
  const n5 = line('n5');
  await n5.at('reload');
  const reloaded = await command('reload', ['"status":"reloaded"', '"changed":true', 'HTTP 200']);
  must(/"status":"reloaded"/.test(reloaded) && /"changed":true/.test(reloaded) && /HTTP 200/.test(reloaded), `reloaded (${reloaded})`);
  await n5.at('same process');
  const ps = await command('process', [String(started.pid)]);
  must(ps.includes(String(started.pid)) && (await stage.act('process')).pid === started.pid, `the same process, still running (${ps})`);
  await n5.done;

  const n6 = line('n6');
  const there = customers(await press(api()));
  must(there.length === 3 && there.every((c) => c.phone === null), 'phone answers, empty for all three');
  await n6.done;

  // --- 4. Write it, find it ---------------------------------------------------------------------------
  await gql(WRITE, {});
  const n7 = line('n7');
  await d.sleep(500);
  const wrote = await press(api());
  must(!wrote.errors, `the mutation is accepted (${JSON.stringify(wrote)})`);
  await n7.done;
  await gql(FILTER);
  const n8 = line('n8');
  await d.sleep(500);
  const found = customers(await press(api()));
  must(found.length === 1 && found[0].name === 'Ada Park' && found[0].phone === '555-0101', `only Ada (${JSON.stringify(found)})`);
  await n8.done;

  // --- 5. A migration that breaks a rule ----------------------------------------------------------------
  await left('/sql', isConsole);
  await sql(RENAME);
  const n9 = line('n9');
  await d.sleep(400);
  const broken = await press(db());
  must(broken.rows.some((r) => r.COLUMN_NAME === 'emial'), 'the rename ran');
  await n9.at('a rule', 1100);
  lines.length = 0;
  await terminal();
  const rule = await command('rule', ['search: email']);
  must(/customers \{ search: email \}/.test(rule), `the rule names email (${rule})`);
  await n9.at('reload');
  const failed = await command('reload', ['"status":"failed"', 'the previous schema is still being served', 'HTTP 503']);
  must(/"status":"failed"/.test(failed) && /HTTP 503/.test(failed), `the reload fails (${failed})`);
  await n9.at('the API');
  must(customers(await press(api()))[0].phone === '555-0101', 'the API still answers');
  await n9.done;

  // --- 6. The name put right, and the list ------------------------------------------------------------------
  await left('/sql', isConsole);
  await sql(BACK);
  const n10 = line('n10');
  await d.sleep(300);
  const right = await press(db());
  must(right.rows.some((r) => r.COLUMN_NAME === 'email'), 'the name is right again');
  await n10.at('reload', 900);
  lines.length = 0;
  await terminal();
  const again = await command('reload', ['"status":"reloaded"', 'HTTP 200']);
  must(/"status":"reloaded"/.test(again) && /HTTP 200/.test(again), `with the name put right, the reload goes through (${again})`);
  await n10.done;
  let list;
  await cut(async () => { await unsplit(d); list = await deliveries(true); });
  must(list[0].name === 'Ada Park' && list[0].phone === '555-0101', 'the list shows the number');
  must((await stage.act('process')).pid === started.pid, 'never restarted');
  await line('n11').done;
  await d.hold('payoff: the number on the list', 900);
  d.mark('tagline');
}
