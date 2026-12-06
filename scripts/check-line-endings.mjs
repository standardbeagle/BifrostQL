#!/usr/bin/env node
// Fails when a commit changes an existing file's line endings.
//
// The tree holds both LF and CRLF text files, spread across directories with
// no pattern (a CRLF .cs file sits beside an LF one), and git converts
// nothing: .gitattributes sets no `text`/`eol`, so the bytes in a commit are
// the bytes the editor wrote. An editor or agent that rewrites a CRLF file
// with LF turns a small fix into a whole-file diff that buries the change and
// conflicts with every branch touching that file. That happened to
// examples/edit-db/src/main-frame.tsx: an 11-line fix became 411 lines.
//
// The policy is "keep each file's endings": a modified file must keep the
// ending style its parent commit had (LF stays LF, CRLF stays CRLF, and a
// file must not become mixed). New files, deleted files, binary files and
// files that were already mixed are not checked. A deliberate conversion
// carries a `Line-endings: <reason>` trailer in its commit message.
//
//   node scripts/check-line-endings.mjs                 commits in <merge-base with main>..HEAD
//   node scripts/check-line-endings.mjs <base>          commits in <base>..HEAD
//   node scripts/check-line-endings.mjs <base> <head>   commits in <base>..<head>
//   node scripts/check-line-endings.mjs --staged        the index against HEAD (pre-commit)
import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const git = (args, opts = {}) =>
  execFileSync('git', args, { cwd: ROOT, maxBuffer: 1 << 30, ...opts });

export function classify(buf) {
  if (buf.subarray(0, 8000).includes(0)) return 'binary';
  let crlf = 0;
  let lf = 0;
  for (let i = 0; i < buf.length; i++) {
    if (buf[i] === 0x0a) {
      if (i > 0 && buf[i - 1] === 0x0d) crlf++;
      else lf++;
    }
  }
  if (crlf && lf) return 'mixed';
  if (crlf) return 'crlf';
  if (lf) return 'lf';
  return 'none';
}

// A flip is a file whose old style was a clean LF or CRLF and whose new style
// is a different clean style or mixed. `none` (no newline at all) on either
// side carries no style.
export function isFlip(before, after) {
  if (before !== 'lf' && before !== 'crlf') return false;
  if (after === 'binary' || after === 'none') return false;
  return before !== after;
}

const blob = (spec) => git(['cat-file', 'blob', spec]);

// Paths with `-text` or `binary` attributes opt out of text handling.
function optedOut(paths, attrSource) {
  if (paths.length === 0) return new Set();
  const args = ['check-attr', '-z', ...(attrSource ? ['--source', attrSource] : []), 'text', '--', ...paths];
  const out = git(args).toString('utf8').split('\0');
  const res = new Set();
  for (let i = 0; i + 2 < out.length; i += 3) if (out[i + 2] === 'unset') res.add(out[i]);
  return res;
}

// Paths modified in place between two trees (renames and copies are not followed).
function modified(diffArgs) {
  const out = git(['diff', '--no-renames', '-z', '--name-status', '--diff-filter=M', ...diffArgs]).toString('utf8').split('\0').filter(Boolean);
  const pairs = [];
  for (let i = 0; i < out.length; i += 2) pairs.push(out[i + 1]);
  return pairs;
}

function checkPairs(paths, oldSpec, newSpec, label) {
  const skip = optedOut(paths, null);
  const errors = [];
  for (const p of paths) {
    if (skip.has(p)) continue;
    const before = classify(blob(oldSpec(p)));
    const after = classify(blob(newSpec(p)));
    if (isFlip(before, after)) errors.push(`${label}: ${p}: line endings ${before.toUpperCase()} -> ${after.toUpperCase()}`);
  }
  return errors;
}

export function checkRange(base, head) {
  const commits = git(['rev-list', '--reverse', '--no-merges', `${base}..${head}`]).toString().split('\n').filter(Boolean);
  const errors = [];
  for (const c of commits) {
    const msg = git(['log', '-1', '--format=%B', c]).toString();
    if (/^Line-endings:\s*\S/m.test(msg)) continue;
    const paths = modified([`${c}^`, c]);
    const subject = msg.split('\n')[0];
    errors.push(...checkPairs(paths, (p) => `${c}^:${p}`, (p) => `${c}:${p}`, `${c.slice(0, 10)} "${subject}"`));
  }
  return { errors, commits: commits.length };
}

export function checkStaged() {
  const paths = modified(['--cached', 'HEAD']);
  return checkPairs(paths, (p) => `HEAD:${p}`, (p) => `:${p}`, 'staged');
}

function defaultBase() {
  for (const ref of ['origin/main', 'main']) {
    try {
      return git(['merge-base', 'HEAD', ref], { stdio: ['ignore', 'pipe', 'ignore'] }).toString().trim();
    } catch { /* try the next */ }
  }
  return null;
}

function selfTest() {
  const b = (s) => Buffer.from(s, 'binary');
  const cases = [
    [b('a\nb\n'), 'lf'], [b('a\r\nb\r\n'), 'crlf'], [b('a\r\nb\n'), 'mixed'], [b('a'), 'none'], [b('a\0b\n'), 'binary'],
  ];
  for (const [buf, want] of cases) {
    if (classify(buf) !== want) { console.error(`classify ${JSON.stringify(buf.toString())} = ${classify(buf)}, want ${want}`); process.exit(1); }
  }
  const flips = [['crlf', 'lf', true], ['lf', 'crlf', true], ['crlf', 'mixed', true], ['lf', 'mixed', true],
    ['lf', 'lf', false], ['crlf', 'crlf', false], ['mixed', 'lf', false], ['none', 'crlf', false], ['lf', 'none', false]];
  for (const [a, c, want] of flips) {
    if (isFlip(a, c) !== want) { console.error(`isFlip(${a}, ${c}) != ${want}`); process.exit(1); }
  }
  console.log(`check-line-endings: self-test passed (${cases.length + flips.length} cases)`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const args = process.argv.slice(2);
  let errors;
  let scope;
  if (args.includes('--self-test')) { selfTest(); process.exit(0); }
  if (args.includes('--staged')) {
    errors = checkStaged();
    scope = 'the staged changes';
  } else if (args[0] === undefined && defaultBase() === null) {
    // A checkout with no main ref (a fleet-run copy, a detached clone) has no range to check; CI always
    // passes one. Check what is about to be committed instead of failing the whole hygiene run.
    errors = checkStaged();
    scope = 'the staged changes (no main or origin/main here, so no commit range: pass a base commit to check one)';
    console.log(`check-line-endings: no main or origin/main; checking ${scope.split(' (')[0]} only`);
  } else {
    const base = args[0] ?? defaultBase();
    const head = args[1] ?? 'HEAD';
    const r = checkRange(base, head);
    errors = r.errors;
    scope = `${r.commits} commit(s) in ${/^[0-9a-f]{40}$/.test(base) ? base.slice(0, 10) : base}..${head}`;
  }
  if (errors.length) {
    console.error(errors.join('\n'));
    console.error(`\ncheck-line-endings: ${errors.length} file(s) changed line endings in ${scope}.`);
    console.error('Restore the original endings (e.g. `unix2dos <file>` / `dos2unix <file>`, or re-apply the edit');
    console.error('preserving them). A deliberate conversion needs a `Line-endings: <reason>` commit trailer.');
    process.exit(1);
  }
  console.log(`check-line-endings: no line-ending changes in ${scope}`);
}
