#!/usr/bin/env node
// Thin wrapper that points agnt's scripted demo engine at a BifrostQL demo
// under site/videos/demos/<name>/. The engine itself is not copied or edited:
// it is run from an agnt checkout (AGNT_ENGINE, default
// ~/work/core/agnt/site/screenshots/engine), which already accepts an
// absolute demo directory and writes into <demo>/out/. The settings all films
// share come from house.json (see spec.mjs).
//
//   node site/videos/agnt-engine.mjs voice   <name>              synthesize narration (MiniMax) into the demo's cache
//   node site/videos/agnt-engine.mjs render  <name> [engine flags] record + assemble (needs playwright: run on a runner)
//   node site/videos/agnt-engine.mjs publish <name> [posterSec]   copy out/<name>.webm to site/public/videos + poster
//
// Engine flags pass through: --assemble-only, --only=<seg>, --inspect[=<seg>].
// The MiniMax key: MINIMAX_API_KEY, or MINIMAX_AUTH_TOKEN (BeagleTerm's name for
// it) mapped to MINIMAX_API_KEY. It never enters argv, demo.json or a log.
// Remote renders go through site/videos/remote.sh, which runs `voice` here (so
// the key never leaves this machine) and `render` on build3.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {spawnSync, execFileSync} from 'node:child_process';
import {fileURLToPath, pathToFileURL} from 'node:url';
import {demoDir as dirOf, demoSpec, stageDemo} from './spec.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..', '..');
export const ENGINE = process.env.AGNT_ENGINE || path.join(os.homedir(), 'work', 'core', 'agnt', 'site', 'screenshots', 'engine');

const [cmd, name, ...rest] = process.argv.slice(2);
if (!cmd || !name) {
  console.error('usage: node site/videos/agnt-engine.mjs voice|render|publish <demo-name> [flags]');
  process.exit(2);
}
const demoDir = dirOf(name);
if (!fs.existsSync(path.join(demoDir, 'demo.json'))) {
  console.error(`no demo at ${demoDir}`);
  process.exit(2);
}
if (!fs.existsSync(path.join(ENGINE, 'demo.mjs'))) {
  console.error(`agnt engine not found at ${ENGINE} (set AGNT_ENGINE)`);
  process.exit(2);
}
// The engine's commit, for the log: remote.sh writes .agnt-sha into a pinned
// copy; a checkout reports its HEAD (and says when it has local changes).
const engineSha = (() => {
  const pin = path.join(ENGINE, '.agnt-sha');
  if (fs.existsSync(pin)) return fs.readFileSync(pin, 'utf8').trim();
  try {
    const head = execFileSync('git', ['-C', ENGINE, 'rev-parse', 'HEAD'], {encoding: 'utf8'}).trim();
    const dirty = execFileSync('git', ['-C', ENGINE, 'status', '--porcelain', '.'], {encoding: 'utf8'}).trim();
    return dirty ? `${head} + uncommitted changes (not pinned)` : head;
  } catch { return 'unknown (not a pinned copy or a git checkout)'; }
})();
if (cmd !== 'publish') console.log(`agnt engine ${engineSha} at ${ENGINE}`);

const env = {...process.env};
if (!env.MINIMAX_API_KEY && env.MINIMAX_AUTH_TOKEN) env.MINIMAX_API_KEY = env.MINIMAX_AUTH_TOKEN;

if (cmd === 'voice') {
  if (!env.MINIMAX_API_KEY) {
    console.error('MINIMAX_API_KEY is not set. Run under: beaglectl secret run MINIMAX_AUTH_TOKEN -- node site/videos/agnt-engine.mjs voice ' + name);
    process.exit(1);
  }
  process.env.MINIMAX_API_KEY = env.MINIMAX_API_KEY;
  const {synthNarration} = await import(pathToFileURL(path.join(ENGINE, 'lib', 'narration.mjs')).href);
  const spec = demoSpec(name);
  const workDir = path.join(demoDir, 'out', '.work');
  fs.mkdirSync(workDir, {recursive: true});
  const durs = synthNarration(spec, workDir);
  let total = 0;
  for (const [id, s] of Object.entries(durs)) {
    total += s;
    console.log(`${id.padEnd(6)} ${s.toFixed(2)}s  ${spec.narration.segments.find((l) => l.id === id).text}`);
  }
  console.log(`narration: ${Object.keys(durs).length} lines, ${total.toFixed(1)}s spoken`);
} else if (cmd === 'render') {
  // A render that only reuses cached takes needs no key; a cache-only
  // placeholder lets the engine's voice gate pass (a cache miss then fails
  // loud at the API instead of silently assembling without a voice).
  if (!env.MINIMAX_API_KEY) env.MINIMAX_API_KEY = 'cache-only';
  env.AGNT_DEMO_STRICT = env.AGNT_DEMO_STRICT ?? '1';
  const r = spawnSync(process.execPath, [path.join(ENGINE, 'demo.mjs'), stageDemo(name), ...rest], {stdio: 'inherit', env, cwd: path.dirname(ENGINE)});
  process.exit(r.status ?? 1);
} else if (cmd === 'publish') {
  const spec = demoSpec(name);
  const src = path.join(demoDir, 'out', `${spec.name}.webm`);
  if (!fs.existsSync(src)) {
    console.error(`no render at ${src}: render it first`);
    process.exit(1);
  }
  const dest = path.join(repo, 'site', 'public', 'videos');
  fs.mkdirSync(dest, {recursive: true});
  fs.copyFileSync(src, path.join(dest, `${name}.webm`));
  const vtt = path.join(demoDir, 'out', `${spec.name}.vtt`);
  if (fs.existsSync(vtt)) fs.copyFileSync(vtt, path.join(dest, `${name}.vtt`));
  const at = rest[0] ?? spec.posterAt ?? 2;
  execFileSync('ffmpeg', ['-v', 'error', '-y', '-ss', String(at), '-i', src, '-frames:v', '1', '-vf', 'scale=960:-1',
    path.join(dest, `${name}-poster.png`)], {stdio: 'inherit'});
  console.log(`published site/public/videos/${name}.webm (+ poster at ${at}s)`);
  console.log(`embed: <DemoVideo scene="${name}" title="…" description="…" />`);
} else {
  console.error(`unknown command ${cmd}`);
  process.exit(2);
}
