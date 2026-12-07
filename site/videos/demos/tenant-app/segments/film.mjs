// tenant-app: one continuous take on the stage's frame page.
//
//   1. The hook: a report query against Fieldstone's SQL Server database with
//      no tenant clause returns two companies' customers mixed together.
//   2. BifrostQL, defined by 5 s: the host's appsettings.json, where one
//      metadata line puts tenant-filter on every table with a TenantId column
//      and another names the token claim that carries the tenant.
//   3. The same React screen, side by side, as Ana (Oakridge) and as Ben
//      (Bluepine): each sees only their company's jobs; the counts are
//      checked against SQL.
//   4. Ben sends an update for an Oakridge job by its id: 0 rows, and SQL
//      still has the job unchanged.
//   5. Ben inserts a job that names Oakridge's tenant id: the server
//      overwrites it with his, and SQL shows the new row in Bluepine.
//
// Everything on screen is real: the SQL console runs its query on the
// database; the host starts during the take (its ready time is measured); the
// console's Run button sends a real request each time and its SQL strip is a
// real read; the claims are decoded from the tokens the requests carry. The
// take throws when a claim does not hold.
import {stageClient, showMain, split, sideFrame} from '../../../stage/take.mjs';

const APP = 'http://127.0.0.1:5324';
const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export default async function run(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const CONSOLE = `${stage.base}/console`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const mark = (i) => cf().evaluate((k) => window.mark(k), i);
  const runBtn = () => cf().getByRole('button', {name: /^Run/});
  const runs = async (n) => cf().waitForFunction((k) => window.consoleRuns === k, n, {timeout: 15000});
  const consoleSet = (c) => cf().evaluate((x) => window.consoleSet(x), c);
  const [OAK, BLUE] = st.db.tenants;
  const AMBER = '#e3b341', TEAL = '#39c5cf';
  const tint = {column: 'company', colors: {[OAK.name]: AMBER, [BLUE.name]: TEAL}};

  // --- 1. The hook: a query without its tenant clause -----------------------------------
  // The host starts behind the opening (its measured ready time is shown with
  // its settings). Recording starts before this script does, so the first
  // frame moves: the query writes itself in under a push.
  const hostP = stage.act('start-host');
  const hook = "SELECT TOP 7 t.Name AS company, j.Customer AS customer, j.ScheduledOn AS scheduled\nFROM dbo.Job j JOIN dbo.Tenant t ON t.TenantId = j.TenantId\nWHERE j.Status = 'Scheduled'\nORDER BY j.ScheduledOn, j.JobId";
  await cf().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 20000});
  await d.stage();
  await d.hideCursor();
  await cf().evaluate((x) => { window.consoleSet(x); window.consoleReveal(); },
    {title: 'SQL Server · Fieldstone', endpoint: 'Oakridge\'s job report', action: 'sql-rows', request: hook, tint});
  // Run at once (no cursor trip), so the rows land as the question is asked.
  await cf().evaluate(() => document.getElementById('run').click());
  const n1 = d.say('n1', {wait: false});
  await d.frame([cf().locator('#reqText')], {pad: 40, ms: 1200, max: 1.4});
  await runs(1);
  await d.frame([cf().locator('#reqText'), cf().locator('#res table')], {pad: 30, ms: 1000, max: 1.3});
  const mixed = await cf().evaluate(() => window.consoleLast);
  const companies = new Set(mixed.rows.map((r) => r.company));
  must(companies.has(OAK.name) && companies.has(BLUE.name), `the unscoped query mixes both companies (${[...companies].join(', ')})`);
  const leaked = mixed.rows.filter((r) => r.company === BLUE.name);
  must(leaked.length === 2, `the narration says two of the rows are Bluepine's (${leaked.length})`);
  await d.badge(`${leaked.length} of ${mixed.rows.length} rows`, 'belong to another company', {tone: 'bad', mode: 'stamp', at: 'top', holdMs: 1800, sfx: false});
  await d.hideCursor();
  await n1;
  await d.hold('payoff: the other company\'s rows, in colour', 500);

  // --- 2. BifrostQL: the clause as one line on the server --------------------------------
  const host = await hostP;
  must(host.readyMs < 15000, `host ready in ${host.readyMs} ms`);
  await cut(async () => {
    await showMain(d, `${stage.base}/settings`, () => !!document.querySelector('[data-mark="1"]'), {cover: false});
  });
  const n2 = d.say('n2', {wait: false});
  await d.badge('BifrostQL', 'open source · .NET · your database as a GraphQL API', {tone: 'info', mode: 'stamp', at: 'top', holdMs: 2000, sfx: false});
  await d.frame([cf().locator('[data-mark="0"]'), cf().locator('[data-mark="1"]')], {pad: 60, ms: 900, max: 1.5});
  await mark(0); await d.sleep(3400);
  await mark(1);
  await n2;

  // --- 3. One screen, two companies ------------------------------------------------------
  const counts = Object.fromEntries((await sqlRows(stage, 'SELECT TenantId AS t, COUNT(*) AS n FROM dbo.Job GROUP BY TenantId')).map((r) => [r.t, Number(r.n)]));
  await cut(async () => {
    await showMain(d, `${APP}/?as=ana`, () => /jobs$/.test(document.querySelector('[data-testid=row-count]')?.textContent || ''), {cover: false});
    await split(d, `${APP}/?as=ben`, 0.5);
    const side = await waitSide(d, (f) => f.url().includes('as=ben'));
    await d.waitFor(() => /\d+ jobs$/.test(document.querySelector('[data-testid=row-count]')?.textContent || ''), null, {frame: side, timeout: 20000});
  });
  const side = sideFrame(d);
  const shown = async (f) => Number((await f.getByTestId('row-count').innerText()).replace(/\D/g, ''));
  const anaN = await shown(cf()), benN = await shown(side);
  must(anaN === counts[String(OAK.id)] && benN === counts[String(BLUE.id)], `each screen shows its tenant's SQL count (Ana ${anaN} vs ${counts[OAK.id]}, Ben ${benN} vs ${counts[BLUE.id]})`);
  const anaCustomers = await cf().locator('tbody tr').evaluateAll((rs) => rs.map((r) => r.dataset.customer));
  const benCustomers = await side.locator('tbody tr').evaluateAll((rs) => rs.map((r) => r.dataset.customer));
  must(!anaCustomers.some((c) => benCustomers.includes(c)), 'the two screens share no customer');
  const carried = leaked.map((r) => r.customer).find((c) => benCustomers.includes(c));
  must(carried, `a customer leaked in the hook is on Ben's first page (${leaked.map((r) => r.customer).join(', ')})`);
  must(!anaCustomers.includes(carried), `${carried} is not on Ana's screen`);
  const n3 = d.say('n3', {wait: false});
  await d.sleep(2200);
  await side.evaluate((c) => document.querySelectorAll('tbody tr').forEach((r) => r.classList.toggle('carried', r.dataset.customer === c)), carried);
  await n3;
  await d.hold('payoff: one screen, two companies', 400);

  // --- 4. Ben edits an Oakridge job by its id ---------------------------------------------
  const {ana, ben} = await stage.act('claims');
  must(ana.tenant === String(OAK.id) && ben.tenant === String(BLUE.id), `token tenants (${ana.tenant}, ${ben.tenant})`);
  const [{id: oakJob, s: oakStatus}] = await sqlRows(stage, `SELECT TOP 1 JobId AS id, Status AS s FROM dbo.Job WHERE TenantId = ${OAK.id} AND Status = 'Scheduled' ORDER BY ScheduledOn, JobId`);
  const upd = `mutation {\n  job(update: { jobId: ${oakJob}, status: "Cancelled" })  # job ${oakJob} is Oakridge's\n}`;
  const statusCheck = {sql: `SELECT Status FROM dbo.Job WHERE JobId = ${oakJob}`, column: 'Status', label: `SQL Server · Job ${oakJob} (Oakridge)`};
  await cut(async () => {
    await d.page.evaluate(() => window.__stage.unsplit());
    await showMain(d, CONSOLE, () => typeof window.consoleSet === 'function', {cover: false});
    await consoleSet({title: 'GraphQL', endpoint: 'POST localhost:5323/graphql', caller: {name: 'Ben', role: BLUE.name, claims: ben, keys: ['sub', 'name', 'tenant'], key: 'tenant', color: TEAL},
      action: 'graphql-ben', request: upd, hero: {path: 'data.job', label: 'rows changed'}, check: statusCheck});
  });
  const n4 = d.say('n4', {wait: false});
  await d.sleep(1600);
  await d.click(runBtn(), {after: 150});
  await runs(1);
  await d.hideCursor();
  await d.frame([cf().getByTestId('hero'), cf().getByTestId('check')], {pad: 30, ms: 700, max: 1.3});
  const refused = await cf().evaluate(() => window.consoleLast);
  must(Number(refused.data?.job) === 0 && !refused.errors, `the cross-tenant update changes nothing (${JSON.stringify(refused).slice(0, 240)})`);
  console.log('[take] cross-tenant update answered:', JSON.stringify(refused).slice(0, 400));
  const refusedText = '0 rows';
  must(await cf().evaluate(() => window.consoleCheck) === oakStatus, `Job ${oakJob} still ${oakStatus} in SQL`);
  await d.hideCursor();
  await n4;
  await d.hold('payoff: the other tenant\'s row is out of reach', 300);

  // --- 5. Ben's insert, stamped with his tenant -------------------------------------------
  const [{c: benCrew}] = await sqlRows(stage, `SELECT TOP 1 CrewId AS c FROM dbo.Crew WHERE TenantId = ${BLUE.id} ORDER BY CrewId`);
  const ins = `mutation {\n  job(insert: {\n    tenantId: ${OAK.id}  # Oakridge's tenant id. Ben's token says ${ben.tenant}.\n    crewId: ${benCrew}, customer: "Maple St HOA", scheduledOn: "2026-12-14", status: "Scheduled", total: 240\n  })\n}`;
  const newest = {sql: 'SELECT t.Name AS company FROM dbo.Job j JOIN dbo.Tenant t ON t.TenantId = j.TenantId WHERE j.JobId = {{data.job}}', column: 'company', label: 'SQL Server · that job\'s tenant', after: true};
  await d.unfocus({ms: 300});
  await consoleSet({title: 'GraphQL', endpoint: 'POST localhost:5323/graphql', caller: {name: 'Ben', role: BLUE.name, claims: ben, keys: ['sub', 'name', 'tenant'], key: 'tenant', color: TEAL},
    action: 'graphql-ben', request: ins, hero: {path: 'data.job', label: 'new job id', small: true}, check: newest,
    prior: {label: `Ben → Oakridge job ${oakJob}`, value: refusedText}});
  const n5 = d.say('n5', {wait: false});
  await d.sleep(1500);
  await d.click(runBtn(), {after: 150});
  await runs(2);
  const inserted = await cf().evaluate(() => window.consoleLast);
  must(!inserted.errors && inserted.data?.job != null, `Ben's insert goes through (${JSON.stringify(inserted).slice(0, 240)})`);
  must(await cf().evaluate(() => window.consoleCheck) === BLUE.name, `the new job is Bluepine's in SQL`);
  await d.hideCursor();
  await n5;
  await d.hold('payoff: stamped by the server', 1500);
  d.mark('tagline');
}

async function waitSide(d, ok = () => true) {
  for (let i = 0; i < 200; i++) {
    const f = sideFrame(d);
    if (f && ok(f)) return f;
    await d.sleep(100);
  }
  throw new Error('take: side frame never loaded');
}

async function sqlRows(stage, sql) {
  return (await stage.act('sql-rows', {sql})).rows;
}
