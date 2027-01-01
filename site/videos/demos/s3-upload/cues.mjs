// When the voice says a word, estimated from the line's own text, so a reworded
// line keeps its cues. Given how long the line really lasts, the words are spread over that;
// without it (the dry run) a character takes 60 ms, as the films' voice speaks. A digit
// counts as the four or so letters it is read as, a dot inside a name as its word.
//
//   const cue = cuesOf('n2', seconds);
//   cue.lasts            // ms the line lasts
//   cue(/queue/i, 0.8)   // ms after the line starts; 0.8 of the line when the word isn't in it
//
// Each call looks after the last word found, so the order of the calls is the order on screen;
// {anywhere: true} looks in the whole line.
import fs from 'node:fs';

const MS = 60;
const lines = JSON.parse(fs.readFileSync(new URL('./demo.json', import.meta.url), 'utf8')).narration.segments;
const ms = (text) => [...text.matchAll(/<#([\d.]+)#>/g)].reduce((sum, m) => sum + m[1] * 1000, 0) + text.replace(/<#[\d.]+#>/g, '').replace(/\d/g, '$&---').replace(/\.(?=\w)/g, '.---').length * MS;

export function cuesOf(id, seconds) {
  const {text} = lines.find((l) => l.id === id);
  const length = seconds ? seconds * 1000 : ms(text), pace = length / ms(text);
  let from = 0;
  const cue = (word, fraction, {anywhere = false} = {}) => {
    const found = text.slice(anywhere ? 0 : from).search(word);
    if (found < 0) { console.log(`  cue ${id}: no ${word} in the line, at ${fraction} of it`); return Math.round(length * fraction); }
    const i = (anywhere ? 0 : from) + found;
    from = i + 1;
    return Math.max(0, Math.round(ms(text.slice(0, i)) * pace) - 150);
  };
  return Object.assign(cue, {lasts: length});
}
