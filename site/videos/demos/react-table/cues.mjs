// When the voice says a word, estimated from the line's own text and scaled to
// the spoken line's real length once it exists (a render), so a reworded line
// keeps its cues. 60 ms a character is what the films' voice speaks at.
//
//   const cue = cuesOf('n2', d.sayDurs?.n2);
//   cue(/retries/i)   // ms after the line starts
//
// Each call looks after the last word found, so the order of the calls is the
// order on screen. A word that isn't in the line stops the take.
import fs from 'node:fs';

const MS = 60;
const lines = JSON.parse(fs.readFileSync(new URL('./demo.json', import.meta.url), 'utf8')).narration.segments;
const ms = (text) => [...text.matchAll(/<#([\d.]+)#>/g)].reduce((sum, m) => sum + m[1] * 1000, 0) + text.replace(/<#[\d.]+#>/g, '').length * MS;

export function cuesOf(id, seconds) {
  const {text} = lines.find((l) => l.id === id);
  const scale = seconds > 1 ? (seconds * 1000) / ms(text) : 1;
  let from = 0;
  return (word) => {
    const found = text.slice(from).search(word);
    if (found < 0) throw new Error(`cue ${id}: no ${word} in the rest of the line`);
    const i = from + found;
    from = i + 1;
    return Math.max(0, Math.round(ms(text.slice(0, i)) * scale) - 150);
  };
}
