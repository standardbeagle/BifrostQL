#!/usr/bin/env node
// Fails when a workspace package's `test` script runs Playwright.
//
// `pnpm -r test` runs every package's `test` script, several at once. A
// Playwright suite in that fan-out shares the machine with every vitest pool,
// so its wall time measures the machine's load, not the suite: the desktop E2E
// (one worker, one server) took ~12 min alone and hit its run ceiling after
// ~198 of 257 tests inside `pnpm -r test`. A Playwright suite runs on its own,
// under a script of another name (`e2e`), as its CI workflow runs it.
import { readFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const manifests = execFileSync('git', ['ls-files', '--', 'package.json', '*/package.json'], { cwd: root, encoding: 'utf8' })
  .split('\n')
  .filter((f) => f && !f.includes('node_modules/'));

let playwrightPackages = 0;
const offenders = [];
for (const file of manifests) {
  const scripts = JSON.parse(readFileSync(path.join(root, file), 'utf8')).scripts ?? {};
  const runsPlaywright = (cmd) => /\bplaywright\s+test\b/.test(cmd ?? '');
  if (Object.values(scripts).some(runsPlaywright)) playwrightPackages++;
  if (runsPlaywright(scripts.test)) offenders.push(`${file}: "test": "${scripts.test}"`);
}

if (playwrightPackages === 0) {
  console.error('check-e2e-out-of-fanout: no package script runs `playwright test`; the check no longer sees the E2E suite');
  process.exit(1);
}
if (offenders.length > 0) {
  console.error('check-e2e-out-of-fanout: a Playwright suite is in the `pnpm -r test` fan-out; name its script `e2e`:');
  for (const o of offenders) console.error(`  ${o}`);
  process.exit(1);
}
console.log(`check-e2e-out-of-fanout: ${playwrightPackages} Playwright package(s), none under \`test\``);
