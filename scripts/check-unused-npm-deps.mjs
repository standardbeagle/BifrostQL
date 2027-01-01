#!/usr/bin/env node
// Fails when a package.json lists a dependency its package does not use.
//
// "Used" is textual: a tracked file of the package names it in quotes (an
// import, a config entry) or a package script runs it. A package that is needed
// without being named, such as a peer of another one, is in NEEDED_BY with the
// dependency that needs it. Reads tracked files only: no install, no build.
import { readFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

// dependency -> what needs it: another dependency of the same package.
const NEEDED_BY = {
  typescript: ['typescript-eslint', 'vite-plugin-dts'],
  '@testing-library/dom': ['@testing-library/react'],
  '@tanstack/react-query': ['@bifrostql/react'],
  // An app that installs both packages from tarballs (site/videos) has to name both.
  '@bifrostql/types': ['@bifrostql/react'],
  // Astro's default image service.
  sharp: ['astro'],
};

/** The dependencies of `manifest` that nothing in `text` (the package's own files) uses. */
export function unusedDependencies(manifest, text) {
  const listed = { ...manifest.dependencies, ...manifest.devDependencies };
  const all = { ...listed, ...manifest.peerDependencies };
  const scripts = Object.values(manifest.scripts ?? {}).join('\n');
  const runs = (tool) => new RegExp(`(^|[\\s;&|])${tool}($|[\\s;&|])`, 'm').test(scripts);
  return Object.keys(listed).filter((name) => {
    if ([`'${name}'`, `"${name}"`, `'${name}/`, `"${name}/`].some((s) => text.includes(s))) return false;
    if (runs(name)) return false;
    if (name === '@types/node') return false; // ambient: any file may use a Node global
    if (name.startsWith('@types/')) return !(name.slice('@types/'.length) in all);
    if (name === '@vitest/coverage-v8') return !scripts.includes('--coverage');
    if (name === 'jsdom') return !/@vitest-environment jsdom/.test(text);
    return !(NEEDED_BY[name] ?? []).some((by) => by in all);
  });
}

function selfTest() {
  const manifest = {
    scripts: { build: 'tsrs && vite build', cov: 'vitest run --coverage' },
    dependencies: { imported: '1', sub: '1', dead: '1' },
    devDependencies: { tsrs: '1', '@types/imported': '1', '@types/gone': '1', typescript: '5', '@vitest/coverage-v8': '5' },
  };
  const found = unusedDependencies(manifest, `import x from 'imported';\nimport "sub/style.css";\n// dead`).sort();
  const expected = ['@types/gone', 'dead', 'typescript'];
  if (JSON.stringify(found) !== JSON.stringify(expected)) {
    console.error(`check-unused-npm-deps: self-test found ${JSON.stringify(found)}, expected ${JSON.stringify(expected)}`);
    process.exit(1);
  }
  console.log('check-unused-npm-deps: self-test passed');
}

function main() {
  const tracked = execFileSync('git', ['ls-files'], { cwd: root, encoding: 'utf8', maxBuffer: 1 << 28 }).split('\n');
  const manifests = tracked.filter((f) => path.basename(f) === 'package.json');
  const offenders = [];
  for (const file of manifests) {
    const dir = path.dirname(file);
    // The root manifest owns only what no workspace package does: its scripts.
    const own = dir === '.' ? tracked.filter((f) => f.startsWith('scripts/')) : tracked.filter((f) => f.startsWith(`${dir}/`));
    const text = own
      .filter((f) => /\.([cm]?[jt]sx?|css|json|astro|mdx|html)$/.test(f) && path.basename(f) !== 'package.json')
      .map((f) => readFileSync(path.join(root, f), 'utf8'))
      .join('\n');
    const manifest = JSON.parse(readFileSync(path.join(root, file), 'utf8'));
    for (const name of unusedDependencies(manifest, text)) offenders.push(`${file}: ${name}`);
  }
  if (offenders.length > 0) {
    console.error('check-unused-npm-deps: nothing in the package uses these; remove them, or name in NEEDED_BY what needs them:');
    for (const o of offenders) console.error(`  ${o}`);
    process.exit(1);
  }
  console.log(`check-unused-npm-deps: ${manifests.length} package.json files, every dependency in use`);
}

if (process.argv.includes('--self-test')) selfTest();
else main();
