// provider-connect: one continuous take on the stage's frame page.
//
//   1. The shop's integrations page: nothing connected, and the work a connect flow usually is.
//   2. BifrostQL's settings for QuickBooks; the client secret's place in the environment.
//   3. Who may connect: Sam, a clerk, is refused; beside the refusal, SQL counts no row.
//   4. Dana connects QuickBooks through its local stand-in, with what the servers answered beside it.
//   5. The metadata line on both token columns; what SQL shows; what GraphQL refuses.
//   6. Slack, the same way.
//   7. Dana disconnects QuickBooks (revoked, both tokens cleared) and connects it again: the same row.
//   8. The app with both connected, under the last line; the end card comes in over its last words.
//
// No camera moves: every page keeps its full width, and what the voice names is outlined or lit.
// The app, both stand-ins, every request, row and answer are live; the take
// stops when one is not what the narration claims.
import {showMain, sideFrame, split, stageClient, unsplit} from '../../../stage/take.mjs';
import {cuesOf} from '../cues.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const WORK = ['redirect', 'state check', 'code exchange', 'token storage'];
const REFUSED = "You don't have permission to connect this for the account.";
const COUNT = 'SELECT count(*)\nFROM integration_connections;';
const SEALED = 'SELECT provider,\n  left(access_token, 12) AS access_token,\n  left(refresh_token, 12) AS refresh_token\nFROM integration_connections;';
const NO_FIELD = (f) => `Cannot query field '${f}' on type 'integration_connections'.`;
const BOTTOM = 653; // the picture ends here; the captions stand below

