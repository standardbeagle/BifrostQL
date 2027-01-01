// invoice-link: one continuous take on the stage's frame page.
//
//   1. A drawing of Ada's phone: an order number in the address, the account form, then a secret instead.
//   2. Program.cs, the whole host program.
//   3. The SQL: a secret per order and the two views; appsettings.json; the shop's page.
//   4. Ada's link in a browser without a session.
//   5. The page's query, and the requests the browser sent for it.
//   6. curl without sign-in and with a made-up secret, then as staff.
//   7. A new secret for order 1: the old link, then the new one.
//
// The page, its requests, curl, SQL Server and every answer are live; the take
// stops when an answer is not the one the narration claims.
import {onPage, showMain, sideFrame, split, stageClient, unsplit} from '../../../stage/take.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
// When each thing the voice names appears, in ms after its line starts.
const CUES = {
  invoice: 900, digit: 3000, other: 4900, // n1
  secret: 2900, program: 5300, named: 6100, lines: 7900, serves: 10200, // n2
  column: 900, random: 4300, views: 6700, header: 9700, items: 10700, // n3
  rules: [1700, 3900, 6400], source: 7700, take: 8700, // n4
  session: 900, open: 2000, rows: [4900, 6100, 7100], // n5
  filters: 1000, requests: 2400, absent: 3400, body: 4100, // n6
  refused: 1400, all: 2200, noSecret: 4400, wrong: 5700, empty: 7500, // n7
  staff: 600, ask: 1700, hidden: 2600, rule: 4300, // n8
  updated: 1700, reload: 3000, fresh: 7600, // n9
  address: 1500, card: 3600, // n10
};
const API = '$API'; // set for the shell by upstream.mjs; the terminal's title says what it is
const STATUS = "-sw '\\nHTTP %{http_code}'";
const curl = (opts, query) => `curl ${opts} ${API} --json '${JSON.stringify({query})}'`;
const ORDERS = curl(STATUS, '{ orders { data { id }}}');
const ALL_INVOICES = curl(STATUS, '{ invoice_link { data { number }}}');
const SECRET = 'jq -r .variables.token made-up.json';
const MADE_UP = `curl ${STATUS} ${API} --json @made-up.json`;
const AS_STAFF = '-s -H "Authorization: Bearer $STAFF_TOKEN"';
const STAFF_ORDERS = curl(AS_STAFF, '{ orders(limit: 2) { data { id status } } }');
const STAFF_SECRETS = `${curl(AS_STAFF, '{ orders { data { id link_token } } }')} | jq -r '.errors[0].message'`;
const HIDDEN = "Cannot query field 'link_token' on type 'orders'.";
const GONE = 'This link no longer opens an invoice.';

