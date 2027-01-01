// ldap-directory: one continuous take on the stage's frame page.
//
//   1. Grafana's sign-in page, and the second list it would need.
//   2. SQL Server's staff and teams tables.
//   3. BifrostQL's settings, and the two classes the host's owner writes.
//   4. ldapsearch, signed in as Mia: Leo, the hidden hash, a wrong password.
//   5. The real Grafana beside SQL Server: Mia is Admin, Leo and Priya are Viewers.
//   6. One UPDATE each: Leo becomes Admin, Priya is refused.
//
// ldapsearch, Grafana and every row are live; the take stops when an answer
// is not the one the narration claims.
import {preloadSide, showMain, sideFrame, stageClient} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const LEFT = 0.62; // Grafana's share of the frame
const ZOOM = 1.45; // and its browser zoom there
const OPENING_ZOOM = 1.35; // its sign-in page alone, full frame
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  lists: [[1500, 1], [3000, 2], [6300, 3], [7900, 4], [10000, 5]], people: [[1900, 'mia'], [3400, 'leo'], [4700, 'priya']],
  config: [[2300, 'dbo.staff'], [5100, 'dbo.teams'], [5900, 'ldap-credential: password_hash'], [9200, 'policy-read-deny: password_hash']], store: 3200, hasher: 5200,
  search: {typed: 200, mia: 700, leo: 1700, out: 3000, hits: [[3300, 'Leo Grant'], [4700, 'leo@example.com'], [6200, 'cn=warehouse']], staff: 7600},
  hash: {typed: 200, asked: 600, out: 2100, wrong: 4400}, grafana: [300, 2300, 4900], priya: 1300,
  move: 700, moved: 2000, leave: 1200, session: 2500, refused: 4200,
};

