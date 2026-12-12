/**
 * Vitest global setup: the workspace packages this app imports are built.
 *
 * `@bifrostql/react`, `@bifrostql/binary-client` and `@standardbeagle/edit-db`
 * resolve to their `dist/` (package.json main/exports). `vitest run` builds
 * nothing, so in a checkout where a package was never built every test file
 * that imports it failed with "Failed to resolve entry for package" (40 tests
 * in native-bridge, sql-bridge, builder-bridge, credential-prompt and
 * http-bridge-probe on one runner, while a runner whose checkout had been
 * built before passed the same tree). A dist older than its sources is worse:
 * the tests pass or fail against code that is not in the tree.
 *
 * So before any test runs, every workspace package this app depends on
 * (transitively) is checked: its entry files exist and are newer than every
 * file under its src/ and its package.json. If one is missing or stale, the
 * same build `pnpm check` runs is run here once, and the suite starts after it.
 */
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

interface Manifest {
  name: string;
  main?: string;
  module?: string;
  exports?: unknown;
  dependencies?: Record<string, string>;
  devDependencies?: Record<string, string>;
}

const appDir = path.dirname(fileURLToPath(import.meta.url));
const APP = 'bifrostql-ui-frontend';

function readManifest(dir: string): Manifest {
  return JSON.parse(fs.readFileSync(path.join(dir, 'package.json'), 'utf8')) as Manifest;
}

/** Every file path an entry field names: main, module and each string in exports. */
export function entryFiles(manifest: Manifest): string[] {
  const found = new Set<string>();
  const walk = (value: unknown) => {
    if (typeof value === 'string') { if (!value.includes('*')) found.add(value); }
    else if (value && typeof value === 'object') for (const v of Object.values(value)) walk(v);
  };
  walk(manifest.main);
  walk(manifest.module);
  walk(manifest.exports);
  return [...found].filter((file) => !file.endsWith('package.json'));
}

function newestSource(dir: string): number {
  let newest = fs.statSync(path.join(dir, 'package.json')).mtimeMs;
  const visit = (at: string) => {
    for (const entry of fs.readdirSync(at, { withFileTypes: true })) {
      const full = path.join(at, entry.name);
      if (entry.isDirectory()) visit(full);
      else newest = Math.max(newest, fs.statSync(full).mtimeMs);
    }
  };
  const src = path.join(dir, 'src');
  if (fs.existsSync(src)) visit(src);
  return newest;
}

/** The workspace packages the app depends on, transitively, by directory. */
function workspaceDeps(dir: string, seen = new Map<string, string>()): Map<string, string> {
  const manifest = readManifest(dir);
  // The app's own devDependencies count (a test may import one); a package's own are its build's business.
  const declared = dir === appDir ? { ...manifest.dependencies, ...manifest.devDependencies } : { ...manifest.dependencies };
  for (const [name, range] of Object.entries(declared)) {
    if (!range.startsWith('workspace:') || seen.has(name)) continue;
    const linked = fs.realpathSync(path.join(dir, 'node_modules', name));
    seen.set(name, linked);
    workspaceDeps(linked, seen);
  }
  return seen;
}

/** Why each workspace dependency needs a build; empty when every one is built and fresh. */
export function unbuiltWorkspaceDeps(dir = appDir): string[] {
  return checkWorkspaceDeps(dir).map((p) => p.reason);
}

interface Problem { reason: string; missing: boolean; entries: string[] }

function checkWorkspaceDeps(dir: string): Problem[] {
  const problems: Problem[] = [];
  for (const [name, pkgDir] of workspaceDeps(dir)) {
    const entries = [...new Set(entryFiles(readManifest(pkgDir)).map((file) => path.join(pkgDir, file)))];
    const missing = entries.filter((file) => !fs.existsSync(file));
    if (missing.length > 0) {
      problems.push({ reason: `${name}: no ${missing.map((file) => './' + path.relative(pkgDir, file)).join(', ')}`, missing: true, entries });
      continue;
    }
    const source = newestSource(pkgDir);
    const stale = entries.filter((file) => fs.statSync(file).mtimeMs < source);
    if (stale.length > 0) problems.push({ reason: `${name}: ${stale.map((file) => './' + path.relative(pkgDir, file)).join(', ')} older than its sources`, missing: false, entries });
  }
  return problems;
}

export default function setup(): void {
  const problems = checkWorkspaceDeps(appDir);
  if (problems.length === 0) return;
  console.warn(`[vitest] building the workspace packages this app imports:\n  ${problems.map((p) => p.reason).join('\n  ')}`);
  execFileSync('pnpm', ['--sort', '--filter', `${APP}^...`, 'build'], { cwd: appDir, stdio: 'inherit' });
  // A build that leaves an unchanged output file alone would read as stale on
  // every run: the build just succeeded, so its entries are current now.
  const now = new Date();
  for (const problem of problems) for (const file of problem.entries) if (fs.existsSync(file)) fs.utimesSync(file, now, now);
  const left = checkWorkspaceDeps(appDir).filter((p) => p.missing);
  if (left.length > 0) throw new Error(`[vitest] still not built after the build:\n  ${left.map((p) => p.reason).join('\n  ')}`);
}
