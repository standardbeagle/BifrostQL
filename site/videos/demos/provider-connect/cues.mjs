// When the voice says a word, estimated from the line's own text, so a reworded
// line keeps its cues. 60 ms a character is about what the films' voice speaks at; with `seconds`, the
// line's real length, the words are spread over that.
//
//   const cue = cuesOf('n2');
//   cue(/queue/i, 0.8)   // ms after the line starts; 0.8 of the line when the word isn't in it
//
// Each call looks after the last word found, so the order of the calls is the order on screen;
// {anywhere: true} looks in the whole line.
import fs from 'node:fs';

const MS = 60;
const lines = JSON.parse(fs.readFileSync(new URL('./demo.json', import.meta.url), 'utf8')).narration.segments;
const ms = (text) => [...text.matchAll(/<#([\d.]+)#>/g)].reduce((sum, m) => sum + m[1] * 1000, 0) + text.replace(/<#[\d.]+#>/g, '').length * MS;

export function cuesOf(id, seconds) {
  const {text} = lines.find((l) => l.id === id);
  const pace = seconds ? seconds * 1000 / ms(text) : 1;
  let from = 0;
  return (word, fraction, {anywhere = false} = {}) => {
    const found = text.slice(anywhere ? 0 : from).search(word);
    if (found < 0) { console.log(`  cue ${id}: no ${word} in the line, at ${fraction} of it`); return Math.round(ms(text) * pace * fraction); }
    const i = (anywhere ? 0 : from) + found;
    from = i + 1;
    return Math.max(0, Math.round(ms(text.slice(0, i)) * pace) - 150);
  };
}