export default async function run(d) {
  const stage = stageClient(d);
  const {grafana, toml} = await stage.state();
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.clearLabels();
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (url, ready) => showMain(d, url, ready, {cover: false});
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  const term = (...lines) => cf().evaluate((ls) => window.termSet(ls), lines);
  const hit = async (...texts) => {
    const missing = await cf().evaluate((ts) => window.hit(...ts), texts);
    must(!missing.length, `the page prints ${missing}`);
  };
  const side = (o) => sideFrame(d).evaluate((x) => window.set(x), o);

  // --- Grafana, on the left ---------------------------------------------------------------------------
  // The iframe carries its own zoom, so a target's place on the film is worked
  // out here: its rectangle in Grafana's own px, times that zoom.
  const inGrafana = async (sel) => {
    await cf().locator(sel).first().waitFor({state: 'visible', timeout: 15000});
    const r = await cf().locator(sel).first().evaluate((e) => { const b = e.getBoundingClientRect(); return [b.x, b.y, b.width, b.height]; });
    const [x, y, width, height] = r.map((v) => v * ZOOM * (d.uiZoom || 1));
    return {x, y, width, height};
  };
  const zoom = (z) => d.page.evaluate((v) => { document.getElementById('main').style.zoom = v; }, z);
  // showMain wants the address to stay as given; Grafana takes redirectTo out of its own.
  const open = async (path, ready, arg) => {
    const before = await cf().evaluate(() => performance.timeOrigin);
    await d.page.evaluate((u) => window.__stage.show(u), `${grafana}${path}`);
    const loaded = async () => await cf().evaluate(() => performance.timeOrigin) !== before && await cf().evaluate(ready, arg);
    for (let i = 0; !(await loaded().catch(() => false)); i++) {
      must(i < 150, `Grafana shows ${path} (${cf().url()})`);
      await d.sleep(100);
    }
    await d.stage();
  };
  const signOut = () => d.page.context().clearCookies();
  const signInPage = async (who) => {
    await signOut();
    await open(`/login?for=${who}&redirectTo=${encodeURIComponent('/profile?kiosk')}`, (w) => location.search.includes(`for=${w}`) && !!document.querySelector('input[name="user"]'), who);
  };
  const signIn = async (user) => {
    const {text} = await stage.act('password', {user});
    await d.type(await inGrafana('input[name="user"]'), user, {ms: 350});
    const field = await inGrafana('input[name="password"]');
    must(await cf().locator('input[name="password"]').getAttribute('type') === 'password', 'the password field shows dots');
    await d.type(field, text, {ms: 350, delay: 16});
    must(await cf().locator('input[name="user"]').inputValue() === user, 'the user name went into its field');
    await d.page.keyboard.press('Enter');
  };
  // The signed-in person's own profile: their name, then their role in the organization.
  const isProfile = (n) => location.pathname === '/profile' && [...document.querySelectorAll('input')].some((i) => i.value === n);
  const profile = (name) => d.waitFor(isProfile, name, {timeout: 15000});
  const signedInAs = async (who, name, cookies) => {
    await signOut();
    await d.page.context().addCookies(cookies);
    await open(`/profile?kiosk&for=${who}`, isProfile, name);
  };
  const role = async (want) => {
    const row = cf().locator('tr', {hasText: 'Main Org.'}).first();
    await row.waitFor({timeout: 15000});
    must(new RegExp(`Main Org\\.\\s*${want}\\b`).test(await row.innerText()), `Grafana's role is ${want} (${await row.innerText()})`);
    await row.evaluate((r) => r.scrollIntoView({block: 'center', behavior: 'smooth'}));
    await d.sleep(700);
    await d.label(await inGrafana('tr:has-text("Main Org.")'), want, {tone: want === 'Admin' ? 'good' : 'info', only: true}); // the role is small print in Grafana
  };

  // --- 1. The sign-in page, and the second list ------------------------------------------------------------
  await cf().waitForFunction(() => !!document.querySelector('input[name="user"]'), null, {timeout: 20000});
  await zoom(OPENING_ZOOM);
  await d.sleep(400);
  await d.stage();
  await d.hideCursor();
  d.push({x: 0, y: 0, width: 1280, height: 720}, {from: await inGrafana('input[name="user"]'), ms: 900, scale: 1}); // open on motion, out to the whole page
  d.mark('open');
  const n1 = beat('n1');
  for (const [ms, n] of CUES.lists) {
    await n1.at(ms - (n === 1 ? 700 : 0));
    if (n === 1) await cut(async () => { await zoom(''); await show(at('/two-lists'), () => typeof window.step === 'function'); });
    await cf().evaluate((s) => window.step(s), n);
    if (n === 1) d.push({x: 0, y: 0, width: 1280, height: 720}, {from: cf().locator('.want'), ms: 3200, scale: 1}); // still moving while the second list arrives
  }
  await d.sleep(500);
  d.mark('see-two-lists');
  await n1.said;

  // --- 2. The tables -----------------------------------------------------------------------------------------
  await cut(() => show(at('/staff'), () => typeof window.lit === 'function'));
  const n2 = beat('n2');
  for (const [ms, who] of CUES.people) { await n2.at(ms); await cf().evaluate((w) => window.lit(w), who); }
  await d.sleep(450);
  d.mark('see-staff');
  await n2.said;

  // --- 3. The settings --------------------------------------------------------------------------------------
  await cut(() => show(at('/config'), () => typeof window.hit === 'function'));
  const n3 = beat('n3');
  for (const [ms, text] of CUES.config) { await n3.at(ms); await hit(text); if (text === 'password_hash') d.mark('see-config'); }
  await n3.said;

  // The two classes, your own code in the host.
  await cut(() => show(at('/store'), () => typeof window.mark === 'function'));
  const n4 = beat('n4');
  await n4.at(CUES.store);
  await cf().evaluate(() => window.mark(0));
  await d.sleep(400);
  d.mark('see-store');
  await n4.at(CUES.hasher);
  await cut(async () => {
    await show(at('/hasher'), () => typeof window.mark === 'function');
    await cf().evaluate(() => document.querySelectorAll('[data-mark]').forEach((l) => l.classList.add('on')));
  });
  d.mark('see-hasher');
  await n4.said;

  // --- 4. ldapsearch -----------------------------------------------------------------------------------------
  const lines = (r) => [{t: 'cmd', s: r.cmd}, {t: 'out', s: `${r.prompt}\n${r.out}`}];
  const found = await stage.act('ldapsearch', {user: 'mia', args: "'(uid=leo)' cn mail memberOf"});
  must(found.status === 0 && /cn: Leo Grant/.test(found.out) && /mail: leo@example\.com/.test(found.out) && /memberOf: cn=warehouse,ou=groups/.test(found.out), `ldapsearch finds Leo (${found.out})`);
  await cut(() => show(at('/terminal'), () => typeof window.termSet === 'function'));
  const n5 = beat('n5');
  await n5.at(CUES.search.typed);
  await term({t: 'cmd', s: found.cmd}, {t: 'out', s: found.prompt});
  await n5.at(CUES.search.mia);
  await hit('uid=mia');
  await n5.at(CUES.search.leo);
  await hit('(uid=leo)');
  await n5.at(CUES.search.out);
  await term(...lines(found));
  for (const [ms, text] of CUES.search.hits) { await n5.at(ms); await hit(text); }
  d.mark('see-search');
  await n5.at(CUES.search.staff);
  await cut(async () => { await show(at('/staff'), () => typeof window.lit === 'function'); await cf().evaluate(() => window.lit('leo')); });
  await n5.said;

  const asked = await stage.act('ldapsearch', {user: 'mia', args: "'(uid=leo)' mail password_hash"});
  must(asked.status === 0 && /^mail: leo@example\.com$/m.test(asked.out) && !/password_hash/i.test(asked.out), `mail comes back and the hash doesn't (${asked.out})`);
  const wrong = await stage.act('ldapsearch', {user: 'mia', args: "'(uid=leo)' cn", wrong: true});
  must(wrong.status === 49 && wrong.out === 'ldap_bind: Invalid credentials (49)', `a wrong password is refused (${wrong.out})`);
  await cut(() => show(at('/terminal'), () => typeof window.termSet === 'function'));
  const n6 = beat('n6');
  await n6.at(CUES.hash.typed);
  await term({t: 'cmd', s: asked.cmd}, {t: 'out', s: asked.prompt});
  await n6.at(CUES.hash.asked);
  await hit('mail password_hash');
  await n6.at(CUES.hash.out);
  await term(...lines(asked));
  await hit('mail password_hash', 'mail: leo@example.com');
  await n6.at(CUES.hash.wrong);
  await term(...lines(asked), ...lines(wrong));
  await hit('Invalid credentials');
  d.mark('see-hash');
  await n6.said;

  // --- 5. Grafana -----------------------------------------------------------------------------------------------
  const mapping = toml.filter((l) => l && !l.startsWith('host') && !l.startsWith('port'));
  const {rows} = await stage.act('side');
  must(JSON.stringify(rows) === JSON.stringify([['mia', 'managers', '1'], ['leo', 'warehouse', '1'], ['priya', 'support', '1']]), `teams (${JSON.stringify(rows)})`);
  await cut(async () => {
    await preloadSide(d, at('/side'), LEFT);
    await d.page.waitForFunction(() => typeof document.getElementById('side').contentWindow.set === 'function');
    await side({rows, title: "Grafana's ldap.toml", lines: toml});
    await zoom(ZOOM);
    await signInPage('mia');
    await d.page.evaluate((f) => window.__stage.split(undefined, f), LEFT);
  });
  const n7 = beat('n7');
  await n7.at(CUES.grafana[0]);
  await side({mark: toml.slice(0, 2)});
  d.mark('see-points-at-bifrost');
  await n7.at(CUES.grafana[1]);
  await side({mark: mapping.slice(0, 2)});
  await n7.at(CUES.grafana[2]);
  await side({mark: mapping.slice(2)});
  await signIn('mia');
  await n7.said;
  await profile('Mia Torres');
  await side({on: 'mia', mark: mapping.slice(0, 2)});
  await role('Admin');
  d.mark('see-mia-admin');
  await d.say('n7b');
  await cut(async () => {
    await signedInAs('leo', 'Leo Grant', (await stage.act('session', {user: 'leo'})).cookies);
    await side({on: 'leo', mark: mapping.slice(2)});
    await role('Viewer');
  });
  d.mark('see-leo-viewer');
  const n7c = beat('n7c');
  await n7c.at(CUES.priya);
  await cut(async () => { await side({}); await signInPage('priya'); });
  await signIn('priya');
  await profile('Priya Shah');
  await side({on: 'priya', mark: mapping.slice(2)});
  await role('Viewer');
  const priyasSession = await d.page.context().cookies(grafana); // the browser Priya stays signed in with
  d.mark('see-priya-viewer');
  await n7c.said;
  await d.hold('payoff: Priya is in', 400);

  // --- 6. One UPDATE each ------------------------------------------------------------------------------------------
  const sqlRan = (r) => ({rows: r.rows, title: 'sqlcmd', lines: [...r.sql.split('\n'), '\u00a0', r.out]});
  await cut(async () => { await side({}); await signInPage('leo-again'); });
  const n8 = beat('n8');
  await n8.at(CUES.move);
  const moved = await stage.act('update', {name: 'move'});
  must(moved.out === '(1 rows affected)' && String(moved.rows[1]) === 'leo,managers,1', `Leo moved (${moved.out} ${moved.rows})`);
  await side({...sqlRan(moved), on: 'leo', tone: 'new'});
  await n8.at(CUES.moved);
  d.mark('see-move');
  await signIn('leo');
  await profile('Leo Grant');
  await role('Admin');
  d.mark('see-leo-admin');
  await n8.said;
  await d.hold('payoff: Leo is an Admin', 500);

  // The browser, still signed in from before.
  const openSession = (when) => signedInAs(when, 'Priya Shah', priyasSession);
  await cut(async () => { await side({}); await openSession('priya-before'); });
  const n9 = beat('n9');
  await n9.at(CUES.leave);
  const left = await stage.act('update', {name: 'leave'});
  must(left.out === '(1 rows affected)' && String(left.rows[2]) === 'priya,support,0', `Priya left (${left.out} ${left.rows})`);
  await side({...sqlRan(left), on: 'priya', tone: 'off'});
  await n9.at(CUES.session);
  await cut(() => openSession('priya-after')); // loaded again, after the update
  await role('Viewer');
  d.mark('see-priya-session');
  await n9.at(CUES.refused);
  await cut(() => signInPage('priya-again'));
  await signIn('priya');
  await cf().getByText('Invalid username or password').first().waitFor({timeout: 15000});
  await d.sleep(300);
  d.mark('see-priya-refused');
  await n9.said;

  await d.hold('payoff: Priya is refused', 2000);

  d.mark('tagline');
}
