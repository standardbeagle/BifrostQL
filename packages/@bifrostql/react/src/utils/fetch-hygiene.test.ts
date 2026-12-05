import { describe, it, expect } from 'vitest';

/**
 * Only graphql-client.ts may touch the global `fetch`: every other request
 * goes through `executeWithConfig`, so `BifrostConfig.transport` reaches it.
 * A second `fetch` would skip the transport (binary WS in the desktop UI)
 * without any test noticing.
 */

/** Every source file under src (tests included; they are filtered below), raw. */
const SOURCES = import.meta.glob<string>('../**/*.{ts,tsx}', {
  query: '?raw',
  import: 'default',
  eager: true,
});
/** Glob keys are relative to this file; either spelling names the home. */
const isHome = (path: string) =>
  path === './graphql-client.ts' || path === '../utils/graphql-client.ts';

/**
 * The source with comments removed and every string and template
 * literal emptied, walking literals so `//` inside one is not a comment.
 */
function codeOnly(source: string): string {
  let out = '';
  let i = 0;
  const n = source.length;
  while (i < n) {
    const c = source[i];
    const next = source[i + 1];
    if (c === '/' && next === '/') {
      while (i < n && source[i] !== '\n') i++;
      continue;
    }
    if (c === '/' && next === '*') {
      const end = source.indexOf('*/', i + 2);
      i = end < 0 ? n : end + 2;
      out += ' ';
      continue;
    }
    if (c === '"' || c === "'" || c === '`') {
      i++;
      while (i < n && source[i] !== c) {
        if (source[i] === '\\') i++;
        i++;
      }
      i++;
      out += c + c;
      continue;
    }
    out += c;
    i++;
  }
  return out;
}

/**
 * Each reference to the global `fetch` in code: the bare identifier (a call,
 * however wrapped, or the function passed around under another name) or
 * `globalThis.fetch` / `window.fetch` / `self.fetch`. A method that happens
 * to be called `fetch` on another object, or `refetch`, is not one.
 */
function fetchReferences(source: string): number {
  const code = codeOnly(source);
  const bare = code.match(/(?<![\w$.])fetch(?![\w$])/g) ?? [];
  const global =
    code.match(/\b(?:globalThis|window|self)\s*\??\.\s*fetch(?![\w$])/g) ?? [];
  return bare.length + global.length;
}

describe('fetch hygiene', () => {
  const counts = new Map(
    Object.entries(SOURCES)
      .filter(
        ([path]) =>
          !/\.test\.tsx?$/.test(path) && !path.includes('/__fixtures__/'),
      )
      .map(([path, source]) => [path, fetchReferences(source)]),
  );

  it('reads the whole source tree', () => {
    expect(counts.size).toBeGreaterThan(50);
    expect(counts.has('../hooks/use-bifrost.ts')).toBe(true);
  });

  it('finds the one fetch in graphql-client.ts (the scan is not blind)', () => {
    const home = [...counts].filter(([path]) => isHome(path));
    expect(home).toHaveLength(1);
    expect(home[0][1]).toBe(1);
  });

  it('finds no fetch anywhere else in src', () => {
    const offenders = [...counts]
      .filter(([path, count]) => !isHome(path) && count > 0)
      .map(([path]) => path);
    expect(offenders).toEqual([]);
  });

  describe('the matcher', () => {
    it.each([
      ['a call', 'await fetch(url)', 1],
      ['a call wrapped onto the next line', 'await fetch\n  (url, init)', 1],
      ['an unclosed call', 'const p = fetch(url,', 1],
      ['the function under another name', 'const send = fetch;\nsend(url)', 1],
      ['globalThis.fetch', 'globalThis.fetch(url)', 1],
      ['window?.fetch', 'window?.fetch(url)', 1],
      ['a // in a string before it', "const u = 'http://x'; fetch(u)", 1],
      ['a // in a template before it', 'const u = `a//b`; fetch(u)', 1],
      ['a line comment', '// fetch(url)', 0],
      ['a block comment', '/* fetch(url) */', 0],
      ['a string', "throw new Error('Failed to fetch(x)')", 0],
      ['refetch', 'result.refetch()', 0],
      ['a method on another object', 'cache.fetch(key)', 0],
    ])('%s', (_label, source, expected) => {
      expect(fetchReferences(source)).toBe(expected);
    });
  });
});
