// Helpers for a demo's browser segment (the agnt engine driver `d`) on the
// Bifrost stage's frame page.
//
//   import {stageClient, sideFrame, Lane} from '../../../stage/take.mjs';
//   const stage = stageClient(d);              // the upstream's control channel
//   const r = await stage.act('start-ui');     // POST /__stage/start-ui
//   const s = await stage.state();             // GET /__stage/state
//   await showMain(d, url, ready)              // point the content frame at an app
//   await split(d, url, 0.5) / unsplit(d)      // second app on the right
//   const side = sideFrame(d)                  // that app's Playwright Frame
//
// The lane log (Lane) is the coding assistant's session: every line it shows
// must be a real step the take performed (a stage action, a file written, a
// command's real output). Its title names what it is (Terminal by default),
// without harness words such as "scripted" or "test".

// A film starts work it awaits later (narration with {wait: false}, a camera
// move, a stage action) and goes on. When the film throws in between, the
// engine closes the browser, the pending work rejects ("Target page ... has
// been closed") with nothing awaiting it yet, and Node's unhandled-rejection
// crash ends the process before the film's own error is printed: the take
// reports the symptom, never the cause. Every such promise gets a no-op
// handler here, so it still rejects for whoever awaits it, and the film's
// first error is the one the engine reports.
const quiet = (p) => { if (p && typeof p.catch === 'function') p.catch(() => {}); return p; };
const settled = new WeakSet();
function guardDriver(d) {
  if (settled.has(d)) return;
  settled.add(d);
  for (const k of ['say', 'push', 'frame', 'badge', 'click', 'unfocus', 'hold']) {
    if (typeof d[k] !== 'function') continue;
    const f = d[k].bind(d);
    d[k] = (...a) => quiet(f(...a));
  }
}

export const stageClient = (d) => {
  guardDriver(d);
  const base = new URL(d.page.url()).origin;
  return {
    base,
    act(name, body = {}) {
      return quiet((async () => {
        const r = await fetch(`${base}/__stage/${name}`, {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)});
        const json = await r.json();
        if (!r.ok || json.error) throw new Error(`stage action ${name} failed: ${json.error || r.status}`);
        return json;
      })());
    },
    async state() { return (await fetch(`${base}/__stage/state`)).json(); },
    async log(id, n = 5) { return (await fetch(`${base}/__stage/log?id=${encodeURIComponent(id)}&n=${n}`)).json(); },
  };
};

// Point the content frame (the stage's `app` iframe) at a URL and
// wait for `ready` (a function evaluated in that frame) to hold.
// {cover: true} (default) holds a still of the current frame over the apps
// until `ready` holds, so the load never shows a blank frame on camera.
// Showing the URL already shown leaves the page as it is; `reload: true`
// reloads it (its `ready` must tell the new content from the old).
export async function showMain(d, url, ready, {timeout = 30000, cover = true, reload = false} = {}) {
  if (cover) {
    const still = await d.snapshot();
    await d.page.evaluate((s) => window.__stage.cover(s), still);
  }
  try {
    await navigateMain(d, url, ready, timeout, reload);
  } finally {
    if (cover) { await d.page.evaluate(() => window.__stage.uncover()); await d.page.waitForTimeout(280); }
  }
}

async function navigateMain(d, url, ready, timeout, reload) {
  await d.page.evaluate(([u, r]) => window.__stage.show(u, r), [url, reload]);
  await d.page.waitForTimeout(300);
  await d.page.waitForFunction((u) => {
    const f = document.getElementById('main');
    return f && f.contentWindow && f.getAttribute('src') === u;
  }, url);
  const deadline = Date.now() + timeout;
  for (;;) {
    try {
      const f = d.cf();
      if (f.url().startsWith(url.replace(/\/$/, '')) && (!ready || await f.evaluate(ready).catch(() => false))) break;
    } catch { /* frame swapping */ }
    if (Date.now() > deadline) {
      let seen = '';
      try { seen = `${d.cf().url()} :: ${(await d.cf().locator('body').innerText()).slice(0, 300).replace(/\s+/g, ' ')}`; } catch { /* no frame */ }
      throw new Error(`showMain: ${url} not ready within ${timeout} ms (frame: ${seen})`);
    }
    await d.page.waitForTimeout(150);
  }
  await d.stage(); // re-apply zoom and the stage overlays after navigation
}

// preloadSide: load the side app off screen (drive it with raw Playwright,
// not d.click: it is off camera); split() then reveals it ready.
export async function preloadSide(d, url, frac = 0.5) { await d.page.evaluate(([u, f]) => window.__stage.preload(u, f), [url, frac]); }
export async function split(d, url, frac = 0.5) { await d.page.evaluate(([u, f]) => window.__stage.split(u, f), [url, frac]); }
export async function unsplit(d) { await d.page.evaluate(() => window.__stage.unsplit()); }
// A rectangle in the page's own CSS px (1280 wide), as it lies on the film now.
// d.frame and d.push take a plain rectangle in film px (1920 wide, uiZoom
// applied) and read it through the current camera; this converts both.
export const onPage = (d, r) => {
  const z = d.uiZoom || 1;
  const {s, tx, ty} = d.cam || {s: 1, tx: 0, ty: 0};
  return {x: r.x * z * s + tx, y: r.y * z * s + ty, width: r.width * z * s, height: r.height * z * s};
};
export const sideFrame = (d) => d.page.frames().find((f) => f.name() === '__stage_side');

