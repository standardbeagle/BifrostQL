#!/usr/bin/env node
// Fails when a command runs a pnpm workspace package before the packages it
// imports through `workspace:` have been built.
//
// Every workspace library publishes from dist/ (package.json main/types point
// there), so a consumer's tsc, vite, vitest or dev server reads its
// dependencies' dist/. A command that runs a consumer without first building
// those dependencies passes on a warm checkout (stale dist from an earlier
// build) and fails on a clean one, or silently ships the stale code. The
// edit-db move hit exactly this: build-ui-spa.sh selected edit-db's DEPENDENTS
// (`...pkg`) instead of its dependencies, react was never built, and only an
// E2E run noticed.
//
// The check reads every place a command is written down (shell scripts,
// workflows, root package.json scripts, and the READMEs/steering docs/site
// pages people copy commands from) and, for each pnpm invocation that runs a
// script of a package with workspace dependencies, demands that an earlier
// command in the same scope builds that package's whole dependency closure
// topologically:
//
//   pnpm --filter "<pkg>^..." build     its dependencies
//   pnpm --filter "<pkg>..." build      its dependencies, then itself
//   pnpm -r [--sort] build              everything
//   scripts/build-ui-spa.sh             the desktop SPA and its dependencies
//
// Scope: a workflow job, a shell script, a package.json script (with
// `pnpm <root-script>` expanded), or a Markdown file.
//
//   node scripts/check-workspace-build-order.mjs           check the repo
//   node scripts/check-workspace-build-order.mjs --self-test
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, readdirSync, statSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

// How many invocations of a package with workspace deps were checked. A
// parser that silently stops recognising commands would pass every file, so
// the repo check demands a floor (see MIN_CHECKED).
let checkedInvocations = 0;
const MIN_CHECKED = 20;

// Scripts that never read a dependency's dist.
// scripts/build-ui-spa.sh builds this package and its dependency closure.
const SPA_DIR = 'src/BifrostQL.UI/frontend';

const SCRIPTS_WITHOUT_DEPS = new Set(['format', 'format:fix', 'install:browsers']);

// ---------------------------------------------------------------- workspace

export function loadWorkspace(root) {
  const yaml = readFileSync(path.join(root, 'pnpm-workspace.yaml'), 'utf8');
  const globs = [];
  let inPackages = false;
  for (const line of yaml.split(/\r?\n/)) {
    if (/^packages:\s*$/.test(line)) { inPackages = true; continue; }
    if (inPackages) {
      const m = /^\s+-\s+['"]?([^'"#\s]+)['"]?/.exec(line);
      if (m) globs.push(m[1]);
      else if (/^\S/.test(line)) inPackages = false;
    }
  }
  const dirs = [root];
  for (const g of globs) {
    if (g.endsWith('/*')) {
      const base = path.join(root, g.slice(0, -2));
      if (!existsSync(base)) continue;
      for (const e of readdirSync(base)) {
        const d = path.join(base, e);
        if (statSync(d).isDirectory() && existsSync(path.join(d, 'package.json'))) dirs.push(d);
      }
    } else if (existsSync(path.join(root, g, 'package.json'))) {
      dirs.push(path.join(root, g));
    }
  }
  const byName = new Map();
  for (const dir of dirs) {
    const pkg = JSON.parse(readFileSync(path.join(dir, 'package.json'), 'utf8'));
    const ws = new Set();
    for (const field of ['dependencies', 'devDependencies', 'peerDependencies', 'optionalDependencies']) {
      for (const [name, spec] of Object.entries(pkg[field] ?? {})) {
        if (String(spec).startsWith('workspace:')) ws.add(name);
      }
    }
    byName.set(pkg.name, { name: pkg.name, dir: path.relative(root, dir) || '.', direct: ws, scripts: pkg.scripts ?? {} });
  }
  for (const p of byName.values()) {
    const closure = new Set();
    const stack = [...p.direct];
    while (stack.length) {
      const n = stack.pop();
      if (closure.has(n) || !byName.has(n)) continue;
      closure.add(n);
      stack.push(...byName.get(n).direct);
    }
    p.closure = closure;
  }
  const byDir = new Map([...byName.values()].map((p) => [p.dir, p]));
  return { byName, byDir, all: new Set(byName.keys()) };
}

