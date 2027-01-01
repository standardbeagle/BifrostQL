// s3-upload: one continuous take on the stage's frame page.
//
//   1. The shop's product page without a video, then a drawing of the way a file goes.
//   2. The same drawing with BifrostQL in it.
//   3. appsettings.json: the bucket, the file rule, the hidden table.
//   4. Sam picks the file; what BifrostQL answers.
//   5. The browser's own question to the store, the rule Amazon S3 needs, the upload.
//   6. The store has the file and the row doesn't; then Save.
//   7. What the two proxies counted.
//   8. The next product: a file one byte too long.
//   9. An upload that breaks off, what is left of it, and the next try, saved.
//  10. The download.
//
// The shop's page, every answer, every row and every byte counted are live; the
// take stops when one is not what the narration claims. Two things are done to
// the traffic, and the picture says so: the store's answer to the browser's question
// is held back while the voice explains it, and one upload is cut on purpose.
import crypto from 'node:crypto';
import fs from 'node:fs';
import {onPage, showMain, stageClient} from '../../../stage/take.mjs';
import {cuesOf} from '../cues.mjs';
import {HEIGHT} from '../pages.mjs';

const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
const CUT = 60_000_000;
const VIDEO = (id) => `SELECT video FROM products\nWHERE id = ${id};`;
const NAMED = (id) => `SELECT JSON_VALUE(video, '$.OriginalName')\nFROM products WHERE id = ${id};`;
const grouped = (n) => n.toLocaleString('en-US');

