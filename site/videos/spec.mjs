// A demo's full spec: the house settings every film shares (house.json) with
// the demo's own demo.json merged over them. Objects merge key by key and the
// demo wins; anything else, arrays included, is the demo's. house.json's
// `endCard` fills in the segment with the same id (card-outro).
import fs from 'node:fs';
import path from 'node:path';
import {fileURLToPath} from 'node:url';

const videos = path.dirname(fileURLToPath(import.meta.url));
const readJSON = (file) => JSON.parse(fs.readFileSync(file, 'utf8'));
const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
const merge = (base, over) => {
  if (!isObject(base) || !isObject(over)) return over;
  const out = {...base};
  for (const [k, v] of Object.entries(over)) out[k] = k in base ? merge(base[k], v) : v;
  return out;
};

export const demoDir = (name) => path.join(videos, 'demos', name);

export function demoSpec(name) {
  const {endCard, ...house} = readJSON(path.join(videos, 'house.json'));
  const spec = merge(house, readJSON(path.join(demoDir(name), 'demo.json')));
  spec.segments = spec.segments.map((s) => (s.id === endCard.id ? merge(endCard, s) : s));
  return spec;
}

// The engine reads <dir>/demo.json, so it gets a directory that holds the full
// spec and links to everything else of the demo (out/ included, so takes and
// caches stay in the demo). It sits as deep as demos/<name>, which keeps
// relative paths in the spec, such as brand.image, valid.
export function stageDemo(name) {
  const dir = demoDir(name);
  const staged = path.join(videos, '.staged', name);
  fs.mkdirSync(path.join(dir, 'out'), {recursive: true});
  fs.rmSync(staged, {recursive: true, force: true});
  fs.mkdirSync(staged, {recursive: true});
  for (const f of fs.readdirSync(dir)) {
    if (f !== 'demo.json') fs.symlinkSync(path.join(dir, f), path.join(staged, f));
  }
  fs.writeFileSync(path.join(staged, 'demo.json'), `${JSON.stringify(demoSpec(name), null, 2)}\n`);
  return staged;
}