// The assistant's session log in the engine's lane. Lines stack; the lane
// keeps the newest `maxLines`.
export class Lane {
  constructor(d, {title = 'Terminal', maxLines = 22} = {}) {
    this.d = d; this.lines = []; this.opts = {pos: 'lane', title, maxLines};
  }
  // open(w) narrows the app and redraws the log; close() hides the log and
  // gives the app the full frame (d.lane(0) also removes the log).
  async open(w = 640) { this.w = w; await this.d.lane(w); if (this.lines.length) await this.d.hud(this.lines, this.opts); }
  async close() { await this.d.lane(0); this.w = 0; }
  async show(...ls) { this.lines.push(...ls); await this.d.hud(this.lines, this.opts); }
  user(s) { return this.show({t: 'user', s}); }
  call(s) { return this.show({t: 'call', s}); }
  out(s) { return this.show({t: 'out', s}); }
  ok(s) { return this.show({t: 'ok', s}); }
  gap() { return this.show({t: 'note', s: ''}); }
  async clear() { this.lines = []; }
}

// Format milliseconds the way the narration says them: 2.4 s.
export const secs = (ms) => `${(ms / 1000).toFixed(1)} s`;

// Double-click a target with the visible cursor and a press ring (the engine
// has d.click only): the desktop UI's grid edits a cell on double-click.
export async function dblclick(d, target) {
  const b = d.onCamera ? await d.onCamera(target) : await d.box(target);
  const x = b.x + b.width / 2, y = b.y + b.height / 2;
  await d.moveTo(x, y, {ms: 450});
  await d.page.evaluate(() => window.__agntStage?.press());
  d.sfx('click');
  await d.page.mouse.dblclick(x, y);
}

// The request console (console-page.mjs) in any frame: set a request, press its
// Run on camera or off it, and get the answer the page shows.
export function consoleIn(d, frame) {
  const ready = () => frame().waitForFunction(() => typeof window.consoleSet === 'function', null, {timeout: 20000});
  const answered = async (n) => {
    await frame().waitForFunction((k) => window.consoleRuns > k, n, {timeout: 20000});
    return frame().evaluate(() => window.consoleLast);
  };
  const runs = () => frame().evaluate(() => window.consoleRuns);
  return {
    ready,
    set: async (c) => { await ready(); await frame().evaluate((x) => window.consoleSet(x), c); },
    // The film's first picture. `first` belongs in the take's exported setup(),
    // which the engine cuts from the recording: it asks the first request and
    // goes close on the answer, and returns it (the take reads it as d.prep).
    // `open` is the take's first move: out to `target`, or to the whole page,
    // while the script goes on. So the film starts on a full, moving picture.
    first: async (c, {width = 840} = {}) => {
      await ready();
      await d.stage();
      await d.hideCursor();
      await frame().evaluate((x) => window.consoleSet(x), c);
      const n = await runs();
      await frame().evaluate(() => document.getElementById('run').click());
      const answer = await answered(n);
      await d.frame([{x: 0, y: 0, width, height: width * 9 / 16}], {pad: 0, max: 3, ms: 0});
      // Drawn once before it returns: a move set before that starts nowhere, and the film opens still.
      await d.page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
      return answer;
    },
    open: (target, {ms = 3200, pad = 60, max = 1.5} = {}) => (target ? d.frame([target], {pad, max, ms, wait: false}) : d.frame([onPage(d, {x: 0, y: 0, width: 1920, height: 1080})], {pad: 0, scale: 1, ms, wait: false})),
    run: async () => { const n = await runs(); await frame().evaluate(() => document.getElementById('run').click()); return answered(n); },
    click: async () => { const n = await runs(); await d.click(frame().getByRole('button', {name: /^Run/}), {after: 150}); await d.hideCursor(); return answered(n); },
    checked: () => frame().evaluate(() => window.consoleCheck),
  };
}

// A hard cut: a still covers the apps while `change` runs, then lifts.
export async function cut(d, change) {
  await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
  await d.unfocus({ms: 0});
  try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
}

// A line of narration and its clock: `at(ms)` waits until that long after it began.
export function beat(d, id) {
  const start = Date.now();
  return {said: d.say(id, {wait: false}), at: (ms) => d.sleep(Math.max(0, ms - (Date.now() - start)))};
}

// The side pane's frame, once it is there.
export async function waitSide(d) {
  for (let i = 0; i < 200; i++) { const f = sideFrame(d); if (f) return f; await d.sleep(100); }
  throw new Error('take: side frame never loaded');
}

// The left `width` px of a page-wide row or field, as a camera target: a close-up
// on the whole of it centres, and cuts off the words the row starts with.
export async function startOf(d, target, width = 760) {
  const b = await d.box(target);
  return {...b, width: Math.min(b.width, width)};
}
