// Cues taken from the words, for a demo's browser segment:
//
//   const {line, cut, must} = spoken(d, import.meta.url);
//   const n1 = line('n1');                // the voice starts
//   await n1.at('the 101st trip');        // it is about to say this
//   await n1.done;                        // it has finished
//
// A phrase the line doesn't hold stops the take, so a changed script never
// leaves an action on the wrong words.
import fs from 'node:fs';
import {stageClient} from './take.mjs';

export function spoken(d, segmentUrl) {
  const spec = JSON.parse(fs.readFileSync(new URL('../demo.json', segmentUrl), 'utf8'));
  const text = Object.fromEntries(spec.narration.segments.map((l) => [l.id, l.text.replace(/\s*<#[\d.]+#>\s*/g, ' ')]));
  const stage = stageClient(d);
  const must = (cond, what) => { if (!cond) throw new Error(`take: ${what}`); };
  const line = (id) => {
    const start = Date.now(), ms = (d.sayDurs?.[id] ?? 0) * 1000;
    const done = d.say(id, {wait: false});
    const at = async (phrase, lead = 250) => {
      const i = text[id].indexOf(phrase);
      must(i >= 0, `line ${id} says "${phrase}"`);
      const left = start + ms * i / text[id].length - lead - Date.now();
      if (left > 0) await d.sleep(left);
      else if (ms > 1000 && left < -900) console.warn(`  LATE ${id} "${phrase}": the picture is ${(-left / 1000).toFixed(1)} s behind the voice`);
    };
    return {done, at};
  };
  // A change of picture behind a still of the last one.
  const cut = async (change) => {
    await d.page.evaluate((s) => window.__stage.cover(s), await d.snapshot());
    await d.unfocus({ms: 0});
    await d.clearLabels();
    await d.hideCursor();
    try { await change(); } finally { await d.sleep(150); await d.page.evaluate(() => window.__stage.uncover()); await d.sleep(260); }
  };
  return {stage, line, cut, must};
}