// ---------------------------------------------------------------- parsing

function unquote(s) {
  return s.replace(/^["']|["']$/g, '');
}

function tokenize(cmd) {
  return (cmd.match(/"[^"]*"|'[^']*'|\S+/g) ?? []).map(unquote);
}

// Resolve a --dir / cd argument to a workspace dir (repo-relative).
function resolveDir(arg, cwd) {
  const raw = unquote(arg);
  // The repo-root variables the scripts use: a path under one is repo-relative.
  const rootRe = /^(\$\{?(SCRIPT_DIR|REPO_ROOT|ROOT|GITHUB_WORKSPACE)\}?|\$\(git rev-parse --show-toplevel\))\/?/;
  if (rootRe.test(raw)) cwd = '.';
  const a = raw.replace(rootRe, '');
  if (a === '' || a === '.') return cwd;
  if (path.isAbsolute(a)) return null;
  return path.normalize(path.join(cwd, a)).replace(/\/$/, '') || '.';
}

// Splits a command line into the segments a shell runs in order.
function segments(line) {
  return line.split(/&&|\|\||;|\|/).map((s) => s.trim()).filter(Boolean);
}

// Parses one pnpm segment. Returns { targets: [pkgName], script, provides: Set } or null.
export function parsePnpm(segment, ctx, ws) {
  const toks = tokenize(segment);
  const at = toks.indexOf('pnpm');
  // Only `pnpm ...` at the start of a segment, allowing VAR=value prefixes.
  if (at < 0 || !toks.slice(0, at).every((t) => /^[A-Z_][A-Z0-9_]*=/.test(t))) return null;
  let dir = null;
  const filters = [];
  let recursive = false;
  let i = at + 1;
  const rest = [];
  for (; i < toks.length; i++) {
    const t = toks[i];
    if (t === '--dir' || t === '-C') { dir = toks[++i]; continue; }
    if (t.startsWith('--dir=')) { dir = t.slice(6); continue; }
    if (t === '--filter' || t === '-F') { filters.push(toks[++i]); continue; }
    if (t.startsWith('--filter=')) { filters.push(t.slice(9)); continue; }
    if (t === '-r' || t === '--recursive') { recursive = true; continue; }
    if (t.startsWith('-')) continue;
    rest.push(...toks.slice(i));
    break;
  }
  if (rest.length === 0) return null;
  let script = rest[0];
  if (script === 'run') script = rest[1];
  if (script === 'exec' || script === 'dlx') {
    const tool = rest[1];
    if (!/^(vite|tsrs|tsc|vitest|storybook|eslint|astro)$/.test(tool ?? '')) return null;
    script = `exec ${tool}`;
  }
  if (!script || /^(install|i|add|remove|update|ls|list|why|publish|pack|audit|outdated|store|config|import|dedupe|approve-builds)$/.test(script)) return null;

  const provides = new Set();
  const targets = [];
  if (script === 'build') {
    if (recursive && filters.length === 0) for (const n of ws.all) provides.add(n);
    for (const f of filters) {
      if (f.startsWith('!')) continue;
      let m;
      if ((m = /^(.+)\^\.\.\.$/.exec(f))) {
        for (const n of ws.byName.get(m[1])?.closure ?? []) provides.add(n);
      } else if ((m = /^(.+)\.\.\.$/.exec(f)) && !f.startsWith('...')) {
        const p = ws.byName.get(m[1]);
        if (p) { for (const n of p.closure) provides.add(n); provides.add(p.name); }
      }
    }
  }
  for (const f of filters) {
    if (f.startsWith('!')) continue;
    const m = /^(.+)\.\.\.$/.exec(f);
    // `pkg...` builds deps first (topological), so pkg itself is satisfied;
    // `pkg^...` only touches deps. `...pkg` selects dependents: pkg is a
    // target whose own deps are NOT built by this selector.
    if (m) continue;
    const name = f.replace(/^\.\.\.\^?/, '');
    if (ws.byName.has(name)) targets.push(name);
  }
  if (filters.length === 0 && !recursive) {
    const d = dir != null ? resolveDir(dir, ctx.cwd) : ctx.cwd;
    const p = d != null ? ws.byDir.get(d) : undefined;
    if (p) targets.push(p.name);
  }
  return { script, targets, provides };
}

// ---------------------------------------------------------------- scanning

function isMarkdown(f) { return /\.mdx?$/.test(f); }
function isWorkflow(f) { return /^\.github\/workflows\/.*\.ya?ml$/.test(f); }

// Command texts of one file, each with its line number, cwd context and scope key.
function* commandsOf(file, text, ws) {
  const lines = text.split(/\r?\n/);
  let cwd = '.';
  let scope = file;
  let inFence = false;
  let inJobs = false;
  for (let n = 0; n < lines.length; n++) {
    const line = lines[n];
    if (isWorkflow(file)) {
      if (/^jobs:\s*$/.test(line)) inJobs = true;
      const job = inJobs && /^ {2}([A-Za-z0-9_-]+):\s*$/.exec(line);
      if (job) { scope = `${file}#${job[1]}`; cwd = '.'; }
      const wd = /^\s*(?:-\s+)?working-directory:\s*(\S+)/.exec(line);
      if (wd) cwd = resolveDir(wd[1], '.') ?? '.';
    }
    let texts;
    if (isMarkdown(file)) {
      if (/^\s*(```|~~~)/.test(line)) { inFence = !inFence; cwd = '.'; continue; }
      texts = inFence ? [line] : [...line.matchAll(/`([^`]+)`/g)].map((m) => m[1]);
    } else {
      texts = [line.replace(/^\s*(?:-\s+)?run:\s*\|?/, '')];
    }
    for (const t of texts) {
      if (/^\s*#/.test(t) && !isMarkdown(file)) continue;
      yield { line: n + 1, text: t, scope, getCwd: () => cwd, setCwd: (c) => { cwd = c; } };
    }
  }
}

// Inlines simple shell variables (NAME=(...) arrays and NAME=value) so
// `pnpm "${DEPS[@]}" build` is read as the filter it expands to.
function expandShellVars(text) {
  const vars = new Map();
  for (const line of text.split(/\r?\n/)) {
    let m;
    if ((m = /^\s*([A-Za-z_][A-Za-z0-9_]*)=\((.*)\)\s*$/.exec(line))) vars.set(m[1], m[2]);
    else if ((m = /^\s*([A-Za-z_][A-Za-z0-9_]*)=("([^"$]*)"|'([^']*)'|([^\s"'$]+))\s*$/.exec(line))) vars.set(m[1], m[3] ?? m[4] ?? m[5]);
  }
  if (vars.size === 0) return text;
  return text.replace(/"?\$\{([A-Za-z_][A-Za-z0-9_]*)(\[@\])?\}"?|"?\$([A-Za-z_][A-Za-z0-9_]*)"?/g, (all, a, _arr, b) => {
    const v = vars.get(a ?? b);
    return v === undefined ? all : v;
  });
}

export function checkText(file, text, ws, rootScripts = {}) {
  const errors = [];
  if (/\.sh$/.test(file)) text = expandShellVars(text);
  const built = new Map(); // scope -> Set
  const providedBy = (scope) => built.get(scope) ?? built.set(scope, new Set()).get(scope);

  const visit = (segText, ctx, report, depth = 0) => {
    for (const seg of segments(segText)) {
      const cd = /^cd\s+(\S+)\s*$/.exec(seg);
      if (cd) { const d = resolveDir(cd[1], ctx.getCwd()); if (d) ctx.setCwd(d); continue; }
      if (/(^|\/)build-ui-spa\.sh\b/.test(seg) && !/^\s*#/.test(seg)) {
        const fe = ws.byDir.get(SPA_DIR);
        if (fe) { for (const n of fe.closure) providedBy(ctx.scope).add(n); providedBy(ctx.scope).add(fe.name); }
        continue;
      }
      const npm = /^npm\s+(run|install|ci|i)\b/.exec(seg);
      if (npm && ws.byDir.has(ctx.getCwd()) && ctx.getCwd() !== '.') {
        report(`\`${seg}\` in workspace package ${ws.byDir.get(ctx.getCwd()).name}: this repo uses pnpm (one root pnpm-lock.yaml)`);
        continue;
      }
      const inv = parsePnpm(seg, { cwd: ctx.getCwd() }, ws);
      if (!inv) continue;
      // `pnpm <root-script>` from the repo root: expand it in this scope.
      if (inv.targets.length === 1 && inv.targets[0] === ws.byDir.get('.')?.name && rootScripts[inv.script] && depth < 5) {
        visit(rootScripts[inv.script], ctx, report, depth + 1);
        continue;
      }
      for (const n of inv.provides) providedBy(ctx.scope).add(n);
      if (SCRIPTS_WITHOUT_DEPS.has(inv.script)) continue;
      for (const t of inv.targets) {
        if (ws.byName.get(t).closure.size > 0) checkedInvocations++;
        const p = ws.byName.get(t);
        const missing = [...p.closure].filter((d) => !providedBy(ctx.scope).has(d) && !inv.provides.has(d));
        if (missing.length === 0 && inv.script === 'build') {
          // A plain build of a package whose deps are already built is a
          // valid step in a topological sequence.
          providedBy(ctx.scope).add(t);
        }
        if (missing.length) {
          report(`\`${seg}\` runs ${t} before its workspace dependencies are built (${missing.join(', ')}). ` +
            `Build them first: pnpm --sort --filter "${t}^..." build  (or "${t}..." to include ${t} itself)`);
        }
      }
    }
  };

  for (const c of commandsOf(file, text, ws)) {
    visit(c.text, c, (msg) => errors.push(`${file}:${c.line}: ${msg}`));
  }
  return errors;
}

function scannedFiles(root) {
  const out = execFileSync('git', ['ls-files', '-z'], { cwd: root, encoding: 'utf8' }).split('\0').filter(Boolean);
  return out.filter((f) =>
    (/\.(sh|mdx?)$/.test(f) || isWorkflow(f) || f === 'package.json') &&
    // Internal history (plans, brainstorms, solutions) and changelogs record
    // what was run then, not what to run now.
    !/^(docs|docs-research)\//.test(f) &&
    !/(^|\/)CHANGELOG\.md$/.test(f) &&
    !/(^|\/)node_modules\//.test(f) &&
    !/^site\/src\/content\/docs\/reference\/changelog\.md$/.test(f));
}

export function checkRepo(root) {
  const ws = loadWorkspace(root);
  const rootScripts = ws.byDir.get('.')?.scripts ?? {};
  const errors = [];
  for (const f of scannedFiles(root)) {
    const text = readFileSync(path.join(root, f), 'utf8');
    if (f === 'package.json') {
      for (const [name, cmd] of Object.entries(rootScripts)) {
        errors.push(...checkText(`package.json#scripts.${name}`, cmd, ws, rootScripts));
      }
    } else {
      errors.push(...checkText(f, text, ws, rootScripts));
    }
  }
  // Workspace packages' own scripts that call pnpm (e.g. a `check` that
  // builds its deps) are invocations too.
  for (const p of ws.byName.values()) {
    if (p.dir === '.') continue;
    for (const [name, cmd] of Object.entries(p.scripts)) {
      if (!/\bpnpm\b/.test(cmd)) continue;
      const ctxText = `cd ${p.dir} && ${cmd}`;
      errors.push(...checkText(`${p.dir}/package.json#scripts.${name}`, ctxText, ws, rootScripts));
    }
  }
  return errors;
}

// ---------------------------------------------------------------- self-test

function selfTest() {
  const ws = {
    byName: new Map(),
    byDir: new Map(),
    all: new Set(),
  };
  const add = (name, dir, deps) => {
    const p = { name, dir, direct: new Set(deps), scripts: {}, closure: new Set() };
    ws.byName.set(name, p); ws.byDir.set(dir, p); ws.all.add(name);
  };
  add('root', '.', []);
  add('types', 'packages/types', []);
  add('react', 'packages/react', ['types']);
  add('editdb', 'examples/edit-db', ['react']);
  add('ui', 'src/BifrostQL.UI/frontend', ['editdb', 'react']);
  for (const p of ws.byName.values()) {
    const stack = [...p.direct];
    while (stack.length) { const n = stack.pop(); if (!p.closure.has(n)) { p.closure.add(n); stack.push(...ws.byName.get(n).direct); } }
  }
  const cases = [
    // [file, text, expected error count]
    ['a.sh', 'pnpm --sort --filter "ui^..." build\npnpm --dir src/BifrostQL.UI/frontend build\n', 0],
    // The E1 bug: `...ui` selects ui's dependents, so neither line has ui's deps.
    ['a.sh', 'pnpm --sort --filter "...ui" build\npnpm --dir src/BifrostQL.UI/frontend build\n', 2],
    ['a.sh', 'DEPS=(--filter "ui^...")\npnpm --sort "${DEPS[@]}" build\npnpm --dir src/BifrostQL.UI/frontend build\n', 0],
    ['a.sh', 'DEPS=(--filter "...ui")\npnpm --sort "${DEPS[@]}" build\npnpm --dir src/BifrostQL.UI/frontend build\n', 2],
    ['a.sh', 'pnpm --dir src/BifrostQL.UI/frontend build\n', 1],
    ['a.sh', 'pnpm --filter "ui..." build\n', 0],
    ['a.sh', 'pnpm -r --sort build\npnpm --dir examples/edit-db test\n', 0],
    ['a.sh', 'pnpm --dir packages/types build\npnpm --dir packages/react typecheck\n', 0],
    ['a.sh', 'pnpm --dir packages/react typecheck\n', 1],
    ['a.sh', 'pnpm --dir packages/react format\n', 0],
    ['a.sh', 'cd src/BifrostQL.UI/frontend\npnpm dev\n', 1],
    ['a.sh', 'pnpm --filter "editdb^..." build\ncd examples/edit-db\npnpm vite build --watch\n', 0],
    ['a.sh', 'cd src/BifrostQL.UI/frontend && pnpm dev\n', 1],
    ['a.sh', 'pnpm --filter "react^..." build\npnpm --dir src/BifrostQL.UI/frontend build\n', 1],
    ['a.md', '```bash\ncd examples/edit-db\nnpm run build\n```\n', 1],
    ['a.md', 'run `pnpm --dir examples/edit-db build` and commit\n', 1],
    ['a.md', 'run `pnpm --filter "editdb..." build` and commit\n', 0],
    ['.github/workflows/x.yml', 'jobs:\n  a:\n    steps:\n      - run: pnpm -r --sort build\n  b:\n    steps:\n      - run: pnpm --dir src/BifrostQL.UI/frontend build\n', 1],
    ['.github/workflows/x.yml', 'jobs:\n  a:\n    steps:\n      - run: ./scripts/build-ui-spa.sh\n      - run: pnpm --dir src/BifrostQL.UI/frontend test\n', 0],
    ['a.sh', 'pnpm test:js\n', 1], // expands the root script below
    ['a.sh', 'pnpm test:ok\n', 0],
    // `cd "$SCRIPT_DIR"` returns to the repo root, not to the last cd.
    ['a.sh', 'pnpm --filter "editdb^..." build\ncd "$SCRIPT_DIR/examples/edit-db"\npnpm vite build --watch &\ncd "$SCRIPT_DIR"\ncd "$SCRIPT_DIR/src/BifrostQL.UI/frontend"\npnpm dev &\n', 1],
  ];
  const rootScripts = { 'test:js': 'pnpm --filter editdb test', 'test:ok': 'pnpm --filter "editdb^..." build && pnpm --filter editdb test' };
  let failed = 0;
  for (const [file, text, want] of cases) {
    const got = checkText(file, text, ws, rootScripts);
    if (got.length !== want) {
      failed++;
      console.error(`self-test FAIL (${file}, want ${want}, got ${got.length}):\n${text}\n${got.join('\n')}`);
    }
  }
  if (failed) { console.error(`${failed} self-test case(s) failed`); process.exit(1); }
  console.log(`check-workspace-build-order: self-test passed (${cases.length} cases)`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  if (process.argv.includes('--self-test')) {
    selfTest();
  } else {
    const errors = checkRepo(ROOT);
    if (checkedInvocations < MIN_CHECKED) {
      errors.push(`only ${checkedInvocations} invocation(s) of packages with workspace dependencies were recognised ` +
        `(expected at least ${MIN_CHECKED}): the command parser has stopped seeing commands`);
    }
    if (errors.length) {
      console.error(errors.join('\n'));
      console.error(`\ncheck-workspace-build-order: ${errors.length} command(s) run a workspace package before its workspace dependencies are built.`);
      process.exit(1);
    }
    console.log(`check-workspace-build-order: all ${checkedInvocations} invocations of packages with workspace dependencies build those dependencies first`);
  }
}
