// Chapter 3: the Performance and SQL panes.
//   H-01  the index advisor's covering set counted one statement twice
//   H-02  a live lock wait never appeared under Waits
//   H-23  no way to end a blocking session
//   H-53  a table made in the SQL pane stayed out of the editor until a reconnect
import {open, must} from './lib.mjs';

const WORKLOAD = "SELECT Payload FROM dbo.EventLog WHERE Severity = 3 AND LoggedAt > DATEADD(day, -1, SYSUTCDATETIME()) AND Payload LIKE N'xx%'";
const num = (s) => Number(String(s).replace(/[^\d]/g, ''));

export default async function run(d) {
  const t = await open(d);
  const {S} = t;
  await t.act('unblock');
  await t.sql('sqlserver', "IF OBJECT_ID(N'dbo.Supplier') IS NOT NULL DROP TABLE dbo.Supplier;");
  // The advisor reads the plan cache: the statement it is asked about runs six times first.
  await t.act('workload', {engine: 'sqlserver', sql: WORKLOAD, times: 6});

  await t.board(['H-01', 'H-02', 'H-23', 'H-53'], {cover: false});
  await d.say('c3');

  // --- H-01: the covering set (wipe) -----------------------------------------------------
  // Only the EventLog rows: the earlier chapters' grid reads leave other
  // statements (dbo.Note) in the plan cache, and the advisor lists them too.
  const table = () => S().locator('table', {has: S().getByRole('columnheader', {name: 'Reads saved'})});
  const suggestions = () => table().locator('tbody tr', {hasText: 'dbo.EventLog'});
  // A row reads "... <size> <reads saved> <...>": the number after the size.
  const readsSaved = (row) => num((row.match(/(?:\d|\.)\s*(?:KB|MB|GB|KiB|MiB|GiB|B)\s+([\d,]+)/) || [])[1] || '');
  const advisor = async (build) => {
    await d.page.evaluate(() => window.__stage.solo());
    await t.load(t.url(build, 'sqlserver', '/'), 'nav a');
    await t.press(S().getByRole('button', {name: 'Performance', exact: true}));
    await t.press(S().getByRole('tab', {name: 'Advisor'}));
    await t.press(S().getByRole('radio', {name: 'Covering set'}));
    await S().getByRole('button', {name: 'Analyze'}).waitFor({timeout: 15000});
    await d.stage();
  };
  const analyze = async () => {
    await d.click(S().getByRole('button', {name: 'Analyze'}), {after: 300});
    await table().locator('tbody tr').first().waitFor({timeout: 30000});
    await d.sleep(800);
    return (await suggestions().allInnerTexts()).map((r) => r.replace(/\s+/g, ' '));
  };
  const fmt = (n) => n.toLocaleString('en-US');
  await t.cut(() => advisor('before'), {build: 'before'});
  const h01a = d.say('h01a', {wait: false});
  await t.finding('H-01 · P1', 'The index advisor double-counts its savings');
  const rowsBefore = await analyze();
  must(rowsBefore.length === 2, `before: two EventLog indexes for one statement (${rowsBefore.join(' / ')})`);
  const each = rowsBefore.map(readsSaved);
  must(each[0] > 0 && each[0] === each[1], `before: the same saving twice (${each.join(', ')})`);
  await d.frame([suggestions().first(), suggestions().last()], {pad: 40, ms: 700, max: 1.4});
  await d.label(suggestions().first(), `${fmt(each[0])} reads saved`, {tone: 'bad'});
  await d.label(suggestions().last(), `the same ${fmt(each[1])}, again`, {tone: 'bad'});
  await h01a;
  await d.clearLabels();
  await d.unfocus({ms: 300});
  const shot01 = await d.snapshot();
  const h01b = d.say('h01b', {wait: false});
  await t.cut(() => advisor('after'), {build: 'after'});
  const rowsAfter = await analyze();
  must(rowsAfter.length === 1, `after: one EventLog index (${rowsAfter.join(' / ')})`);
  const once = readsSaved(rowsAfter[0]);
  must(Math.abs(once - each[0]) <= each[0] * 0.01, `after: the saving counted once (${each[0]} → ${once})`);
  await d.unfocus({ms: 0});
  await d.wipe(shot01, {labels: [`BEFORE · 2 indexes · ${fmt(each[0])} × 2`, `AFTER · 1 index · ${fmt(once)}`], ms: 1800});
  await d.uncompare();
  await t.cause('H-01', 'Cause: one statement counted twice', 'its own access pattern, and SQL Server\'s missing-index entry for it');
  await h01b;

  // --- H-02: Waits during a live block, and End session (H-23) -----------------------------
  const h02a0 = d.say('h02a0', {wait: false}); // runs while the block is set up
  await t.act('block', {holdSec: 150});
  // sqlcmd shows the lock wait itself, so the viewer knows what Waits should list.
  let lock = [];
  for (let i = 0; i < 50 && !lock.length; i++) {
    lock = await t.rows('sqlserver', "SELECT session_id, blocking_session_id, wait_type FROM sys.dm_exec_requests WHERE blocking_session_id <> 0 AND database_id = DB_ID('BugHunt')");
    if (!lock.length) await d.sleep(200);
  }
  must(lock.length === 1 && /^LCK_M/.test(lock[0].wait_type), `the block is live (${JSON.stringify(lock)})`);
  await d.unpill(); // the console reads the server, not a build
  const pl = await t.proof('sqlserver', "SELECT session_id, blocking_session_id, wait_type\n  FROM sys.dm_exec_requests\n WHERE blocking_session_id <> 0\n   AND database_id = DB_ID('BugHunt')", {column: 'wait_type', label: 'waiting now'}, {frac: 0.5});
  must(/^LCK_M/.test(pl.rows?.[0]?.wait_type || ''), `sqlcmd: a session waits on a lock (${JSON.stringify(pl.rows)})`);
  await d.frame([d.cf().locator('#req'), d.cf().getByTestId('hero')], {pad: 30, ms: 600, max: 1.4});
  const waitsTile = () => S().getByRole('heading', {name: 'Waits', exact: true}).locator('xpath=..');
  // The Monitor lists every blocking chain on the server, and the SQL Server
  // container is shared with other checkouts' tests: this take's chain is the
  // one whose waiter is in BugHunt. Any other chain is logged with its owner;
  // one inside BugHunt that is not this take's sqlcmd pair fails the take.
  const report = async (when) => {
    const {chains} = await t.act('lock-report');
    console.log(`[h02] lock-report ${when}: ${JSON.stringify(chains)}`);
    return chains;
  };
  const chains = await report('after block');
  const ours = chains.filter((c) => c.waiter_db === t.st.dbs.sqlserver);
  must(ours.length === 1 && /^SQLCMD/i.test(ours[0].head_program || ''), `one BugHunt chain, headed by this take's sqlcmd (${JSON.stringify(ours)})`);
  const ourHead = ours[0].head;
  const headBlocker = () => S().getByText(new RegExp(`^Head blocker session ${ourHead}\\b`));
  const monitor = async (build) => {
    await d.page.evaluate(() => window.__stage.solo());
    await t.load(t.url(build, 'sqlserver', '/'), 'nav a');
    await t.press(S().getByRole('button', {name: 'Performance', exact: true}));
    await t.press(S().getByRole('tab', {name: 'Monitor'}));
    await headBlocker().waitFor({timeout: 30000});
    await S().getByRole('heading', {name: 'Waits', exact: true}).scrollIntoViewIfNeeded();
    await d.stage();
  };
  // The old Waits tile needs a few samples to settle: they run under the
  // still, while the lead-in line plays.
  let h02a1;
  await t.cut(async () => {
    await monitor('before');
    await h02a0;
    h02a1 = d.say('h02a1', {wait: false});
    await S().getByText('Nothing is waiting.').waitFor({timeout: 20000});
    // Hold that sample: the tile's next refresh can list an unrelated wait
    // (WRITELOG), and the label below must keep describing what is on screen.
    await t.press(S().getByRole('button', {name: 'Pause', exact: true}));
    await S().getByRole('button', {name: 'Resume', exact: true}).waitFor({timeout: 5000});
    await d.sleep(300);
  }, {build: 'before'});
  await h02a1;
  const h02a = d.say('h02a', {wait: false});
  await t.finding('H-02', 'A live lock wait never appears under Waits');
  await d.frame([headBlocker(), waitsTile()], {pad: 30, ms: 700, max: 1.8});
  const lck = S().getByText(/LCK_M_X/).first();
  const tileBefore = await waitsTile().innerText();
  must(/Nothing is waiting\./.test(tileBefore) && !/LCK_M/.test(tileBefore), `before: Waits says nothing is waiting (${tileBefore.replace(/\s+/g, ' ')})`);
  await d.label(lck, 'waiting on a lock', {tone: 'warn'});
  await d.label(waitsTile(), '"Nothing is waiting."', {tone: 'bad'});
  await h02a;
  await d.sleep(600);
  await d.clearLabels();
  await d.unfocus({ms: 300});

  await t.cut(() => monitor('after'), {build: 'after'});
  await report('after build on screen');
  const h02b = d.say('h02b', {wait: false});
  await d.frame([headBlocker(), waitsTile()], {pad: 30, ms: 700, max: 1.8});
  const waitingNow = S().getByText(/LCK_M_X · \d+ waiting now/);
  await waitingNow.waitFor({timeout: 15000});
  await d.label(waitingNow, 'the wait in progress', {tone: 'good'});
  await h02b;
  await d.clearLabels();
  const h02c = d.say('h02c', {wait: false});
  const head = Number((await headBlocker().innerText()).match(/(\d+)/)[1]);
  await d.click(S().getByRole('button', {name: /^End session/}).first(), {after: 400});
  const confirm = S().getByRole('dialog', {name: `End session ${head}?`});
  await confirm.waitFor({timeout: 10000});
  await d.frame([confirm], {pad: 20, ms: 500, max: 1.3});
  await d.sleep(600);
  await d.click(confirm.getByRole('button', {name: `End session ${head}`}), {after: 600});
  await confirm.waitFor({state: 'detached', timeout: 15000});
  await d.unfocus({ms: 300});
  let blocked = '1';
  for (let i = 0; i < 50 && blocked !== '0'; i++) {
    [{n: blocked}] = await t.rows('sqlserver', "SELECT COUNT(*) AS n FROM sys.dm_exec_requests WHERE blocking_session_id <> 0 AND database_id = DB_ID('BugHunt')");
    if (blocked !== '0') await d.sleep(200);
  }
  must(blocked === '0', 'after: nothing is blocked once the head blocker is ended');
  await headBlocker().waitFor({state: 'detached', timeout: 15000});
  // The chain tile reads clear (or goes away) once the head blocker is ended.
  const chainHead = S().getByRole('heading', {name: /^Blocking/});
  const chain = (await chainHead.count()) ? chainHead : S().getByRole('heading', {name: 'Waits', exact: true});
  await d.frame([chain], {pad: 80, ms: 600, max: 1.4});
  await d.label(chain, `session ${head} ended · sqlcmd: 0 blocked`, {tone: 'good'});
  await t.cause(['H-02', 'H-23'], 'Cause: only finished waits were counted', 'and the monitor had no way to end a session');
  await h02c;
  await d.clearLabels();
  await d.unfocus({ms: 300});
  await t.act('unblock');

  // --- H-53: Reload schema ---------------------------------------------------------------------
  const ddl = 'CREATE TABLE dbo.Supplier (SupplierId INT PRIMARY KEY, Name NVARCHAR(80) NOT NULL);';
  const sqlPane = async (build) => {
    await d.page.evaluate(() => window.__stage.solo());
    await t.load(t.url(build, 'sqlserver', '/'), 'nav a');
    await t.press(S().getByRole('button', {name: 'SQL', exact: true}));
    await S().locator('[data-pane="sql"] .cm-content').waitFor({timeout: 15000});
    await d.stage();
  };
  // The second time, the same statement is pasted: the viewer has seen it typed.
  const create = async ({paste = false} = {}) => {
    await d.click(S().locator('[data-pane="sql"] .cm-content'), {after: 100});
    if (paste) await d.page.keyboard.insertText(ddl);
    else await d.page.keyboard.type(ddl, {delay: 14});
    await d.sleep(paste ? 400 : 0);
    await d.click(S().getByRole('button', {name: /^Run/}), {after: 800});
    const [{n}] = await t.rows('sqlserver', "SELECT COUNT(*) AS n FROM sys.tables WHERE name = N'Supplier'");
    must(n === '1', 'the SQL pane created dbo.Supplier');
  };
  const findSupplier = async () => {
    await d.click(S().getByRole('button', {name: 'Data', exact: true}), {after: 600});
    await d.type(S().getByRole('searchbox', {name: 'Search tables'}), 'supplier');
    await d.sleep(600);
  };
  await t.cut(() => sqlPane('before'), {build: 'before'});
  const h53a = d.say('h53a', {wait: false});
  await t.finding('H-53', 'A table made in the SQL pane stays out of the sidebar until a reconnect');
  await d.sleep(1800);
  await d.unbadge(); // clear of the editor before typing
  await create();
  await h53a;
  const h53b = d.say('h53b', {wait: false});
  await findSupplier();
  const none = S().getByText(/No tables match/);
  await none.waitFor({timeout: 10000});
  await d.frame([S().getByRole('searchbox', {name: 'Search tables'}), none], {pad: 50, ms: 500, max: 1.5});
  await d.label(none, 'dbo.Supplier exists, but not here', {tone: 'bad'});
  await h53b;
  await d.sleep(400);
  await d.clearLabels();
  await d.unfocus({ms: 0});
  await t.sql('sqlserver', 'DROP TABLE dbo.Supplier;');
  await t.cut(() => sqlPane('after'), {build: 'after'});
  const h53c = d.say('h53c', {wait: false});
  await create({paste: true});
  const reload = S().getByRole('button', {name: 'Reload schema'}).last();
  await d.frame([reload, S().getByText(/The schema changed/)], {pad: 40, ms: 500, max: 1.5});
  await d.sleep(500);
  await d.click(reload, {after: 1500});
  await d.unfocus({ms: 200});
  await h53c;
  const h53d = d.say('h53d', {wait: false});
  await findSupplier();
  const found = S().getByRole('link', {name: /^Supplier/});
  await found.waitFor({timeout: 10000});
  await d.frame([S().getByRole('searchbox', {name: 'Search tables'}), found], {pad: 50, ms: 500, max: 1.5});
  await d.label(found, 'there, after Reload schema', {tone: 'good'});
  await t.cause('H-53', 'Cause: the schema was read once', 'per connection, never again after DDL');
  await h53d;
  await d.clearLabels();
  await d.unfocus({ms: 300});
  await t.sql('sqlserver', 'DROP TABLE dbo.Supplier;');
  await d.unpill();
  d.mark('end');
}
