#!/usr/bin/env node
// Dry-run a demo's browser segment against its live stage, without the agnt
// engine: no recording, no narration, no stagecraft. It brings the upstream
// up, opens the frame page at the size the film gives the apps (1280x653: the
// 1920x1080 picture at uiZoom 1.5, less the caption band), and runs the segment with a stand-in driver
// whose clicks are real mouse clicks at the target's centre, as the engine's
// are. A take that passes here fails on camera only for camera reasons
// (off-camera targets, timing). Minutes faster than a render: use it while
// writing the take.
//
//   node site/videos/stage/dry-run.mjs <demo> [segment=film]
//   site/videos/remote.sh run 'node site/videos/stage/dry-run.mjs build-from-legacy-db'
//
// Screenshots land in demos/<demo>/out/dry-run/ (one per d.say, and the
// frame at a failure). PLAYWRIGHT_MODULE overrides where playwright comes from.
//
// Several segments, comma-separated (data,reach,dba), run one after another
// on one stage, as a render does. DRY_AFTER=action[,action] calls those stage
// actions after each segment and prints what they return (a state probe).
import {spawn} from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {pathToFileURL} from 'node:url';
import {demoDir, demoSpec} from '../spec.mjs';

const [demo, segId = 'film'] = process.argv.slice(2);
if (!demo) { console.error('usage: dry-run.mjs <demo> [segment]'); process.exit(2); }
const dir = demoDir(demo);
const spec = demoSpec(demo);
const segs = segId.split(',').map((id) => {
  const s = spec.segments.find((x) => x.id === id);
  if (!s) { console.error(`no segment ${id}`); process.exit(2); }
  return s;
});
const seg = segs[0];
const viewport = {
  width: Math.round(spec.viewport.width / spec.uiZoom),
  height: Math.floor((spec.viewport.height - (spec.captionBand || 0)) / spec.uiZoom),
};
const out = path.join(dir, 'out', 'dry-run');
fs.rmSync(out, {recursive: true, force: true});
fs.mkdirSync(out, {recursive: true});
const pw = process.env.PLAYWRIGHT_MODULE || path.join(os.homedir(), 'work/scratch/agnt-demos/site/node_modules/playwright/index.mjs');
const {chromium} = await import(pathToFileURL(pw).href);

