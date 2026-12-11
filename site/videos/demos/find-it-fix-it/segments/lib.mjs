// Shared beats for the find-it-fix-it takes.
//
// The frame page holds two iframes: #main (the bug hunt's board, or the SQL
// console) and #side (one of the four desktop UIs, full frame). A finding is
// shown on the before build's UI, then on the after build's, by pointing #side
// at the other UI under a still of the current frame, so no load is on camera.
// The console joins on the left to read the stored value with sqlcmd or psql.
//
// Every claim a take makes is checked there: the take throws when the UI or
// the database does not show what the narration says.
import {stageClient, showMain, sideFrame} from '../../../stage/take.mjs';

export const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

export async function open(d) {
  const stage = stageClient(d);
  const st = await stage.state();
  const t = {d, stage, st, base: stage.base};
  t.S = () => sideFrame(d);
  t.url = (build, engine, p = '/') => `${st.ui[engine][build]}${p}`;
  t.act = (name, body) => stage.act(name, body);
  t.sql = (engine, sql) => stage.act('sql', {engine, sql});
  t.rows = async (engine, sql) => (await stage.act(engine === 'postgres' ? 'sql-rows-pg' : 'sql-rows', {sql})).rows;

  // Hold a still over the frame while `change` runs (a navigation, a layout
  // switch). {build}: the pill is the engine's overlay, above the still, so it
  // comes off before the still is taken and the new one goes on only once the
  // new picture shows. No frame carries the other build's pill.
  t.cut = async (change, {build} = {}) => {
    if (build) { await d.unpill(); await d.sleep(120); }
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    await d.unbadge();
    try {
      await change();
    } finally {
      await d.sleep(150);
      await d.page.evaluate(() => window.__stage.uncover());
      await d.sleep(260);
    }
    if (build) await t.build(build);
  };

  // Point the side iframe at a UI page and wait for `ready` (a selector in it).
  t.load = async (url, ready) => {
    const cur = t.S()?.url() || '';
    if (cur === url) await t.S().evaluate(() => location.reload());
    else await d.page.evaluate((u) => window.__stage.side(u), url);
    for (let i = 0; i < 300; i++) {
      const f = t.S();
      if (f && f.url().startsWith(url)) break;
      await d.sleep(100);
    }
    await t.S().waitForSelector(ready, {timeout: 30000});
    await d.sleep(500);
  };
  // The side UI alone, full frame, on `url`. The frame goes solo before the
  // load, under the cover: an off-screen cross-origin iframe is throttled by
  // Chrome and its grid never finishes loading.
  t.show = async (url, ready, {build} = {}) => t.cut(async () => {
    await d.page.evaluate(() => window.__stage.solo());
    await t.load(url, ready);
    await d.stage();
  }, {build});

  // Which build is on screen.
  t.build = async (which) => {
    await d.unpill(); // a new pill, not a recoloured one: no frame shows BEFORE in AFTER's colour
    await d.sleep(80);
    if (which === 'before') await d.pill(`BEFORE · ${st.builds.before}`, {tone: 'bad'});
    else await d.pill('AFTER · fixed', {tone: 'good'});
  };

  // The console on the left, reading the database itself.
  t.proof = async (engine, sql, hero, {frac = 0.4} = {}) => {
    const title = engine === 'postgres' ? `psql · ${st.dbs.postgres}` : `sqlcmd · ${st.dbs.sqlserver}`;
    await t.cut(async () => {
      if (!d.cf().url().endsWith('/console')) await showMain(d, `${t.base}/console`, () => typeof window.consoleSet === 'function', {cover: false});
      await d.cf().evaluate((c) => window.consoleSet(c), {title, endpoint: engine === 'postgres' ? 'psql' : 'sqlcmd',
        action: engine === 'postgres' ? 'sql-rows-pg' : 'sql-rows', request: sql, hero});
      await d.page.evaluate((f) => window.__stage.split(undefined, f), frac);
      await d.stage();
      await d.sleep(300);
    });
    const n = await d.cf().evaluate(() => window.consoleRuns || 0);
    await d.click(d.cf().getByRole('button', {name: /^Run/}), {after: 150});
    await d.cf().waitForFunction((k) => window.consoleRuns === k + 1, n, {timeout: 30000});
    await t.park();
    return d.cf().evaluate(() => window.consoleLast);
  };
  t.solo = () => t.cut(async () => { await d.page.evaluate(() => window.__stage.solo()); await d.stage(); });

  // The board, full frame, with these findings lifted.
  t.board = async (ids, {cover = true} = {}) => {
    const go = async () => {
      if (!d.cf().url().endsWith('/board')) await showMain(d, `${t.base}/board`, () => !!window.board, {cover: false});
      await d.page.evaluate(() => window.__stage.unsplit());
      await d.cf().evaluate((x) => window.board.pick(x), ids);
      await d.stage();
    };
    if (cover) await t.cut(go); else await go();
  };

  // The finding on screen (top) and, once fixed, its cause (bottom). The
  // commits are every commit in the before..after log that names the
  // findings (db/findings.json), the same list the board shows.
  t.finding = (id, title) => d.badge(id, title, {tone: 'bad', mode: 'stamp', at: 'top', holdMs: 2600, sfx: false});
  // The cause itself is the big line; detail and commits below it. At the top,
  // so it never covers the proved value (framed mid-screen, or low in the console).
  t.cause = async (ids, cause, detail) => {
    const commits = [...new Set([].concat(...[].concat(ids).map((id) => st.findings.byId[id].fix)))];
    must(commits.length > 0, `a fix commit for ${ids}`);
    await d.badge(cause, `${detail} · fixed in ${commits.join(' · ')}`, {tone: 'good', mode: 'stamp', at: 'top', holdMs: 5200, sfx: false});
    await d.sleep(900);
  };

  // An off-camera control press (pane switches under the cover). Playwright's
  // own click hit-tests through the engine's zoom on the side frame and can land
  // on the header bar; a DOM press needs no pointer. Focus and mousedown too:
  // Radix tabs switch on those, not on click.
  t.press = (loc) => loc.evaluate((e) => {
    e.focus();
    e.dispatchEvent(new MouseEvent('mousedown', {bubbles: true, cancelable: true, button: 0}));
    e.click();
  });

  t.park = async () => {
    const vp = d.page.viewportSize();
    await d.moveTo(vp.width - 40, vp.height - 40, {ms: 250});
    await d.hideCursor();
  };
  // Hover a row so its hover actions show, then click one of them.
  t.rowAction = async (row, name) => {
    const b = d.onCamera ? await d.onCamera(row) : await d.box(row);
    await d.moveTo(b.x + b.width * 0.6, b.y + b.height / 2, {ms: 400});
    await d.sleep(250);
    await d.click(t.S().getByRole('button', {name}).first(), {after: 300});
  };
  // Replace a text field's value, typed on camera.
  t.retype = async (field, text) => {
    await d.click(field, {after: 100});
    await d.page.keyboard.press('ControlOrMeta+A');
    await d.page.keyboard.type(text, {delay: 30});
  };
  return t;
}
