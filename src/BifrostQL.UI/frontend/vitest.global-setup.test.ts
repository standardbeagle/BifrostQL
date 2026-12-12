// Beside vite.config.ts and the setup, outside src/: the app's tsconfig has no
// Node types, and these are Node-side files.
// The suite resolves @bifrostql/react, @bifrostql/binary-client and
// @standardbeagle/edit-db to their dist/. A checkout where one was never built
// failed 40 tests with "Failed to resolve entry for package" when vitest ran
// without the build `pnpm check` does first; vitest.global-setup.ts builds a
// missing or stale dist before the suite. This pins how it decides.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { entryFiles, unbuiltWorkspaceDeps } from './vitest.global-setup';

let root: string;
const write = (file: string, text: string, mtime?: number) => {
  const full = path.join(root, file);
  fs.mkdirSync(path.dirname(full), { recursive: true });
  fs.writeFileSync(full, text);
  if (mtime !== undefined) fs.utimesSync(full, mtime, mtime);
};
const link = (from: string, name: string, to: string) => {
  const at = path.join(root, from, 'node_modules', name);
  fs.mkdirSync(path.dirname(at), { recursive: true });
  fs.symlinkSync(path.join(root, to), at, 'dir');
};

beforeEach(() => {
  root = fs.mkdtempSync(path.join(os.tmpdir(), 'ws-deps-'));
  const old = 1_000_000;
  write('app/package.json', JSON.stringify({ name: 'app', dependencies: { lib: 'workspace:*', left: '^1.0.0' } }));
  write('lib/package.json', JSON.stringify({ name: 'lib', main: './dist/lib.cjs', exports: { '.': { import: './dist/lib.js', types: './dist/index.d.ts' }, './package.json': './package.json' }, dependencies: { base: 'workspace:*' } }), old);
  write('lib/src/index.ts', 'export {}', old);
  write('base/package.json', JSON.stringify({ name: 'base', main: './dist/index.js' }), old);
  write('base/src/index.ts', 'export {}', old);
  link('app', 'lib', 'lib');
  link('lib', 'base', 'base');
});
afterEach(() => fs.rmSync(root, { recursive: true, force: true }));

describe('the workspace-deps global setup', () => {
  it('reads every entry file a manifest names, not package.json', () => {
    expect(entryFiles(JSON.parse(fs.readFileSync(path.join(root, 'lib/package.json'), 'utf8'))).sort()).toEqual(['./dist/index.d.ts', './dist/lib.cjs', './dist/lib.js']);
  });

  it('names a dependency, and a dependency of a dependency, that was never built', () => {
    expect(unbuiltWorkspaceDeps(path.join(root, 'app'))).toEqual(['lib: no ./dist/lib.cjs, ./dist/lib.js, ./dist/index.d.ts', 'base: no ./dist/index.js']);
  });

  it('passes built packages, and names one whose source changed after its build', () => {
    const built = 2_000_000;
    for (const file of ['lib/dist/lib.cjs', 'lib/dist/lib.js', 'lib/dist/index.d.ts', 'base/dist/index.js']) write(file, '', built);
    expect(unbuiltWorkspaceDeps(path.join(root, 'app'))).toEqual([]);
    write('base/src/index.ts', 'export const changed = 1', 3_000_000);
    expect(unbuiltWorkspaceDeps(path.join(root, 'app'))).toEqual(['base: ./dist/index.js older than its sources']);
  });
});