const frameUrl = seg.url;
const port = new URL(spec.setup.waitFor).port;
const up = spawn(process.execPath, [path.resolve(dir, spec.setup.upstream)], {stdio: 'inherit', env: {...process.env, PORT: port}});
const t0 = Date.now();
const stamp = () => `${((Date.now() - t0) / 1000).toFixed(1)}s`;
let browser, page, code = 0;
try {
  for (let i = 0; ; i++) {
    try { if ((await fetch(spec.setup.waitFor)).ok) break; } catch { /* not yet */ }
    if (up.exitCode !== null || up.signalCode) throw new Error(`the stage ended before it was ready (exit ${up.exitCode ?? up.signalCode})`);
    if (i > 1200) throw new Error('upstream never answered');
    await new Promise((r) => setTimeout(r, 500));
  }
  browser = await chromium.launch({args: ['--disable-gpu']});
  page = await (await browser.newContext({viewport})).newPage();
  // What the browser itself complains about: a blank frame has its reason here.
  page.on('pageerror', (e) => console.log(`[dry ${stamp()}] page error: ${String(e.stack || e).slice(0, 600)}`));
  page.on('console', (m) => { if (m.type() === 'error') console.log(`[dry ${stamp()}] console error: ${m.text().slice(0, 400)}`); });
  page.on('requestfailed', (r) => console.log(`[dry ${stamp()}] request failed: ${r.url()} ${r.failure()?.errorText}`));
  await page.goto(frameUrl);
  const contentFrame = seg.contentFrame || 'app';
  const cf = () => page.frames().find((f) => f.name() === contentFrame);
  const box = async (t) => {
    if (t && typeof t === 'object' && 'width' in t) return t;
    const loc = typeof t === 'string' ? cf().locator(t).first() : t;
    await loc.waitFor({state: 'visible', timeout: 15000});
    const b = await loc.boundingBox();
    if (!b) throw new Error('target not visible');
    return b;
  };
  const sayDurs = {};
  for (const l of spec.narration?.segments || []) sayDurs[l.id] = 0.2;
  let n = 0;
  const shot = (name) => page.screenshot({path: path.join(out, `${String(++n).padStart(2, '0')}-${name}.png`)});
  const noop = async () => {};
  const shots = [];
  const d = {
    page, cf, env: {}, uiZoom: 1, viewport,
    // A mark is a screenshot; a mark named probe-* also saves both frames' aria trees.
    mark: (m) => {
      console.log(`[dry ${stamp()}] mark ${m}`);
      shots.push(shot(`mark-${m}`));
      if (m.startsWith('probe')) shots.push(Promise.all(page.frames().filter((f) => f !== page.mainFrame()).map(async (f) =>
        fs.writeFileSync(path.join(out, `${m}.${f.name() || 'frame'}.aria.txt`), `${f.url()}\n` + await f.locator('body').ariaSnapshot().catch(() => '')))));
    },
    beat: () => {}, sfx: () => {},
    say(id, {wait = true} = {}) {
      if (!(id in sayDurs)) throw new Error(`d.say('${id}'): no such narration line`);
      console.log(`[dry ${stamp()}] say ${id}`);
      const p = shot(id).then(() => page.waitForTimeout(200));
      return wait ? p : Promise.resolve(p);
    },
    sleep: (ms) => page.waitForTimeout(ms), hold: (r, ms) => page.waitForTimeout(ms),
    waitFor: (fn, arg, {frame, ...o} = {}) => (frame && typeof frame === 'object' ? frame : cf()).waitForFunction(fn, arg, {polling: 100, ...o}),
    stage: noop, goto: (u) => page.goto(u), hideCursor: noop, box,
    // Like the recorder's: a point, or the centre of a target.
    async moveTo(x, y) {
      if (typeof x !== 'number') { const b = await box(x); [x, y] = [b.x + b.width / 2, b.y + b.height / 2]; }
      await page.mouse.move(x, y);
    },
    async click(t, opts = {}) {
      const b = await box(t);
      await page.mouse.click(b.x + b.width / 2 + (opts.dx || 0), b.y + b.height / 2 + (opts.dy || 0));
      await page.waitForTimeout(opts.after ?? 250);
    },
    async type(t, text, {delay = 38, ...opts} = {}) { await d.click(t, opts); await page.keyboard.type(text, {delay: 5}); },
    focus: async (t) => { await box(t); }, frame: async (ts) => { for (const t of [ts].flat()) await box(t); }, push: noop, unfocus: noop, label: async (t) => { await box(t); }, clearLabels: noop,
    badge: noop, unbadge: noop, hud: async (lines) => { console.log(`[dry ${stamp()}] hud: ${JSON.stringify(lines[lines.length - 1])}`); },
    unhud: noop, hudAppend: noop, term: noop, termLine: noop, unterm: noop, pill: noop, unpill: noop, score: noop,
    lane: noop, snapshot: async () => 'data:image/jpeg;base64,' + (await page.screenshot({type: 'jpeg'})).toString('base64'), wipe: noop, compare: noop, uncompare: noop,
    async drag(points) {
      const at = [];
      for (const p of points) { if (typeof p.x === 'number' && !('width' in p)) at.push(p); else { const b = await box(p); at.push({x: b.x + b.width / 2, y: b.y + b.height / 2}); } }
      await page.mouse.move(at[0].x, at[0].y);
      await page.mouse.down();
      for (const p of at.slice(1)) await page.mouse.move(p.x, p.y, {steps: 8});
      await page.mouse.up();
    },
  };
  const after = (process.env.DRY_AFTER || '').split(',').filter(Boolean);
  for (const [i, s] of segs.entries()) {
    if (i > 0) await page.goto(s.url);
    console.log(`[dry ${stamp()}] segment ${s.id}`);
    const mod = await import(pathToFileURL(path.resolve(dir, s.script)).href);
    if (mod.setup) d.prep = await mod.setup(d); // as the recorder does
    await mod.default(d);
    for (const a of after) {
      const r = await fetch(`${new URL(page.url()).origin}/__stage/${a}`, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: '{}'});
      console.log(`[dry ${stamp()}] after ${s.id} · ${a}: ${await r.text()}`);
    }
  }
  await Promise.all(shots);
  await shot("end");
  console.log(`[dry ${stamp()}] PASS ${demo}/${segId}`);
} catch (e) {
  code = 1;
  console.error(`[dry ${stamp()}] FAIL ${e.message.split('\n')[0]}`);
  if (page) {
    await page.screenshot({path: path.join(out, 'zz-failure.png')}).catch(() => {});
    const f = page.frames().find((fr) => fr.name() === (seg.contentFrame || 'app'));
    if (f) fs.writeFileSync(path.join(out, 'zz-failure.aria.txt'), await f.locator('body').ariaSnapshot().catch(() => ''));
    const s = page.frames().find((fr) => fr.name() === '__stage_side');
    if (s) fs.writeFileSync(path.join(out, 'zz-failure.side.aria.txt'), `${s.url()}\n` + await s.locator('body').ariaSnapshot().catch(() => ''));
  }
} finally {
  await browser?.close().catch(() => {});
  up.kill('SIGTERM');
  await new Promise((r) => setTimeout(r, 5000));
  process.exit(code);
}