export default async function run(d) {
  const stage = stageClient(d);
  const {shop: origin, files, size, limit, sha256, cors} = await stage.state();
  const cf = () => d.cf();
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  const show = (p, fn) => showMain(d, `${stage.base}${p}`, `typeof window.${fn} === 'function'`, {cover: false});
  // Calls a function of the page on screen, and stops the take when its text runs past an edge.
  const put = async (fn, ...args) => {
    const over = await cf().evaluate(([f, a, bottom]) => {
      window[f](...a);
      const panel = document.querySelector('#panel')?.getBoundingClientRect();
      const r = document.createRange();
      return [...document.querySelectorAll('.r,.rule,.pill,.standin,#note,#head,.c,.box div,h2,.bar')].filter((e) => {
        r.selectNodeContents(e);
        const b = r.getBoundingClientRect();
        return b.width > 0 && (b.right > window.innerWidth - 8 || b.bottom > (e.closest('#panel') ? panel.bottom - 4 : bottom));
      }).map((e) => e.textContent.slice(0, 60));
    }, [fn, args, HEIGHT]);
    must(!over.length, `everything fits the picture (${over.join(' | ')})`);
  };
  const until = async (what, get, ok, ms = 30000) => {
    for (const end = Date.now() + ms; ;) {
      const v = await get();
      if (ok(v)) return v;
      must(Date.now() < end, `${what} (${JSON.stringify(v)})`);
      await d.sleep(100);
    }
  };
  // `said` may still be running when the take ends or fails and the browser closes under it:
  // its rejection is handled here, and still reaches whoever awaits it.
  const beat = (id) => {
    const start = Date.now(), cue = cuesOf(id, d.sayDurs?.[id]);
    const said = Promise.all([d.say(id, {wait: false}), d.sleep(cue.lasts)]);
    said.catch(() => {});
    return {said, at: (word, fraction) => d.sleep(Math.max(0, cue(word, fraction) - (Date.now() - start))),
      until: (left) => d.sleep(Math.max(0, cue.lasts - left - (Date.now() - start)))};
  };
  const shot = async (name) => {
    await d.sleep(350);
    d.mark(name);
    const cutOff = await cf().evaluate((height) => [...document.querySelectorAll('body *')].filter((e) => {
      const b = e.getBoundingClientRect();
      const text = [...e.childNodes].some((n) => n.nodeType === 3 && n.textContent.trim());
      return b.width && !/^(SCRIPT|STYLE|TITLE)$/.test(e.tagName) && (text || e.matches('iframe,.box,.c,.standin,.pill')) && (b.bottom > height || b.right > window.innerWidth + 1 || b.left < 0 || b.top < 0);
    }).map((e) => e.id || e.textContent.slice(0, 40)), HEIGHT);
    must(!cutOff.length, `everything is above the caption band at ${name} (${cutOff.join(' | ')})`);
    const wide = await shop()?.evaluate(() => [...document.querySelectorAll('h1,p,progress,.row,button,label')].filter((e) => { const b = e.getBoundingClientRect(); return e.scrollWidth > e.clientWidth + 1 && e.clientWidth || b.bottom > window.innerHeight || b.right > window.innerWidth; }).map((e) => e.id || e.tagName)).catch(() => []) ?? [];
    must(!wide.length, `the shop's page fits its window at ${name} (${wide.join()})`);
  };

  // The shop's own page, in the browser window of the desk.
  const shop = () => d.page.frames().find((f) => f.name() === 'shop');
  const open = async (product, name, {video = false} = {}) => {
    const url = `${origin}/?product=${product}`;
    await put('go', url);
    const page = () => shop()?.evaluate(() => ({at: location.href, ready: document.body.dataset.ready, name: document.querySelector('#name').textContent,
      none: !document.querySelector('#none').hidden, video: !document.querySelector('#download').hidden})).catch(() => null);
    const p = await until(`the page of ${name}`, page, (v) => v?.at === url && v.ready === 'true');
    must(p.name === name && p.video === video && p.none === !video, `${name} has ${video ? 'a' : 'no'} video (${JSON.stringify(p)})`);
  };
  const QUICK = {ms: 350, after: 60}; // for a click between two lines
  const click = async (sel, opts) => {
    const r = await shop().locator(sel).evaluate((e) => { const b = e.getBoundingClientRect(); return {x: b.x, y: b.y, width: b.width, height: b.height, inside: b.bottom <= window.innerHeight, disabled: !!e.disabled}; });
    must(r.inside && !r.disabled, `${sel} can be clicked (${JSON.stringify(r)})`);
    const o = await cf().locator('#shop').evaluate((e) => { const b = e.getBoundingClientRect(); return {x: b.x, y: b.y}; });
    await d.click(onPage(d, {x: o.x + r.x, y: o.y + r.y, width: r.width, height: r.height}), opts);
  };
  const status = (text, ms) => until(`the shop's page says "${text}"`, () => shop().evaluate(() => document.querySelector('#status').textContent), (t) => t === text, ms);
  // What BifrostQL answered the browser to a request holding `field`.
  const answerTo = (field) => {
    const p = d.page.waitForResponse((r) => r.url() === `${origin}/graphql` && (r.request().postData() ?? '').includes(field), {timeout: 20000}).then((r) => r.json());
    p.catch(() => {});
    return p;
  };
  const pick = async (file, opts) => {
    const chooser = d.page.waitForEvent('filechooser', {timeout: 20000});
    chooser.catch(() => {});
    const answer = answerTo('_fileUploadTarget');
    await click('label', opts);
    await (await chooser).setFiles(file);
    return answer;
  };
  const counters = () => stage.act('counters');
  const sql = async (text, want) => { const {out} = await stage.act('sql', {sql: text}); must(out === want, `${text} gives ${want} (it gave ${out})`); return out; };
  const shortKey = (key) => key.replace(/[0-9a-f]{32}/g, (k) => `${k.slice(0, 4)}…`);

  // --- Claims the picture doesn't show by itself ------------------------------------------------------
  const locked = await stage.act('locked');
  must(locked.length === 403 && locked.type === 403 && locked.right === 200, `the address takes that length and that type only (${JSON.stringify(locked)})`);
  const hidden = await stage.act('graphql', {query: '{ file_uploads { data { size } } }'});
  must(/Cannot query field 'file_uploads'/.test(hidden.errors?.[0]?.message), `the record of uploads is hidden (${JSON.stringify(hidden)})`);
  const empty = await stage.act('bucket');
  must(!empty.objects.length && !empty.unfinished.length, `the bucket starts empty (${JSON.stringify(empty)})`);

  // --- 1. No video yet, and the usual way --------------------------------------------------------------
  const {token} = await stage.act('session');
  await show('/desk', 'panel');
  await put('solo', true);
  await cf().evaluate((u) => window.go(u), origin);
  await until('the shop answers', () => shop()?.evaluate(() => location.origin).catch(() => ''), (o) => o === origin);
  await shop().evaluate((t) => { sessionStorage.token = t; }, token);
  await open(1, 'Trail tent');
  await d.stage();
  await d.hideCursor();
  await cf().evaluate(() => window.arrive()); // open on motion, the whole page in the picture
  d.mark('open');
  const n1 = beat('n1');
  await n1.at(/Normally/, 0.45);
  await cut(() => show('/map', 'around'));
  await put('normal');
  await shot('app-server');
  await n1.at(/This one/, 0.8);
  await put('around');
  await d.sleep(1000);
  await shot('around');
  await n1.said;

  // --- 2. BifrostQL ------------------------------------------------------------------------------------
  const n2 = beat('n2');
  await put('product');
  await shot('bifrostql');
  await n2.at(/signs/, 0.55);
  await put('sign');
  await d.sleep(900);
  await shot('signed');
  await n2.at(/uploads straight/, 0.75);
  await put('direct');
  await d.sleep(500);
  d.mark('on-its-way');
  await d.sleep(700);
  await shot('direct');
  await n2.said;

  // --- 3. The settings ---------------------------------------------------------------------------------
  must(limit === 250 * 1024 * 1024, 'the limit is 250 MiB');
  await cut(() => show('/config', 'mark'));
  const n3 = beat('n3');
  await n3.at(/bucket/, 0.1);
  await put('mark', 0);
  await n3.at(/size limit/, 0.17);
  await put('mark', 0, 1);
  await shot('bucket');
  await n3.at(/The video column/, 0.25);
  await put('mark', 2);
  await shot('type');
  await n3.at(/sent straight/, 0.55);
  await put('mark', 2, 3);
  await shot('presigned');
  await n3.at(/hidden table/, 0.7);
  await put('mark', 4);
  await shot('hidden-table');
  await n3.said;

  // --- 4. Sam picks the file -----------------------------------------------------------------------------
  await cut(async () => {
    await show('/desk', 'panel');
    await open(1, 'Trail tent');
    await stage.act('reset');
    await put('about', "Trail tent's upload");
    await put('panel', {title: 'Sam has a video', pill: 'made-up file', rows: [{t: 'big', s: 'trail-tent.mp4'}, {t: 'out', s: `${grouped(size)} bytes`}]});
  });
  const n4 = beat('n4');
  const asks = d.page.waitForRequest((r) => r.url() === `${origin}/graphql` && (r.postData() ?? '').includes('_fileUploadTarget'), {timeout: 20000});
  asks.catch(() => {});
  const answered = await pick(files.tent);
  // What the page sent: the operation as written in it, its variables filled in.
  const {query, variables: v} = JSON.parse((await asks).postData());
  must(/_fileUploadTarget\(table: "products", column: "video", recordId: \$id,\s+filename: \$name, contentType: \$type, size: \$size\)/.test(query) &&
    v.id === '1' && v.name === 'trail-tent.mp4' && v.type === 'video/mp4' && v.size === size, `the page asks for the tent's video (${query} ${JSON.stringify(v)})`);
  const request = {t: 'cmd', s: `_fileUploadTarget(table: "products",\n  column: "video", recordId: "${v.id}",\n  filename: "${v.name}",\n  contentType: "${v.type}", size: ${v.size})`};
  await put('panel', {title: 'The page asks for an address', rows: [{...request, good: ['_fileUploadTarget']}]});
  d.mark('request');
  const target = answered.data?._fileUploadTarget;
  must(target?.method === 'PUT' && target.uploadToken, `BifrostQL answers with a PUT address and a token (${JSON.stringify(answered.errors)})`);
  const url = new URL(target.uploadUrl), q = url.searchParams;
  must(q.get('X-Amz-SignedHeaders') === 'content-length;content-type;host;if-none-match', `length and type are signed (${q.get('X-Amz-SignedHeaders')})`);
  const life = (Date.parse(target.expiresAt) - Date.now()) / 60000;
  must(q.get('X-Amz-Expires') === '900' && life > 14 && life <= 15.1, `the address is good for 15 minutes (${q.get('X-Amz-Expires')}, ${life})`);
  const pending = await stage.act('uploads', {token: target.uploadToken});
  must(JSON.stringify(pending) === JSON.stringify({rows: [['trail-tent.mp4', String(size), 'video/mp4', 'pending']], plain: false}), `one pending upload on record, without its token (${JSON.stringify(pending)})`);
  await status('Ready to upload');
  const address = (good) => ({title: 'The page asks for an address', rows: [request, {t: 'note', s: 'BifrostQL answers (signature and key left out)'},
    {t: 'out', s: `${target.method} ${url.origin}\n${shortKey(url.pathname)}`, good: good.includes('put') ? ['PUT'] : []},
    {t: 'out', s: `X-Amz-SignedHeaders=\n${q.get('X-Amz-SignedHeaders')}`, good: good.includes('locked') ? ['content-length;content-type'] : []},
    {t: 'out', s: `X-Amz-Expires=${q.get('X-Amz-Expires')}   15 minutes`, good: good.includes('time') ? ['15 minutes'] : []},
    {t: 'out', s: `uploadToken: ${target.uploadToken.slice(0, 6)}…`, good: good.includes('token') ? ['uploadToken'] : []},
  ]});
  await n4.at(/returns/, 0.35);
  await put('panel', address(['put']));
  await n4.at(/a token/, 0.5);
  await put('panel', address(['put', 'token']));
  await shot('address');
  await n4.at(/locked/, 0.6);
  await put('panel', address(['locked']));
  await shot('locked');
  await n4.at(/for 15/, 0.85);
  await put('panel', address(['locked', 'time']));
  await shot('expires');
  await n4.said;

  // --- 5. The browser asks the store, then the file goes ----------------------------------------------------
  await stage.act('hold');
  const n5 = beat('n5');
  await click('#upload');
  const asked = await until('the browser asked the store', () => stage.act('preflight'), (p) => !!p.answer);
  const line = (lines, name) => lines.find((l) => l.toLowerCase().startsWith(`${name}:`)) ?? '';
  const value = (lines, name) => line(lines, name).split(/:\s*(.*)/)[1];
  must(asked.request[0].startsWith('OPTIONS ') && value(asked.request, 'access-control-request-method') === 'PUT' && value(asked.request, 'origin') === origin, `the browser asks for a PUT (${asked.request.join(' | ')})`);
  must(/ 204 /.test(asked.answer[0]) && value(asked.answer, 'access-control-allow-origin') === origin, `MinIO says yes, with nothing set up (${asked.answer.join(' | ')})`);
  const question = [{t: 'note', s: 'The browser asks'}, {t: 'cmd', s: `OPTIONS\n${shortKey(url.pathname)}\n${line(asked.request, 'origin')}\n${line(asked.request, 'access-control-request-method')}`}];
  const HELD = 'the answer is held back while we explain';
  await put('panel', {title: 'May this page upload?', pill: HELD, rows: question});
  must(await shop().evaluate(() => document.querySelector('#bar').value) === 0, 'the bar has not moved');
  await shot('preflight');
  await n5.at(/says yes/, 0.45);
  const yes = line(asked.answer, 'access-control-allow-origin');
  await put('panel', {title: 'May this page upload?', pill: HELD, rows: [...question, {t: 'note', s: 'MinIO answers, with no rule set'}, {t: 'out', s: `${asked.answer[0]}\n${yes}`, good: [yes]}]});
  await shot('minio-says-yes');
  await n5.at(/An Amazon S3/, 0.5);
  await put('panel', {title: 'The CORS rule for an S3 bucket', pill: 'Amazon S3 needs a rule like this; not tested there', rows: [{t: 'out', s: cors, good: ['"PUT"']}]});
  const ruled = Date.now();
  await shot('cors-rule');
  const before = await counters();
  must(before.sent < 5000 && !before.puts.length, `the file has not gone yet (${JSON.stringify(before)})`);
  await n5.at(/Then the file/, 0.9);
  await d.sleep(Math.max(0, 4200 - (Date.now() - ruled))); // time to read the rule
  must(await shop().evaluate(() => document.querySelector('#bar').value) === 0, 'the bar waits for the voice');
  await put('panel', {title: 'The file goes', pill: 'one machine, no real network', rows: [{t: 'big', s: 'browser → store'}, {t: 'out', s: `PUT trail-tent.mp4\n${grouped(size)} bytes`}]});
  await cf().evaluate(() => { window.seen = []; });
  await stage.act('release');
  await d.sleep(250);
  d.mark('bar');
  await status('Uploaded, not saved yet', 60000);
  const steps = await until('the counter shows the whole file', () => cf().evaluate(() => window.seen), (s) => s.at(-1) > size);
  must(steps.filter((n) => n > 1e6 && n < size).length >= 2, `the counter ran while the file went (${steps})`);
  await n5.said;
  await shot('uploaded');

  // --- 6. In the store, and in the row -------------------------------------------------------------------------
  const staged = await stage.act('bucket');
  must(staged.objects.length === 1 && staged.objects[0].size === size && url.pathname.endsWith(staged.objects[0].key), `the store holds the file (${JSON.stringify(staged)})`);
  const n6 = beat('n6');
  const inStore = [{t: 'note', s: 'In the bucket'}, {t: 'out', s: `${shortKey(staged.objects[0].key)}\n${grouped(staged.objects[0].size)} bytes`, good: [`${grouped(size)} bytes`]}];
  await put('panel', {title: 'Uploaded, not saved yet', rows: inStore});
  const none = await sql(VIDEO(1), 'NULL');
  await n6.at(/video column/, 0.25);
  const row = [...inStore, {t: 'note', s: 'In SQL Server'}, {t: 'cmd', s: VIDEO(1)}, {t: 'out', s: none, bad: ['NULL']}];
  await put('panel', {title: 'Uploaded, not saved yet', rows: row});
  await shot('still-null');
  await n6.at(/Then the page/, 0.5);
  const save = answerTo('_fileUpload(');
  const sent = d.page.waitForRequest((r) => r.url() === `${origin}/graphql` && (r.postData() ?? '').includes('_fileUpload('), {timeout: 20000});
  sent.catch(() => {});
  await click('#save');
  must(JSON.parse((await sent).postData()).variables.token === target.uploadToken, 'the page saves with the token');
  const saved = await save;
  must(saved.data?._fileUpload?.success === true, `the save succeeds (${JSON.stringify(saved)})`);
  const withToken = [{t: 'note', s: 'The page sends the token'}, {t: 'cmd', s: `_fileUpload(… uploadToken: "${target.uploadToken.slice(0, 6)}…")`}, {t: 'out', s: 'success: true', good: ['success: true']}];
  await put('panel', {title: 'Saved by its token', rows: withToken});
  await status('Saved');
  const named = await sql(NAMED(1), 'trail-tent.mp4');
  await n6.at(/Trail tent points/, 0.75);
  await put('panel', {title: 'Saved by its token', rows: [...withToken, {t: 'note', s: 'In SQL Server'}, {t: 'cmd', s: NAMED(1)}, {t: 'big', s: named, good: [named]}]});
  await shot('points-to-file');
  await n6.said;
  const used = await stage.act('uploads');
  must(String(used.rows[0]) === `trail-tent.mp4,${size},video/mp4,used`, `the record is used up (${JSON.stringify(used)})`);

  // --- 7. Counted ----------------------------------------------------------------------------------------------
  const total = await counters();
  must(total.bifrost >= 4500 && total.bifrost < 5500, `browser and BifrostQL traded about 5 KB (${total.bifrost})`);
  must(total.sent >= size && total.sent < size + 100_000, `the store took 200 MB (${total.sent})`);
  must(total.server >= 4200 && total.server < 5500, `BifrostQL and the store traded about 5 KB too, so no file (${total.server})`);
  await d.hideCursor();
  await cut(() => put('big', true));
  const n7 = beat('n7');
  await n7.at(/Browser to/, 0.2);
  await put('lit', 0);
  await shot('five-kilobytes');
  await n7.at(/BifrostQL to/, 0.5);
  await put('lit', 2);
  await shot('server-to-store');
  await n7.at(/All 200/, 0.7);
  await put('lit', 1);
  await shot('two-hundred-megabytes');
  await n7.said;

  // --- 8. One byte over the limit ----------------------------------------------------------------------------------
  const tooLong = fs.statSync(files.long).size;
  must(tooLong === limit + 1, 'the file is one byte over the limit');
  const over = [{t: 'big', s: 'stove-long.mp4'}, {t: 'out', s: `${grouped(tooLong)} bytes\n${grouped(limit)} bytes allowed`, bad: [grouped(tooLong)]}];
  await cut(async () => {
    await put('big', false);
    await put('lit');
    await open(2, 'Camp stove');
    await stage.act('reset');
    await put('about', "Camp stove's upload");
    await put('panel', {title: 'One byte too many', pill: 'made-up file', rows: over});
  });
  const n8 = beat('n8');
  await n8.at(/picks/, 0.25);
  const refused = await pick(files.long);
  const message = `File size (${tooLong} bytes) exceeds maximum allowed (${limit} bytes)`;
  must(refused.errors?.[0]?.message === message && refused.errors[0].extensions.code === 'FILE_TOO_LARGE', `BifrostQL refuses it (${JSON.stringify(refused)})`);
  await status(message);
  await n8.at(/refuses/, 0.6);
  await put('panel', {title: 'One byte too many', pill: 'made-up file', rows: [...over, {t: 'note', s: 'BifrostQL answers'}, {t: 'out', s: refused.errors[0].extensions.code, bad: ['FILE_TOO_LARGE']}]});
  await shot('refused');
  await n8.at(/store's counter/, 0.8);
  await put('lit', 1);
  await shot('counter-at-zero');
  await n8.until(0);
  const still = await counters();
  must(still.store === 0 && still.bifrost > 0, `nothing went to the store (${JSON.stringify(still)})`);

  // --- 9. An upload that breaks off ------------------------------------------------------------------------------------
  // The line starts as the upload does, so that it's cut, and looked up, before the voice says what is left.
  await stage.act('cut', {after: CUT});
  await put('lit');
  const CUTTING = `cut on purpose at ${CUT / 1e6} of ${size / 1e6} MB`;
  await put('panel', {title: 'A file that is allowed', pill: CUTTING, rows: [{t: 'big', s: 'camp-stove.mp4'}, {t: 'out', s: `${grouped(size)} bytes`}]});
  const second = await pick(files.stove, QUICK);
  must(second.data?._fileUploadTarget, `BifrostQL allows it (${JSON.stringify(second)})`);
  await status('Ready to upload');
  await click('#upload', QUICK);
  const n9 = beat('n9');
  await status('The upload broke off.', 60000);
  const reached = await shop().evaluate(() => document.querySelector('#bar').value);
  must(reached > 0.25 && reached < 0.45, `the bar stands where the upload broke off (${reached})`);
  const broken = await counters();
  must(broken.sent >= CUT && broken.sent < CUT + 5_000_000, `it was cut at 60 MB (${broken.sent})`);
  await shot('broke-off');
  const empties = `video: ${await sql(VIDEO(2), 'NULL')}`;
  const left = await stage.act('bucket');
  must(left.objects.length === 1 && left.objects[0].size === size && /^products\/video\//.test(left.objects[0].key) && !left.unfinished.length, `the bucket holds the tent's video and nothing else (${JSON.stringify(left)})`);
  const pointer = JSON.parse((await stage.act('graphql', {query: '{ products(filter: {id: {_eq: 1}}) { data { video } } }'})).data.products.data[0].video);
  must(pointer.FileKey === left.objects[0].key, "the one file in the bucket is the Trail tent's");
  // The place the cut upload was meant for, looked up in the bucket's list.
  const meant = new URL(second.data._fileUploadTarget.uploadUrl).pathname.split('/').slice(2).join('/');
  must(meant.startsWith('.bifrost-staging/products/video/'), `the upload had a place of its own (${meant})`);
  const pieces = left.objects.filter((o) => o.key === meant).length + left.unfinished.length;
  must(pieces === 0, `no piece of camp-stove.mp4 (${pieces})`);
  await put('about', "Camp stove's upload", `${CUT / 1e6} MB sent, then cut; none kept`);
  const stays = [{t: 'note', s: "The Camp stove's row"}, {t: 'huge', s: empties, good: [empties]}];
  await n9.at(/video column/, 0.35);
  await put('panel', {title: 'What is left of it', pill: CUTTING, rows: stays});
  await shot('row-null');
  await n9.at(/the bucket/, 0.5);
  const gone = `${pieces} copies in the bucket`;
  await put('panel', {title: 'What is left of it', pill: CUTTING, rows: [...stays, {t: 'note', s: 'camp-stove.mp4'}, {t: 'huge', s: gone, good: [gone]}]});
  const stood = Date.now();
  await shot('no-piece');
  await stage.act('mend');
  await n9.at(/Sam sends/, 0.7);
  await d.sleep(Math.max(0, 2000 - (Date.now() - stood))); // time to read it
  const again = answerTo('_fileUploadTarget');
  await click('#upload', QUICK);
  const next = (await again).data._fileUploadTarget;
  must(next.uploadUrl !== second.data._fileUploadTarget.uploadUrl, 'the next try has an address of its own');
  await put('panel', {title: 'Once more, from the first byte', pill: 'one machine, no real network', rows: [{t: 'big', s: 'camp-stove.mp4'}, {t: 'out', s: `PUT, all ${grouped(size)} bytes again`}]});
  await put('about', "Camp stove's upload", `${CUT / 1e6} MB cut off, then ${size / 1e6} MB`);
  d.mark('from-zero');
  await status('Uploaded, not saved yet', 60000);
  const twice = await counters();
  must(twice.puts.at(-1) === size && twice.sent >= broken.sent + size, `the whole file was sent again (${JSON.stringify(twice)})`);
  const kept = answerTo('_fileUpload(');
  await click('#save', QUICK);
  must((await kept).data?._fileUpload?.success === true, 'the second try is saved');
  await status('Saved');
  const stove = await sql(NAMED(2), 'camp-stove.mp4');
  await put('panel', {title: 'Saved on the second try', rows: [{t: 'note', s: 'In SQL Server'}, {t: 'cmd', s: NAMED(2)}, {t: 'big', s: stove, good: [stove]}]});
  await shot('stove-saved');
  await n9.until(0);

  // --- 10. The download --------------------------------------------------------------------------------------------------
  await cut(async () => {
    await open(1, 'Trail tent', {video: true});
    await stage.act('reset');
    await put('about', "Trail tent's download");
    await put('panel', {title: 'The saved video', rows: [{t: 'big', s: 'trail-tent.mp4'}]});
  });
  const download = d.page.waitForEvent('download', {timeout: 20000});
  download.catch(() => {});
  await click('#download', QUICK);
  const got = await download;
  must(got.url().startsWith(`${url.origin}/`), 'the download comes from the store');
  const disk = await got.path();
  const hash = crypto.createHash('sha256');
  for await (const chunk of fs.createReadStream(disk)) hash.update(chunk);
  const bytes = fs.statSync(disk).size;
  must(got.suggestedFilename() === 'trail-tent.mp4' && bytes === size && hash.digest('hex') === sha256, `the same file comes back (${got.suggestedFilename()}, ${bytes} bytes)`);
  await got.delete();
  const back = await counters();
  must(back.received > size && back.bifrost < 5000 && back.server < 5000, `it came from the store, not through BifrostQL (${JSON.stringify(back)})`);
  await put('panel', {title: 'Saved by the browser', rows: [{t: 'big', s: got.suggestedFilename(), good: [got.suggestedFilename()]}, {t: 'out', s: `${grouped(bytes)} bytes, from the store`},
    {t: 'note', s: 'SHA-256, the same as the file Sam sent'}, {t: 'out', s: `${sha256.slice(0, 32)}…`}]});
  await put('lit', 1);
  const shown = Date.now();
  // The segment ends 0.7 s before its last mark: the line's last 0.6 s are spoken over the card,
  // and the file that came back has stood for 3.5 s by then, so a short line starts later.
  await d.sleep(Math.max(0, 3500 - (cuesOf('n10', d.sayDurs?.n10).lasts - 600)));
  const n10 = beat('n10');
  await shot('payoff');
  await n10.until(-100);
  must(Date.now() - 700 - shown >= 3450, `the file that came back stays on screen (${Date.now() - 700 - shown} ms)`);
  d.mark('tagline');
}