export default async function run(d) {
  const stage = stageClient(d);
  const at = (p) => `${stage.base}${p}`;
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (path, ready) => showMain(d, at(path), ready, {cover: false});
  // A file on the left (or full) frame, or on the right: marked lines there, nothing cut off.
  const whole = (frame, last) => frame.evaluate((k) => !!document.querySelector(`[data-mark="${k}"]`)
    && document.querySelector('main').getBoundingClientRect().bottom <= 653 && document.documentElement.scrollWidth <= window.innerWidth, last);
  const file = async (path, last) => {
    await show(path, () => document.querySelectorAll('[data-mark]').length > 0);
    must(await whole(cf(), last), `${path} fits the picture`);
  };
  const beat = (id) => {
    const start = Date.now();
    return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
  };
  // From now on `ms` to read by: the answer waits for what is left of it.
  const reading = (ms) => { const until = Date.now() + ms; return () => d.sleep(Math.max(0, until - Date.now())); };
  const lightIn = (frame, ...marks) => frame.evaluate((ks) => document.querySelectorAll('.l').forEach((l) => l.classList.toggle('on', ks.includes(Number(l.dataset.mark ?? -1)))), marks);
  const light = (...marks) => lightIn(cf(), ...marks);
  const draw = (step) => cf().evaluate((s) => window[s](), step);

  // The shop's page inside the browser window, once it says `text`.
  const shop = () => d.page.frames().find((f) => f.name() === 'page');
  const reads = async (text, url) => {
    for (let i = 0; ; i++) {
      const seen = await shop()?.evaluate(() => document.body.innerText).catch(() => '');
      if (seen?.includes(text) && shop().url() === url) return seen.replace(/\s+/g, ' ');
      must(i < 100, `the page says "${text}" (it says: ${seen})`);
      await d.sleep(100);
    }
  };
  const isInvoice = (seen) => must(/Invoice 1 for Ada Park/.test(seen) && /Trail tent 1 249\.00 249\.00/.test(seen)
    && /Headlamp 2 32\.00 64\.00/.test(seen) && /Total 313\.00/.test(seen), `the invoice is Ada's (${seen})`);

  const point = async (part) => {
    const box = await shop().evaluate((q) => {
      const range = document.createRange();
      range.selectNodeContents(document.querySelector(q)); // the words of #total, not its whole line
      const r = (q.startsWith('tr') ? document.querySelector(q) : range).getBoundingClientRect();
      return {x: r.x - 12, y: r.y - 2, width: r.width + 24, height: r.height + 4};
    }, part);
    await cf().evaluate((b) => window.point(b), box);
  };

  const shell = async (cmd, ...claims) => {
    const {out} = await stage.act('shell', {cmd});
    for (const c of claims) must(c.test(out), `${cmd} answers ${c} (${out})`);
    return out;
  };
  const term = async (lines) => must(await sideFrame(d).evaluate((ls) => window.termSet(ls), lines), 'the terminal shows every line');
  // A page beside the browser window, or over all of it: the window keeps what it shows.
  const beside = async (path, {solo = false} = {}) => {
    await split(d, at(path), 0.33);
    if (solo) await d.page.evaluate(() => window.__stage.solo());
    for (let i = 0; ; i++) {
      const f = sideFrame(d);
      if (f?.url() === at(path) && await f.evaluate(() => document.readyState === 'complete').catch(() => false)) return f;
      must(i < 100, `${path} loaded`);
      await d.sleep(100);
    }
  };

  // --- Claims the picture doesn't show by itself ------------------------------------------------------
  const secrets = await stage.act('secrets');
  must(secrets.count === 5 && secrets.different === 5 && secrets.hex64, `every order has its own 32 random bytes (${JSON.stringify(secrets)})`);
  const opens = await stage.act('opens');
  must(String(opens.invoices) === '1' && opens.items === 2, `this link opens this invoice and no other (${JSON.stringify(opens)})`);
  const {url: oldLink} = await stage.act('link');

  // --- 1. Ada's phone (a drawing) ------------------------------------------------------------------------
  await show('/drawing', () => typeof window.form === 'function');
  await d.stage();
  await d.hideCursor();
  await cf().evaluate(() => window.arrive()); // the push starts too gently to count as motion
  const opening = d.push(onPage(d, {x: 40, y: 0, width: 1200, height: 653}), {pad: 0, ms: 3600});
  await d.sleep(400);
  d.mark('open');
  const n1 = beat('n1');
  await n1.at(CUES.invoice);
  await draw('invoice');
  await n1.at(CUES.digit);
  await draw('digit');
  await n1.at(CUES.other);
  await draw('other');
  await d.sleep(400);
  d.mark('other');
  await d.sleep(600);
  await opening;
  const label = onPage(d, await cf().evaluate(() => { const r = document.getElementById('label').getBoundingClientRect(); return {x: r.x, y: r.y, width: r.width, height: r.height}; }));
  must(label.x >= 0 && label.y >= 0 && label.x + label.width <= 1280 * (d.uiZoom || 1), 'the word "Drawing" is whole after the camera move');
  await n1.said;
  await draw('form');

  // --- 2. BifrostQL: the host program -------------------------------------------------------------------------
  const n2 = beat('n2');
  await n2.at(CUES.secret);
  await draw('secret');
  await d.sleep(400);
  d.mark('plan');
  await n2.at(CUES.program);
  await cut(async () => { await file('/host', 1); });
  await n2.at(CUES.named);
  await light(0, 1);
  await d.sleep(350);
  d.mark('program');
  await n2.at(CUES.lines);
  await light();
  await n2.at(CUES.serves);
  await light(1);
  await n2.said;

  // --- 3. The SQL, the settings, the shop's page -------------------------------------------------------------
  await cut(async () => { await file('/secret', 1); });
  const n3 = beat('n3');
  await n3.at(CUES.column);
  await light(0);
  await n3.at(CUES.random);
  await light(1);
  await d.sleep(350);
  d.mark('secret');
  await n3.at(CUES.views);
  await cut(() => file('/views', 3));
  await n3.at(CUES.header);
  await light(1, 2);
  await n3.at(CUES.items);
  await light(0, 1, 2, 3);
  await d.sleep(350);
  d.mark('views');
  await n3.said;
  await cut(() => file('/config', 3));
  const n4 = beat('n4');
  await n4.at(CUES.rules[0]);
  await light(0);
  await n4.at(CUES.rules[1]);
  await light(1, 2);
  await n4.at(CUES.rules[2]);
  await light(3);
  await d.sleep(350);
  d.mark('rules');
  await n4.at(CUES.source);
  await cut(() => file('/page-source', 1));
  await n4.at(CUES.take);
  await light(0);
  await d.sleep(350);
  d.mark('page-source');
  await n4.said;

  // --- 4. Ada's link ------------------------------------------------------------------------------------------
  const host = new URL(oldLink).origin;
  must((await d.page.context().cookies(host)).length === 0, 'this browser has no session with the host');
  // What Chromium itself reports: a request's address as it goes out, its body, its answer's status.
  const net = await d.page.context().newCDPSession(d.page);
  await net.send('Network.enable');
  const sent = new Map();
  net.on('Network.requestWillBeSent', ({requestId, request: r}) => { if (r.url.startsWith(host)) sent.set(requestId, {method: r.method, url: r.url, body: r.postData, headers: r.headers}); });
  net.on('Network.responseReceived', ({requestId, response}) => { const r = sent.get(requestId); if (r) r.status = response.status; });
  await cut(async () => {
    await show('/browser', () => typeof window.go === 'function');
    await cf().evaluate((u) => { window.type(u); window.lit(true); }, oldLink);
    must(await cf().evaluate(() => document.getElementById('tag').getBoundingClientRect().right <= window.innerWidth), 'the label is whole');
  });
  const n5 = beat('n5');
  await n5.at(CUES.session);
  await cf().evaluate(() => document.getElementById('tag').classList.add('on'));
  await n5.at(CUES.open);
  await cf().evaluate((u) => { window.go(u); window.lit(true); }, oldLink);
  isInvoice(await reads('Total 313.00', oldLink));
  d.mark('invoice');
  // No camera here: the address and "not signed in" stay in the picture. Each part is outlined as it is named.
  for (const [i, part] of ['tr:nth-child(1)', 'tr:nth-child(2)', '#total'].entries()) {
    await n5.at(CUES.rows[i]);
    await point(part);
  }
  await d.sleep(400);
  d.mark('rows');
  await n5.said;

  // --- 5. What the page asked -----------------------------------------------------------------------------------
  const secret = new URL(oldLink).hash.slice(1);
  const requests = [...sent.values()].filter((r) => !r.url.endsWith('/favicon.ico'));
  await net.detach();
  must(JSON.stringify(requests.map((r) => [r.method, r.url, r.status])) === JSON.stringify([['GET', `${host}/i/`, 200], ['POST', `${host}/graphql`, 200]]),
    `the browser asked for the page and the data (${JSON.stringify(requests.map((r) => [r.method, r.url, r.status]))})`);
  must(requests.every((r) => !r.headers.Cookie && !r.headers.Authorization), 'the page asked without a cookie or a login token');
  must(JSON.parse(requests[1].body).variables.token === secret, 'the secret is in the body of the POST');
  await cut(async () => {
    await cf().evaluate(() => window.point());
    const f = await beside('/query', {solo: true});
    must(await whole(f, 1), 'the query fits the picture');
    await lightIn(f, 0);
  });
  const n6 = beat('n6');
  await n6.at(CUES.filters);
  await lightIn(sideFrame(d), 0, 1); // the secret from the address, and the two filters that use it
  await d.sleep(350);
  d.mark('query');
  await n6.at(CUES.requests);
  await cut(async () => { await (await beside('/requests')).evaluate((rows) => window.list(rows), requests.map((r) => ({...r, without: !r.url.includes(secret)}))); });
  must(await sideFrame(d).locator('#rows em').count() === 2, 'neither address holds the secret');
  d.mark('requests');
  await n6.at(CUES.absent);
  await sideFrame(d).evaluate(() => { document.getElementById('rows').className = 'clear'; });
  await n6.at(CUES.body);
  await d.click(sideFrame(d).locator('[data-method="POST"] s'));
  await sideFrame(d).locator('mark').waitFor({timeout: 3000});
  const bodyFor = reading(2600);
  await d.sleep(300);
  d.mark('body');
  await n6.said;
  await bodyFor();

  // --- 6. What anyone can read, and what staff can ---------------------------------------------------------------
  const orders = await shell(ORDERS, /This request is not permitted without sign-in\./, /HTTP 401$/);
  const all = await shell(ALL_INVOICES, /This request is not permitted without sign-in\./, /HTTP 401$/);
  const madeUp = await shell(SECRET, /^F{64}$/);
  const empty = await shell(MADE_UP, /^\{"data":\{"invoice_link":\{"data":\[\]\},"invoice_link_items":\{"data":\[\]\}\}\}\nHTTP 200$/);
  const asked = [{t: 'cmd', s: ORDERS}];
  await cut(async () => { await d.hideCursor(); await beside('/terminal', {solo: true}); await term(asked); });
  const n7 = beat('n7');
  await n7.at(CUES.refused);
  asked.push({t: 'out', s: orders, bad: ['HTTP 401']});
  await term(asked);
  await n7.at(CUES.all);
  asked.push({t: 'cmd', s: ALL_INVOICES});
  await term(asked);
  await n7.at(CUES.noSecret);
  asked.push({t: 'out', s: all, bad: ['HTTP 401']});
  await term(asked);
  await d.sleep(200);
  d.mark('refused');
  await n7.at(CUES.wrong);
  asked.push({t: 'cmd', s: SECRET}, {t: 'out', s: madeUp}, {t: 'cmd', s: MADE_UP});
  await term(asked);
  await n7.at(CUES.empty);
  asked.push({t: 'out', s: empty, good: ['"invoice_link":{"data":[]}', '"invoice_link_items":{"data":[]}']});
  await term(asked);
  const listsFor = reading(2400);
  d.mark('empty');
  await n7.said;
  await listsFor();

  const rows = await shell(STAFF_ORDERS, /"id":1,"status":"open"/, /"id":2,"status":"shipped"/);
  const hidden = await shell(STAFF_SECRETS);
  must(hidden === HIDDEN, `link_token isn't there for staff either (${hidden})`);
  const {line} = await stage.act('rule');
  must(line === '"dbo.orders.link_token { visibility: hidden }"', `the settings hide link_token (${line})`);
  const staff = [{t: 'cmd', s: STAFF_ORDERS}];
  const n8 = beat('n8');
  await term(staff);
  await n8.at(CUES.staff);
  staff.push({t: 'out', s: rows, good: ['{"id":1,"status":"open"},{"id":2,"status":"shipped"}']});
  await term(staff);
  await n8.at(CUES.ask);
  staff.push({t: 'cmd', s: STAFF_SECRETS});
  await term(staff);
  await n8.at(CUES.hidden);
  staff.push({t: 'out', s: hidden, bad: [HIDDEN]});
  await term(staff);
  await n8.at(CUES.rule);
  must(await sideFrame(d).evaluate((l) => window.strip('appsettings.json', l), line), 'the settings line fits the picture');
  d.mark('hidden');
  await n8.said;

  // --- 7. A new secret ---------------------------------------------------------------------------------------------
  const rotated = await stage.act('sql', {name: 'rotate'});
  must(/^\(1 rows? affected\)$/.test(rotated.out), `one order got a new secret (${rotated.out})`);
  const {url: newLink} = await stage.act('link');
  const start = await stage.act('sql', {name: 'read'});
  must(newLink !== oldLink && start.out.split(/\s/)[0] === new URL(newLink).hash.slice(1, 15), 'the secret is another one');
  await cut(async () => { await beside('/sql', {solo: true}); await term([{t: 'cmd', s: rotated.sql}]); });
  const n9 = beat('n9');
  await n9.at(CUES.updated);
  await term([{t: 'cmd', s: rotated.sql}, {t: 'out', s: rotated.out, good: [rotated.out]}, {t: 'cmd', s: start.sql}, {t: 'out', s: start.out.split('\n')[0].trim()}]);
  d.mark('rotated');
  await n9.at(CUES.reload);
  await cut(async () => { await unsplit(d); await cf().evaluate(() => { document.getElementById('tag').textContent = 'the old link'; }); });
  isInvoice(await reads('Total 313.00', oldLink)); // what the window still shows
  await d.click(cf().locator('#reload'));
  await reads(GONE, oldLink);
  await d.hideCursor();
  d.mark('old-link');
  await n9.at(CUES.fresh);
  await cf().evaluate((u) => { window.go(u); document.getElementById('tag').textContent = 'the new link'; }, newLink);
  isInvoice(await reads('Total 313.00', newLink));
  d.mark('new-link');
  await n9.said;

  // --- 8. The last line begins over Ada's invoice and ends over the card ---------------------------------------------
  const n10 = beat('n10');
  await n10.at(CUES.address);
  await cf().evaluate(() => window.lit(true));
  await n10.at(CUES.card);
  d.mark('tagline');
}