export default async function run(d) {
  const stage = stageClient(d);
  const {app, servers, rule} = await stage.state();
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.hideCursor();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  // Every word on the page is inside the picture (the top 653 px; the
  // caption band covers the rest), large enough to read and under no box. Checked in the rehearsal only:
  // the recording lays out the same pages, and its zoom changes the numbers a page measures itself by.
  const fits = async (frame) => {
    if ((d.uiZoom ?? 1) !== 1) return;
    const bad = await frame.evaluate((bottom) => {
      const out = [], texts = [], walk = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT), r = document.createRange();
      for (let n = walk.nextNode(); n; n = walk.nextNode()) {
        if (!n.data.trim() || n.parentElement.closest('script,style')) continue;
        r.selectNodeContents(n);
        texts.push([n, [...r.getClientRects()].filter((q) => q.width > 1)]);
        const b = r.getBoundingClientRect(), px = parseFloat(getComputedStyle(n.parentElement).fontSize);
        if (b.width && (b.left < 0 || b.right > window.innerWidth - 6 || b.bottom > bottom || px < 22)) out.push(`${n.data.trim().slice(0, 50)} (${Math.round(b.right)}, ${Math.round(b.bottom)}, ${px} px)`);
      }
      // No box ends below the picture, lies over words that aren't its own or touches another box.
      const name = (e) => e.textContent.trim().slice(0, 40);
      const hit = (p, q) => Math.min(p.right, q.right) - Math.max(p.left, q.left) > 1 && Math.min(p.bottom, q.bottom) - Math.max(p.top, q.top) > 1;
      const boxes = [...document.querySelectorAll('header,section,main form,#note,#rule,.strip,.label,.l em,.e,.ok,#row,#jobs div')].filter((e) => e.textContent.trim() && e.getBoundingClientRect().width);
      for (const e of boxes) {
        const b = e.getBoundingClientRect();
        if (b.bottom > bottom) out.push(`past the edge: ${name(e)}`);
        for (const [n, rects] of texts) if (!e.contains(n) && !(e.matches('section') && n.parentElement.closest('#jobs')) && rects.some((q) => hit(b, q))) out.push(`${name(e)} lies over ${name(n)}`);
        for (const o of boxes) if (o !== e && !o.contains(e) && !e.contains(o) && !e.matches('#jobs div') && !o.matches('#jobs div') && hit(b, o.getBoundingClientRect())) out.push(`${name(e)} touches ${name(o)}`);
      }
      return [...new Set(out)];
    }, BOTTOM);
    must(!bad.length, `everything fits the picture (${bad.join(' | ')})`);
  };
  const call = async (frame, fn, ...args) => { await frame.evaluate(([f, a]) => window[f](...a), [fn, args]); await fits(frame); };
  const put = (fn, ...args) => call(cf(), fn, ...args);
  const beside = (fn, ...args) => call(sideFrame(d), fn, ...args);
  const show = async (p, fn) => { await showMain(d, `${stage.base}${p}`, `typeof window.${fn} === 'function'`, {cover: false}); await fits(cf()); };
  // From now on `ms` to read by: the answer waits for what is left of it.
  const reading = (ms) => { const until = Date.now() + ms; return () => d.sleep(Math.max(0, until - Date.now())); };
  // A page of the film beside the app.
  const openBeside = async (p, fn) => {
    await split(d, `${stage.base}${p}`, 0.53);
    for (let i = 0; ; i++) {
      const f = sideFrame(d);
      if (f?.url() === `${stage.base}${p}` && await f.evaluate((n) => typeof window[n] === 'function', fn).catch(() => false)) return;
      must(i < 100, `${p} beside the app loaded`);
      await d.sleep(100);
    }
  };
  const beat = (id) => {
    const start = Date.now(), cue = cuesOf(id, d.sayDurs?.[id]);
    return {said: d.say(id, {wait: false}), at: (word, fraction, more = 0) => d.sleep(Math.max(0, cue(word, fraction) + more - (Date.now() - start)))};
  };

  // --- the app, and the person signed in to it -------------------------------------------------------
  const signIn = async (who) => {
    const {url, cookies} = await stage.act('sign-in', {who});
    const context = d.page.context();
    await context.clearCookies();
    await context.addCookies(cookies.map((c) => ({...c, url, httpOnly: true, sameSite: 'Lax'})));
  };
  const openApp = async (who) => {
    // The app is on another origin, so the stage can't reload it: it opens anew after another page.
    if (cf().url().startsWith(app)) await show('/sql', 'query');
    await showMain(d, app, `window.ready === true && document.getElementById('who').textContent.includes('signed in as ${who}')`, {cover: false});
    must((await cf().locator('#who').innerText()).includes(`signed in as ${who}`), `${who} is signed in`);
    await fits(cf());
  };
  // Waits until the picture is a page whose address starts with `url` and whose text says `text`.
  const arrives = async (url, text) => {
    for (let i = 0; ; i++) {
      const f = cf(), seen = await f.evaluate(() => document.body.innerText).catch(() => '');
      if (f.url().startsWith(url) && seen.includes(text)) break;
      must(i < 150, `${new URL(url).pathname} says "${text}" (${f.url().split('?')[0]}: ${seen.slice(0, 300)})`);
      await d.sleep(100);
    }
    await fits(cf());
  };
  const card = (name) => cf().locator(`#${name}`);
  const glow = (on, ...targets) => Promise.all(targets.map((t) => t.evaluate((e, lit) => {
    e.style.transition = 'box-shadow .3s,background .3s';
    e.style.boxShadow = lit ? `0 0 0 ${e.matches('section') ? 5 : 2}px rgba(227,160,30,.8)` : '';
    if (!e.matches('section')) e.style.background = lit ? '#ffe9b0' : '';
  }, on)));
  // The opening and the end: both rows light up and dim again until they are told to stop.
  const pulse = (on, colour = '#ffe2a0') => cf().evaluate(([lit, c]) => document.querySelectorAll('#list section').forEach((e, i) => {
    e.getAnimations().forEach((a) => a.cancel());
    if (lit) e.animate([{background: '#fff', boxShadow: `0 0 0 0 ${c}`}, {background: c, boxShadow: `0 0 0 8px ${c}`}], {duration: 650, delay: -325 * i, direction: 'alternate', iterations: Infinity, easing: 'ease-in-out'});
  }), [on, colour]);
  const standInUrl = (name) => Object.entries(servers).find(([, s]) => s.endsWith(name))[0];
  const approval = async (name) => {
    await arrives(`${standInUrl(name)}/authorize`, `local stand-in for ${name}`);
    must(/Trail Shop asks for access/.test(await cf().locator('main').innerText()), `${name}'s stand-in asks for approval`);
  };
  const row = (provider) => stage.act('row', {provider});
  const sealed = (v) => /^AgEAAA.{6}$/.test(v ?? '');

  // What the servers answered the browser, as the browser saw it; addresses without their query.
  const answers = [];
  d.page.on('response', (r) => {
    const u = new URL(r.url()), who = servers[u.origin];
    if (who && r.request().isNavigationRequest()) answers.push({who, text: `${r.request().method()} ${u.pathname} → ${r.status()}`});
  });
  const answered = (text) => { const a = answers.findLast((e) => e.text === text); must(a, `the browser got ${text} (${answers.map((e) => e.text).join(', ')})`); return a; };
  const provider = async (name, p) => { const a = (await stage.act('provider', {name})).seen.findLast((e) => e.path === p); must(a, `${name}'s stand-in got ${p}`); return a; };
  // The code was swapped once, by the client that has the secret, for the address the code was made for.
  const swapped = async (name) => {
    const t = await provider(name.toLowerCase(), '/token');
    must(t.status === 200 && t.clientOk && t.codeOk, `${name}'s stand-in swaps the code (${JSON.stringify(t)})`);
    return {who: `local stand-in for ${name}`, text: `${t.method} ${t.path} → ${t.status}`, note: 'the code, swapped for tokens'};
  };

  // --- 1. Nothing connected, and the work it usually is ------------------------------------------------
  await signIn('Sam'); // a session of each, for the questions the picture doesn't ask
  await signIn('Dana');
  await openApp('Dana');
  must((await cf().getByText('not connected', {exact: true}).count()) === 2, 'neither provider is connected');
  await d.stage();
  await d.hideCursor();
  await pulse(true);
  await d.sleep(300);
  d.mark('open');
  const n1 = beat('n1');
  await n1.at(/writing/, 0.6); // the rows pulse while both are named: a still picture in the opening fails the pacing check
  await pulse(false);
  await n1.said;
  // Not part of the app: the four jobs, drawn between its two rows and their buttons.
  await cf().evaluate((jobs) => {
    const box = document.createElement('div');
    box.id = 'jobs';
    box.style.cssText = 'position:fixed;left:560px;top:233px;width:400px;display:grid;gap:10px';
    box.innerHTML = jobs.map((j) => `<div style="height:70px;display:flex;align-items:center;justify-content:center;border:4px dashed #b7791f;border-radius:12px;background:#fff4d6;color:#5f3b06;font-weight:800;font-size:31px;opacity:0;transform:scale(.85);transition:.3s">${j}</div>`).join('');
    document.body.append(box);
  }, WORK);
  const job = (i, style) => cf().evaluate(([k, s]) => Object.assign(document.querySelectorAll('#jobs div')[k].style, s), [i, style]);
  const n2 = beat('n2');
  for (const [i, word] of [/redirect/, /state check/, /code exchange/, /token storage/].entries()) {
    await n2.at(word, 0.15 + i * 0.12);
    await job(i, {opacity: 1, transform: 'none'});
  }
  await d.sleep(350);
  await fits(cf());
  d.mark('four-jobs');
  await n2.at(/leaked/, 0.75);
  await job(3, {background: '#b42318', borderColor: '#b42318', color: '#fff', transform: 'scale(1.06)'});
  await d.sleep(350);
  d.mark('leaked');
  await n2.said;

  // --- 2. The settings ------------------------------------------------------------------------------------
  await cut(() => show('/config/quickbooks', 'mark'));
  const n3 = beat('n3');
  await n3.at(/runs/, 0.45);
  await put('mark', 0);
  await put('strip');
  await n3.at(/settings/, 0.68);
  await put('mark', 0, 1, 2);
  await d.sleep(350);
  d.mark('quickbooks-settings');
  await n3.at(/the secret/, 0.75, -500);
  await cut(async () => { await show('/environment', 'mark'); await put('mark', 0); });
  d.mark('environment');
  await n3.at(/environment/, 0.9);
  await put('strip');
  await n3.said;

  // --- 3. Sam is refused ------------------------------------------------------------------------------------
  await cut(() => show('/config/permission', 'mark'));
  const n4 = beat('n4');
  await n4.at(/permission/, 0.2, -700);
  await put('mark', 0);
  await d.sleep(350);
  d.mark('permission');
  await n4.at(/Sam/, 0.5, -500);
  await cut(async () => { await signIn('Sam'); await openApp('Sam'); await openBeside('/sql', 'query'); await beside('query', COUNT); await fits(cf()); });
  must((await cf().locator('#who').innerText()).includes('clerk'), 'Sam is a clerk');
  await d.click(card('quickbooks').getByRole('link', {name: 'Connect'}));
  await arrives(app, REFUSED);
  answered('GET /connect/quickbooks/start → 302');
  await d.sleep(200);
  d.mark('refused');
  await n4.at(/writes no row/, 0.85);
  const none = await stage.act('sql', {sql: COUNT});
  must(same(none.rows, [['0']]), `there is no row (${JSON.stringify(none.rows)})`);
  await beside('result', none);
  await beside('lit', 'count');
  await d.sleep(350);
  must((await cf().locator('#note').innerText()) === REFUSED, 'the refusal stands beside the 0');
  d.mark('no-row');
  await n4.said;

  // --- 4. Dana connects QuickBooks ---------------------------------------------------------------------------
  await cut(async () => { await unsplit(d); await signIn('Dana'); await openApp('Dana'); await glow(true, cf().locator('#who span')); await cf().locator('#who span').evaluate((e) => { e.style.color = '#1f4d3a'; }); });
  const n5 = beat('n5');
  await d.sleep(500);
  d.mark('dana');
  answers.length = 0;
  await n5.at(/clicks/, 0.25, -400);
  await d.click(card('quickbooks').getByRole('link', {name: 'Connect'}));
  await approval('QuickBooks');
  await n5.at(/local stand-in/, 0.45);
  await cf().locator('.label').evaluate((e) => { e.style.outline = '8px solid #23262d'; e.style.outlineOffset = '-8px'; });
  await d.sleep(200);
  d.mark('approval');
  const asked = [answered('GET /connect/quickbooks/start → 302'), answered('GET /authorize → 200')];
  await n5.at(/since/, 0.65);
  await cut(async () => {
    await openBeside('/side', 'log');
    await beside('log', asked);
    await fits(cf());
  });
  d.mark('approval-beside');
  await n5.said;
  const n6 = beat('n6');
  await d.click(cf().getByRole('button', {name: 'Approve'}));
  await arrives(app, 'QuickBooks is connected.');
  await cf().waitForFunction(() => window.ready === true);
  const approved = [...asked, answered('POST /approve → 302')];
  await beside('log', approved);
  await n6.at(/swaps/, 0.25);
  const exchanged = [...approved, await swapped('QuickBooks')];
  await beside('log', exchanged, 3);
  await n6.at(/we're back/, 0.45, -300);
  await beside('log', [...exchanged, answered('GET /connect/quickbooks/callback → 302')], 4);
  await d.sleep(350);
  d.mark('callback');
  await n6.at(/QuickBooks shows/, 0.6, -300);
  const first = await row('quickbooks');
  must(first.status === 'connected' && first.account === '9130357766' && first.name === null && sealed(first.access_token) && sealed(first.refresh_token),
    `QuickBooks is connected, its tokens sealed (${JSON.stringify(first)})`);
  must(await card('quickbooks').locator('.account').innerText() === 'company ID 9130357766', 'the app shows the company ID');
  await cut(async () => { await unsplit(d); await fits(cf()); });
  await glow(true, card('quickbooks'));
  await n6.at(/company/, 0.85);
  await glow(true, card('quickbooks').locator('.account'));
  await d.sleep(350);
  d.mark('connected');
  await n6.said;
  await d.hold('QuickBooks connected', 400);

  // --- 5. The tokens ---------------------------------------------------------------------------------------------
  // Asked while the picture goes on: neither token is a field, for Dana or for Sam.
  const noFields = Promise.all(['Dana', 'Sam'].flatMap((who) => ['access_token', 'refresh_token'].map(async (f) => {
    const a = await stage.act('graphql', {who, query: `{ integration_connections { data { ${f} } } }`});
    must(a.errors?.[0]?.message === NO_FIELD(f) && !a.data, `${f} doesn't exist for ${who} (${JSON.stringify(a)})`);
  })));
  noFields.catch(() => {});
  await cut(() => show('/config/tokens', 'mark'));
  const n7 = beat('n7');
  await n7.at(/names a key/, 0.15);
  await put('mark', 3);
  await d.sleep(350);
  d.mark('key-name');
  await n7.at(/encrypts/, 0.3);
  await put('mark', 0, 2);
  await d.sleep(350);
  d.mark('encrypt');
  const tokens = await stage.act('sql', {sql: SEALED});
  must(tokens.rows.length === 1 && tokens.rows[0][0] === 'quickbooks' && tokens.rows[0].slice(1).every(sealed), `SQL shows sealed text (${JSON.stringify(tokens.rows)})`);
  await n7.at(/so SQL/, 0.5, -200);
  await cut(async () => { await show('/sql', 'query'); await put('query', SEALED); await put('result', tokens); });
  await put('lit', 'access_token', 'refresh_token');
  await d.sleep(350);
  d.mark('sealed');
  await n7.at(/The same line/, 0.72, 250);
  await cut(async () => { await show('/config/tokens', 'mark'); await put('mark', 0, 1); });
  d.mark('hidden');
  await n7.said;
  await noFields;

  await cut(async () => {
    await show('/graphql', 'ask');
    await put('ask', {who: 'Dana', rule, before: '{\n  integration_connections {\n    data {\n      provider\n      status\n      external_account_id\n', after: '    }\n  }\n}'});
  });
  const press = async (n) => {
    await d.click(cf().getByRole('button', {name: 'Run'}));
    await cf().waitForFunction((k) => window.runs === k, n);
    await fits(cf());
    return cf().evaluate(() => window.last);
  };
  const n8 = beat('n8');
  await n8.at(/permission/, 0.1, -100);
  const reads = await press(1);
  must(same(reads.data?.integration_connections.data, [{provider: 'quickbooks', status: 'connected', external_account_id: '9130357766'}]), `Dana reads the connection (${JSON.stringify(reads)})`);
  const answerFor = reading(2700);
  await d.sleep(200);
  d.mark('dana-reads');
  await n8.at(/Add access_token/, 0.48);
  await answerFor();
  await put('add', 'access_token');
  await n8.at(/it isn't/, 0.62, -300);
  const refused = await press(2);
  must(same(refused.errors?.map((e) => e.message), [NO_FIELD('access_token')]), `access_token doesn't exist (${JSON.stringify(refused)})`);
  must(await cf().evaluate(() => /9130357766/.test(document.querySelector('#a .ok').innerText) && !!document.querySelector('#a .e')), 'the answer and the refusal stand side by side');
  await d.sleep(250);
  d.mark('no-such-field');
  await d.hideCursor();
  await n8.said;
  await d.hold('the answer and the refusal', 200);

  // --- 6. Slack ------------------------------------------------------------------------------------------------------
  await cut(async () => { await show('/config/slack', 'mark'); await put('strip'); });
  d.mark('slack-settings');
  await d.sleep(300);
  const slackAt = cuesOf('n9', d.sayDurs?.n9)(/connected/, 0.6), from = Date.now();
  const n9 = beat('n9');
  await n9.at(/settings/, 0.15, 300);
  await cut(() => openApp('Dana'));
  await d.click(card('slack').getByRole('link', {name: 'Connect'}), {ms: 300, after: 50});
  await approval('Slack');
  d.mark('slack-approval');
  await n9.at(/approves/, 0.3, -300);
  await d.click(cf().getByRole('button', {name: 'Approve'}), {ms: 300, after: 50});
  await arrives(app, 'Slack is connected.');
  await glow(true, card('slack'));
  console.log(`  n9: the card says connected at ${Date.now() - from} ms, the voice at about ${slackAt + 150} ms`);
  await swapped('Slack');
  const slack = await row('slack');
  must(slack.status === 'connected' && slack.account === 'T024SHOP' && slack.name === 'Trail Shop' && sealed(slack.access_token), `Slack is connected (${JSON.stringify(slack)})`);
  must(await card('slack').locator('.account').innerText() === 'Trail Shop', 'the app shows the workspace name');
  await n9.at(/workspace name/, 0.75);
  await glow(true, card('slack').locator('.account'));
  await d.sleep(350);
  d.mark('slack-connected');
  await n9.said;

  // --- 7. Disconnect, and connect again -----------------------------------------------------------------------------------
  const fields = ({id, status, access_token, refresh_token}) => ({id, status, access_token, refresh_token});
  await cut(async () => {
    await glow(false, card('slack'), card('slack').locator('.account'));
    await openBeside('/side', 'log');
    await beside('log', []);
    await beside('row', fields(await row('quickbooks')), ['id']);
    await fits(cf());
  });
  const n10 = beat('n10');
  await d.sleep(450);
  d.mark('the-row');
  await d.click(card('quickbooks').getByRole('button', {name: 'Disconnect'}));
  await arrives(app, 'QuickBooks is disconnected.');
  const revoke = await provider('quickbooks', '/revoke');
  must(revoke.status === 200 && revoke.clientOk && revoke.hint === 'refresh_token' && revoke.isRefreshToken, `the stand-in revokes the refresh token (${JSON.stringify(revoke)})`);
  const revoked = [{who: 'local stand-in for QuickBooks', text: `${revoke.method} ${revoke.path} → ${revoke.status}`, note: `token_type_hint=${revoke.hint}`}];
  const cleared = await row('quickbooks');
  must(cleared.id === first.id && cleared.status === 'disconnected' && cleared.access_token === null && cleared.refresh_token === null, `both tokens are cleared (${JSON.stringify(cleared)})`);
  await beside('log', revoked);
  await beside('row', fields(cleared));
  await n10.at(/revoke/, 0.35);
  await beside('log', revoked, 0);
  await d.sleep(350);
  d.mark('revoked');
  await n10.at(/clears/, 0.5);
  await beside('log', revoked);
  await beside('row', fields(cleared), ['status', 'access_token', 'refresh_token']);
  await d.sleep(350);
  d.mark('cleared');
  await n10.at(/reconnects/, 0.7, -500);
  answers.length = 0;
  await d.click(card('quickbooks').getByRole('link', {name: 'Connect'}), {ms: 400});
  await approval('QuickBooks');
  // The revocation is now the earlier step; what stands in full is what the reconnect gets.
  const earlier = [{old: 'before, at disconnect', text: revoked[0].text}];
  await beside('log', earlier);
  await beside('row', fields(await row('quickbooks')));
  await d.click(cf().getByRole('button', {name: 'Approve'}), {ms: 400});
  await arrives(app, 'QuickBooks is connected.');
  const tokens2 = await swapped('QuickBooks');
  const reconnected = [...earlier, {who: tokens2.who, text: tokens2.text}, answered('GET /connect/quickbooks/callback → 302')];
  const again = await row('quickbooks');
  must(again.id === first.id && again.status === 'connected' && sealed(again.access_token) && sealed(again.refresh_token), `the same row is connected again (${JSON.stringify(again)})`);
  await beside('log', reconnected, 1);
  await beside('row', fields(again));
  await n10.at(/same row/, 0.92);
  await beside('row', fields(again), ['id', 'status']);
  await d.sleep(350);
  d.mark('same-row');
  await n10.said;

  const leaks = await stage.act('leaks');
  must(leaks.made >= 9 && !leaks.in.length, `no secret or token is in ${leaks.in.join(', ')} (${leaks.made} made)`);

  // --- 8. The page of the opening again, under the last line -----------------------------------------------------------------
  await cut(async () => { await unsplit(d); await openApp('Dana'); });
  must((await cf().locator('section.connected').count()) === 2, 'both providers are connected');
  const last = Date.now();
  d.say('n11', {wait: false});
  await pulse(true, '#c4f0d2');
  await d.sleep(350);
  d.mark('both-connected');
  // The card comes in about 1.1 s before the line ends: the picture ends 0.7 s before the mark (endAt).
  await d.sleep(Math.max(0, (d.sayDurs?.n11 ?? 4) * 1000 - 400 - (Date.now() - last)));
  d.mark('tagline');
}
