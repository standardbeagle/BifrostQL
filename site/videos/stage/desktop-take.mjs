// The take's half of desktop-film.mjs: the helpers every film of the desktop
// app needs, on the engine driver `d`.
//
//   export const setup = desktopSetup;
//   export default async function run(d) {
//     const {side, line, pane, pick, cut, must, sql, download} = desktopTake(d, import.meta.url);
//
// `line(id)` starts a narration line; `at(phrase)` waits until the voice is
// about to say the phrase, so an action lands on its own words.
import fs from 'node:fs';
import {stageClient, sideFrame} from './take.mjs';

export const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };

// Off camera: the app in the light theme, connected and showing its panes.
export async function desktopSetup(d) {
  let side;
  for (let i = 0; i < 300 && !(side = sideFrame(d))?.url().startsWith('http'); i++) await d.sleep(100);
  must(side, 'the app frame loaded');
  const light = side.getByRole('radio', {name: 'Light'});
  await light.waitFor({state: 'attached', timeout: 30000});
  await light.evaluate((b) => b.click());
  await side.getByRole('group', {name: 'Editor pane'}).waitFor({timeout: 30000});
}

// The opening move: close on what the first line is about, then slowly out to
// the whole window, so no film opens on a still. Resolves when it is over.
export async function openOn(d, target, ms = 3600) {
  await d.stage();
  const b = await d.box(target);
  const w = 1140, h = 641, clamp = (v, max) => Math.max(0, Math.min(v, max));
  // A target wider than the frame opens at its left edge, where its text starts.
  const left = b.width > w ? b.x - 24 : b.x + b.width / 2 - w / 2;
  const from = {x: clamp(left, 1920 - w), y: clamp(b.y + b.height / 2 - h / 2, 1080 - h), width: w, height: h};
  return {done: d.push({x: 0, y: 0, width: 1920, height: 1080}, {from, ms, scale: 1})};
}

export function desktopTake(d, segmentUrl) {
  const spec = JSON.parse(fs.readFileSync(new URL('../demo.json', segmentUrl), 'utf8'));
  const text = Object.fromEntries(spec.narration.segments.map((l) => [l.id, l.text]));
  const stage = stageClient(d);
  const side = sideFrame(d);
  const line = (id) => {
    const start = Date.now(), ms = (d.sayDurs?.[id] ?? 0) * 1000;
    const done = d.say(id, {wait: false});
    const at = async (phrase) => {
      const i = text[id].indexOf(phrase);
      must(i >= 0, `line ${id} says "${phrase}"`);
      const left = start + ms * i / text[id].length - 250 - Date.now();
      if (left > 0) await d.sleep(left);
      // The voice never waits for the screen: a result it names belongs in a line of its own.
      else if (ms > 1000 && left < -900) console.warn(`  LATE ${id} "${phrase}": the screen is ${(-left / 1000).toFixed(1)}s behind the voice`);
    };
    return {done, at};
  };
  // Change the app behind a still of the current frame.
  const cut = async (change) => {
    await d.unfocus({ms: 250});
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.clearLabels();
    try { await change(); } finally { await d.sleep(250); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(180); }
  };
  // A native <select> opens no popup on camera: the cursor goes to it, a click sounds, the value is set.
  const pick = async (sel, option, after = 350) => {
    const b = await d.box(sel);
    await d.moveTo(b.x + b.width / 2, b.y + b.height / 2, {ms: 350});
    d.sfx('click');
    await sel.selectOption(option);
    await d.sleep(after);
  };
  const paneButton = (name) => side.getByRole('group', {name: 'Editor pane'}).getByRole('button', {name, exact: true});
  const pane = (name) => d.click(paneButton(name), {after: 400});
  const sql = async (query) => (await stage.act('sql-rows', {sql: query})).rows;
  // Click a button that downloads a file, and answer the file.
  const download = async (button) => {
    const [file] = await Promise.all([d.page.waitForEvent('download', {timeout: 15000}), d.click(button, {after: 200})]);
    return {name: file.suggestedFilename(), text: fs.readFileSync(await file.path(), 'utf8')};
  };
  return {stage, side, line, cut, pick, pane, paneButton, sql, download, must};
}
