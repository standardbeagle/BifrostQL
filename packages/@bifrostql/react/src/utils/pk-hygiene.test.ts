/**
 * Hygiene guard for `.claude/rules/composite-pk-compliance.md`, for
 * `@bifrostql/react`. Modelled on edit-db's `src/lib/pk-hygiene.test.ts`.
 *
 * Tables can have composite primary keys and composite foreign keys. Taking
 * the FIRST element of a key or FK column list drops the rest and targets
 * the wrong rows, and it never fails loudly. This reads every source file
 * under packages/@bifrostql/react/src and fails on those shapes.
 *
 * The scan is anchored on the data a single-key assumption has to touch,
 * not on what its locals are called: key data enters through the API
 * (`primaryKeys`, `keyColumns`, `parentColumns` / `childColumns`, `rowKey`,
 * `parentKeyField`, `childFilterField`, `…ColumnNames`, the `RowKeyColumns`
 * type, `rowKeyColumnList` / `resolveRowKey`) and is followed through
 * declarations, typed parameters, destructuring and calls within the file.
 * A `[0]`, `?.[0]`, `.at(0)` or `const [first] =` on anything that holds it
 * is a hit, however the locals are named. `renameLocals` proves it: a copy
 * of every allowlisted site with every local renamed is still caught.
 *
 * Comments are stripped before scanning (prose naming the anti-pattern is
 * the documentation the rule wants), by a scanner that walks string,
 * template and character literals, so a `//` inside a literal does not hide
 * the code after it. Each file is scanned as one string, so a pattern split
 * across lines is still found.
 *
 * An allowlist entry is a review decision. It names the exact number of
 * hits the file holds (so a new hit in that file still fails) and why the
 * first element is the WHOLE answer there.
 */
import { describe, it, expect } from 'vitest';

// Every source file under packages/@bifrostql/react/src, read as text by
// Vite at test time (the package has no Node typings for node:fs).
const RAW_SOURCES = import.meta.glob<string>(
  ['/src/**/*.{ts,tsx}', '!/src/**/*.{test,spec,stories}.{ts,tsx}'],
  { query: '?raw', import: 'default', eager: true },
);

interface Hit {
  line: number;
  text: string;
}

interface Allow {
  /** Hits this file holds; the test fails on more or fewer. */
  count: number;
  why: string;
}

interface Rule {
  id: string;
  hits: (code: string) => Hit[];
  guidance: string;
  allow: Record<string, Allow>;
}

// ---- BEGIN SCANNER (pasted into pk-hygiene.test.ts) ----

/**
 * Where key data enters a file through the API, whatever the locals are
 * called: the schema's and react's key properties (read as `x.primaryKeys`,
 * a `{ rowKey }` option, a `childQuery.childFilterField`), any
 * `…ColumnNames` schema property, the `RowKeyColumns` type a key-column
 * parameter or field is declared with, and the helpers that return key
 * columns or key values.
 */
const KEY_API = new Set([
  'primaryKeys',
  'keyColumns',
  'parentColumns',
  'childColumns',
  'sourceColumns',
  'destinationColumns',
  'rowKey',
  'parentKeyField',
  'childFilterField',
  'RowKeyColumns',
  'rowKeyColumnList',
  'resolveRowKey',
]);

function isKeyApi(name: string): boolean {
  return KEY_API.has(name) || /ColumnNames$/.test(name);
}

const IDENT = /[A-Za-z_$][\w$]*/g;

// String and template literals: text, not data (a query naming
// `sourceColumnNames`, an error message quoting a key).
const LITERAL =
  /'(?:\\.|[^'\\\n])*'|"(?:\\.|[^"\\\n])*"|`(?:\\[\s\S]|[^`\\])*`/g;

function mentionsKey(expr: string, tainted: ReadonlySet<string>): boolean {
  for (const [name] of expr.replace(LITERAL, "''").matchAll(IDENT)) {
    if (tainted.has(name) || isKeyApi(name)) return true;
  }
  return false;
}

/** Index of the bracket closing the one at `open`, or -1. */
function closeOf(code: string, open: number): number {
  const pairs: Record<string, string> = { '(': ')', '[': ']', '{': '}' };
  const stack: string[] = [];
  for (let i = open; i < code.length; i++) {
    const c = code[i];
    if (c in pairs) stack.push(pairs[c]);
    else if (c === ')' || c === ']' || c === '}') {
      if (stack.pop() !== c) return -1;
      if (stack.length === 0) return i;
    }
  }
  return -1;
}

/** Index of the bracket opening the one at `close`, or -1. */
function openOf(code: string, close: number): number {
  const pairs: Record<string, string> = { ')': '(', ']': '[', '}': '{' };
  const stack: string[] = [];
  for (let i = close; i >= 0; i--) {
    const c = code[i];
    if (c in pairs) stack.push(pairs[c]);
    else if (c === '(' || c === '[' || c === '{') {
      if (stack.pop() !== c) return -1;
      if (stack.length === 0) return i;
    }
  }
  return -1;
}

/** `text` split at commas outside any bracket. */
function splitTopLevel(text: string): string[] {
  const parts: string[] = [];
  let depth = 0;
  let start = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (c === '(' || c === '[' || c === '{' || c === '<') depth++;
    else if (c === ')' || c === ']' || c === '}' || c === '>') depth--;
    else if (c === ',' && depth === 0) {
      parts.push(text.slice(start, i));
      start = i + 1;
    }
  }
  parts.push(text.slice(start));
  return parts;
}

/** The names a parameter list binds, by position (null for a pattern). */
function paramNames(list: string): (string | null)[] {
  return splitTopLevel(list).map((p) => {
    const m = /^\s*(?:\.\.\.)?([A-Za-z_$][\w$]*)/.exec(p);
    return m ? m[1] : null;
  });
}

/**
 * The initializer starting at `from`: up to a `;` or `,` outside brackets,
 * or a line break outside brackets that does not continue the expression.
 */
function initializerAt(code: string, from: number): string {
  let depth = 0;
  for (let i = from; i < code.length; i++) {
    const c = code[i];
    if (c === '(' || c === '[' || c === '{') depth++;
    else if (c === ')' || c === ']' || c === '}') {
      if (--depth < 0) return code.slice(from, i);
    } else if (depth === 0 && (c === ';' || c === ',')) {
      return code.slice(from, i);
    } else if (depth === 0 && c === '\n') {
      const before = code.slice(from, i).trimEnd();
      const after = code.slice(i).trimStart();
      const continues =
        /[=+\-*/%&|^!?:<>,(.[]$/.test(before) ||
        /^(?:[.?:+\-*/%&|^<>=]|as\b|satisfies\b|instanceof\b|in\b)/.test(after);
      if (before.length > 0 && !continues) return code.slice(from, i);
    }
  }
  return code.slice(from);
}

/**
 * The part of an expression that is its value: `useMemo(() => v, deps)` is
 * `v`; a hook's trailing dependency array is dropped; arrow-function bodies
 * are dropped (a callback is not key data, though the list it is called on
 * is).
 */
function valueText(
  expr: string,
  tainted: ReadonlySet<string> = new Set(),
): string {
  let text = expr.trim();
  const memo = /^useMemo\s*\(/.exec(text);
  const hook = /^use[A-Z][\w$]*\s*\(/.exec(text);
  if (memo) {
    const open = memo[0].length - 1;
    const close = closeOf(text, open);
    const first = splitTopLevel(
      text.slice(open + 1, close < 0 ? undefined : close),
    )[0];
    const arrow = first.indexOf('=>');
    text = arrow < 0 ? first : first.slice(arrow + 2).trim();
    if (text.startsWith('{')) {
      // A block body: its value is what it returns.
      text = [...text.matchAll(/\breturn\b([^;]*)/g)]
        .map((r) => r[1])
        .join(',');
    }
  } else if (hook) {
    const open = hook[0].length - 1;
    const close = closeOf(text, open);
    const args = splitTopLevel(
      text.slice(open + 1, close < 0 ? undefined : close),
    );
    if (args.length > 1 && /^\s*\[/.test(args[args.length - 1])) args.pop();
    text = `${text.slice(0, open + 1)}${args.join(',')})`;
  }
  for (let at = text.indexOf('=>'); at >= 0; at = text.indexOf('=>')) {
    let depth = 0;
    let end = at + 2;
    for (; end < text.length; end++) {
      const c = text[end];
      if (c === '(' || c === '[' || c === '{') depth++;
      else if (c === ')' || c === ']' || c === '}') {
        if (--depth < 0) break;
      } else if (c === ',' && depth === 0) break;
    }
    text = text.slice(0, at) + text.slice(end);
  }
  // A call returns key data only when it keeps or makes a key list: the key
  // helpers, and list methods such as `filter` or `Object.keys`. Any other
  // call (`rowIdentity(row, rowKey)`, `validateField(rules, …)`) returns
  // something else, so its arguments do not count.
  for (const m of text.matchAll(/([A-Za-z_$][\w$]*)\s*\(/g)) {
    if (isKeyApi(m[1]) || tainted.has(m[1]) || LIST_KEEPING.has(m[1])) continue;
    const open = m.index + m[0].length - 1;
    const close = closeOf(text, open);
    if (close < 0) continue;
    text =
      text.slice(0, open + 1) +
      ' '.repeat(close - open - 1) +
      text.slice(close);
  }
  return text;
}

/** Calls whose result is (part of) the key list they are given. */
const LIST_KEEPING = new Set([
  'keys',
  'values',
  'entries',
  'from',
  'of',
  'filter',
  'slice',
  'concat',
  'sort',
  'toSorted',
  'reverse',
  'toReversed',
  'flat',
]);

/**
 * Every local that holds key data in `code`, found by following the data
 * from {@link KEY_API} through declarations, `RowKeyColumns`-typed
 * parameters and fields, key properties destructured under a new name, and
 * calls into functions of the same file. A local is found by what it is
 * assigned, never by what it is called, so renaming it does not hide it.
 * A `.map(...)` result is a list of per-column values (filter terms,
 * labels), not of columns, so it does not carry key data on.
 */
export function keyLocals(code: string): Set<string> {
  const tainted = new Set<string>();
  const carries = (expr: string) => {
    const value = valueText(expr, tainted);
    return mentionsKey(value, tainted) && !/\.\s*map\s*\(/.test(value);
  };
  const add = (name: string | null | undefined) => {
    if (!name || tainted.has(name)) return false;
    tainted.add(name);
    return true;
  };

  // name: RowKeyColumns — a parameter, field or local, whatever it is called.
  for (const m of code.matchAll(
    /([A-Za-z_$][\w$]*)\s*\??\s*:\s*(?:readonly\s+)?RowKeyColumns\b/g,
  )) {
    add(m[1]);
  }

  // Local functions and their parameter lists, for call propagation.
  const functions = new Map<string, (string | null)[]>();
  // What each local function returns, so a call to one that returns key
  // data (a renamed `rowKeyColumnList`) is key data too.
  const returns = new Map<string, string>();
  const defs = new Set<number>();
  const define = (name: string, open: number) => {
    const close = closeOf(code, open);
    if (close < 0) return;
    functions.set(name, paramNames(code.slice(open + 1, close)));
    defs.add(open);
    const rest = code.slice(close + 1);
    const head = /^\s*(?::[^{=]*)?(=>)?\s*/.exec(rest);
    const start = close + 1 + (head ? head[0].length : 0);
    if (code[start] === '{') {
      const end = closeOf(code, start);
      const body = code.slice(start, end < 0 ? undefined : end);
      returns.set(
        name,
        [...body.matchAll(/\breturn\b([^;]*)/g)].map((r) => r[1]).join(','),
      );
    } else if (head?.[1]) {
      returns.set(name, initializerAt(code, start));
    }
  };
  for (const m of code.matchAll(
    /\bfunction\s+([A-Za-z_$][\w$]*)\s*(?:<[^>]*>)?\s*\(/g,
  )) {
    define(m[1], m.index + m[0].length - 1);
  }
  for (const m of code.matchAll(
    /\b(?:const|let)\s+([A-Za-z_$][\w$]*)\s*=\s*(?:async\s*)?\(/g,
  )) {
    const open = m.index + m[0].length - 1;
    const close = closeOf(code, open);
    if (close >= 0 && /^\s*(?::[^=]*)?=>/.test(code.slice(close + 1))) {
      define(m[1], open);
    }
  }

  // Destructuring patterns: `{ … } =`, a parameter's `{ … }: T` or `{ … }) =>`.
  const patterns: string[] = [];
  for (let at = code.indexOf('{'); at >= 0; at = code.indexOf('{', at + 1)) {
    const close = closeOf(code, at);
    if (close < 0) continue;
    if (
      /^\s*(?:=(?![=>])|:\s*[\w$<{[]|\)\s*(?:=>|:))/.test(code.slice(close + 1))
    ) {
      patterns.push(code.slice(at + 1, close));
    }
  }

  for (let round = 0; round < 20; round++) {
    let changed = false;
    // const x = <key data>
    for (const m of code.matchAll(
      /\b(?:const|let|var)\s+([A-Za-z_$][\w$]*)\s*(?::[^=;]*?)?=(?![=>])/g,
    )) {
      if (carries(initializerAt(code, m.index + m[0].length))) {
        changed = add(m[1]) || changed;
      }
    }
    // { primaryKeys: pk } — a key property destructured under a new name.
    for (const pattern of patterns) {
      for (const entry of splitTopLevel(pattern)) {
        const m = /^\s*([A-Za-z_$][\w$]*)\s*:\s*([A-Za-z_$][\w$]*)/.exec(entry);
        if (m && (tainted.has(m[1]) || isKeyApi(m[1]))) {
          changed = add(m[2]) || changed;
        }
      }
    }
    // A local function that returns key data: a call to it is key data.
    for (const [name, value] of returns) {
      if (carries(value)) changed = add(name) || changed;
    }
    // f(<key data>) where f is a function of this file: its parameter holds it.
    for (const [name, params] of functions) {
      for (const m of code.matchAll(
        new RegExp(
          String.raw`(?<![\w$.])${name.replace(/\$/g, '\\$')}\s*\(`,
          'g',
        ),
      )) {
        const open = m.index + m[0].length - 1;
        if (defs.has(open)) continue;
        const close = closeOf(code, open);
        if (close < 0) continue;
        splitTopLevel(code.slice(open + 1, close)).forEach((arg, i) => {
          if (carries(arg)) changed = add(params[i]) || changed;
        });
      }
    }
    if (!changed) break;
  }
  return tainted;
}

/**
 * The postfix expression ending just before `end` (`join.parentColumns`,
 * `keys.filter(Boolean)`, `rowKeyColumnList(k)`), and where it starts.
 */
function receiverBefore(
  code: string,
  end: number,
): { start: number; text: string } {
  let i = end;
  const backOverSpace = (at: number) => {
    while (at > 0 && /\s/.test(code[at - 1])) at--;
    return at;
  };
  i = backOverSpace(i);
  const stop = i;
  for (;;) {
    const c = code[i - 1];
    if (c === ')' || c === ']') {
      const open = openOf(code, i - 1);
      if (open < 0) break;
      i = open;
      // A call or index applies to whatever stands right before it.
      const k = backOverSpace(i);
      if (k > 0 && /[\w$)\]]/.test(code[k - 1])) {
        i = k;
        continue;
      }
      break;
    }
    if (c !== undefined && /[\w$]/.test(c)) {
      while (i > 0 && /[\w$]/.test(code[i - 1])) i--;
      let k = backOverSpace(i);
      if (code[k - 1] === '.') {
        k--;
        if (code[k - 1] === '?') k--;
        i = backOverSpace(k);
        continue;
      }
    }
    break;
  }
  return { start: i, text: code.slice(i, stop) };
}

// `[0]`, `?.[0]` and `.at(0)` / `?.at(0)`, any whitespace between.
const INDEX_ZERO = /(?:\?\.\s*)?\[\s*0\s*\]|\??\.\s*at\s*\(\s*0\s*\)/g;

export interface KeyHit {
  line: number;
  text: string;
  /** The receiver is the right side of `??` / `||`: a fallback to it. */
  fallback: boolean;
}

/**
 * Every first-element read of key data in `code`: `[0]`, `?.[0]` or
 * `.at(0)` on an expression that mentions key data ({@link keyLocals} or
 * {@link KEY_API}), and `const [first] = <key data>`.
 */
export function keyIndexZeroHits(code: string): KeyHit[] {
  const tainted = keyLocals(code);
  const hits: KeyHit[] = [];
  const lineOf = (at: number) => code.slice(0, at).split('\n').length;
  for (const m of code.matchAll(INDEX_ZERO)) {
    const receiver = receiverBefore(code, m.index);
    if (
      !receiver.text ||
      !mentionsKey(valueText(receiver.text, tainted), tainted)
    )
      continue;
    const before = code.slice(0, receiver.start).trimEnd();
    hits.push({
      line: lineOf(m.index),
      text: (receiver.text + m[0]).replace(/\s+/g, ' '),
      fallback: /(?:\?\?|\|\|)$/.test(before),
    });
  }
  for (const m of code.matchAll(
    /\b(?:const|let|var)\s*\[\s*[A-Za-z_$][\w$]*\s*,?\s*\]\s*=([^;]*)/g,
  )) {
    if (mentionsKey(valueText(m[1], tainted), tainted)) {
      hits.push({
        line: lineOf(m.index),
        text: m[0].replace(/\s+/g, ' '),
        fallback: false,
      });
    }
  }
  return hits;
}

/**
 * `code` with every local renamed to `local1`, `local2`, …: each name a
 * `const` / `let` / `var`, `function`, parameter or destructuring alias
 * binds, at every use not reached through a `.`. Key properties read
 * through an object (`join.parentColumns`) and types keep their names,
 * because a rename cannot change them. The result need not compile; it is
 * what a copy of the code with other local names looks like to the scan.
 */
export function renameLocals(code: string): string {
  const names = new Set<string>();
  for (const m of code.matchAll(
    /\b(?:const|let|var|function)\s+([A-Za-z_$][\w$]*)/g,
  )) {
    names.add(m[1]);
  }
  // Parameter lists: `function f(…)`, `(…) =>`, `x =>`.
  const lists: string[] = [];
  for (const m of code.matchAll(
    /\bfunction\s*[A-Za-z_$]?[\w$]*\s*(?:<[^>]*>)?\s*\(/g,
  )) {
    const open = m.index + m[0].length - 1;
    const close = closeOf(code, open);
    if (close > open) lists.push(code.slice(open + 1, close));
  }
  for (let at = code.indexOf('=>'); at >= 0; at = code.indexOf('=>', at + 2)) {
    let end = at;
    while (end > 0 && /\s/.test(code[end - 1])) end--;
    // Skip a return-type annotation: `(a: T): R =>`.
    const typed = /\)\s*:[^()=]*$/.exec(
      code.slice(Math.max(0, end - 200), end),
    );
    if (typed) end = end - typed[0].length + 1;
    if (code[end - 1] === ')') {
      const open = openOf(code, end - 1);
      if (open >= 0) lists.push(code.slice(open + 1, end - 1));
    } else {
      const m = /([A-Za-z_$][\w$]*)$/.exec(code.slice(0, end));
      if (m) names.add(m[1]);
    }
  }
  for (const list of lists) {
    for (const p of splitTopLevel(list)) {
      const m = /^\s*(?:\.\.\.)?([A-Za-z_$][\w$]*)/.exec(p);
      if (m) names.add(m[1]);
      // Aliases inside a destructured parameter: `{ rowKey: rk }`.
      for (const a of p.matchAll(/[\w$]+\s*:\s*([A-Za-z_$][\w$]*)\s*[,}=]/g)) {
        names.add(a[1]);
      }
    }
  }
  for (const reserved of ['this', 'arguments', 'undefined', 'async']) {
    names.delete(reserved);
  }
  let out = code;
  let n = 0;
  for (const name of names) {
    n++;
    out = out.replace(
      new RegExp(
        String.raw`(?<![\w$.])${name.replace(/\$/g, '\\$')}(?![\w$])`,
        'g',
      ),
      `local${n}`,
    );
  }
  return out;
}

/**
 * `source` with every comment replaced by spaces (newlines kept), walking
 * string, character and template literals (with `${…}` nesting) so comment
 * markers inside them are left alone. Regex literals are not recognised; a
 * `//` inside one would blank the rest of its line, which can only hide a
 * hit, so keep such regexes out of key-handling lines.
 */
export function stripComments(source: string): string {
  let out = '';
  let i = 0;
  // Stack of brace depths, one per open `${` in a template literal.
  const templates: number[] = [];
  let depth = 0;
  const n = source.length;
  const blank = (s: string) => s.replace(/[^\n]/g, ' ');
  const readQuoted = (quote: string) => {
    let j = i + 1;
    while (j < n && source[j] !== quote && source[j] !== '\n') {
      j += source[j] === '\\' ? 2 : 1;
    }
    out += source.slice(i, j + 1);
    i = j + 1;
  };
  const readTemplate = () => {
    // From just after a backtick or a closing `}` of `${…}`.
    let j = i;
    while (j < n) {
      if (source[j] === '\\') {
        j += 2;
        continue;
      }
      if (source[j] === '`') {
        out += source.slice(i, j + 1);
        i = j + 1;
        return;
      }
      if (source[j] === '$' && source[j + 1] === '{') {
        out += source.slice(i, j + 2);
        i = j + 2;
        templates.push(depth);
        depth = 0;
        return;
      }
      j++;
    }
    out += source.slice(i);
    i = n;
  };
  while (i < n) {
    const c = source[i];
    const next = source[i + 1];
    if (c === '/' && next === '/') {
      const end = source.indexOf('\n', i);
      const stop = end === -1 ? n : end;
      out += blank(source.slice(i, stop));
      i = stop;
    } else if (c === '/' && next === '*') {
      const end = source.indexOf('*/', i + 2);
      const stop = end === -1 ? n : end + 2;
      out += blank(source.slice(i, stop));
      i = stop;
    } else if (c === '"' || c === "'") {
      readQuoted(c);
    } else if (c === '`') {
      out += c;
      i++;
      readTemplate();
    } else if (c === '{') {
      depth++;
      out += c;
      i++;
    } else if (c === '}' && depth === 0 && templates.length > 0) {
      depth = templates.pop() ?? 0;
      out += c;
      i++;
      readTemplate();
    } else {
      if (c === '}') depth--;
      out += c;
      i++;
    }
  }
  return out;
}

const RULES: Rule[] = [
  {
    id: 'key-list-index-zero',
    hits: keyIndexZeroHits,
    guidance:
      'A composite key or FK has more than one column. Pair every column (keyEqualityFilter, rowKeyFilter) or refuse — never take [0].',
    allow: {
      'utils/child-query.ts': {
        count: 2,
        why: 'The single-column arm of buildChildBatchRequest, entered only when childColumns.length === 1 and checked to pair with exactly one parent column.',
      },
      'utils/crud-helpers.ts': {
        count: 2,
        why: 'keyFilter returns the single equality only when columns.length === 1; the composite arm ANDs every column.',
      },
      'utils/row-identity.ts': {
        count: 1,
        why: 'resolveRowKey maps a scalar key only after throwing unless columns.length === 1.',
      },
      'utils/table-search.ts': {
        count: 1,
        why: 'resolveSearchParentKey returns rowKey[0] only when rowKey.length === 1, and throws for a composite key.',
      },
    },
  },
  {
    // The shape of edit-db's shipped bug: FALLING BACK to the first column
    // when a lookup failed. No allowlist: there is no correct reason.
    id: 'key-list-index-zero-fallback',
    hits: (code) => keyIndexZeroHits(code).filter((hit) => hit.fallback),
    guidance:
      'Falling back to the first key column turns an unresolved pairing into a confident wrong answer. Throw or return null instead.',
    allow: {},
  },
  {
    // A literal 'id' used as a fallback KEY. There is no guarantee a table
    // has a column called id.
    id: 'hardcoded-id-identity',
    hits: (code) => findHits(code, /\?\?\s*\[?\s*['"`]id['"`]\s*\]?/g),
    guidance:
      'There is no guarantee a table has a column called "id". Refuse to build the query instead of guessing a key column.',
    allow: {},
  },
  {
    // A key that DEFAULTS to 'id' (`rowKey = 'id'`, `PRIMARY_KEYS = ['id']`):
    // a keyless table then collapses every row onto `"undefined"`, and a
    // renamed key targets a column that is not there.
    id: 'id-key-default',
    hits: (code) =>
      findHits(
        code,
        /\b\w*(?:key|Key|KEY)\w*\b[^=\n;(){}]*?=\s*\[?\s*['"`]id['"`]\s*\]?/g,
      ),
    guidance:
      'A key column defaults to the schema\'s primary key (usePolicy(table).primaryKeys, useDbSchema), or to nothing: a keyless table is identified by row index and refuses keyed writes.',
    allow: {},
  },
];

export function findHits(code: string, pattern: RegExp): Hit[] {
  const hits: Hit[] = [];
  pattern.lastIndex = 0;
  for (const match of code.matchAll(pattern)) {
    const line = code.slice(0, match.index).split('\n').length;
    hits.push({ line, text: match[0].replace(/\s+/g, ' ') });
  }
  return hits;
}

const SOURCE_FILES = Object.entries(RAW_SOURCES).map(([path, text]) => ({
  rel: path.replace(/^\/src\//, ''),
  code: stripComments(text),
}));

describe('composite-PK hygiene (@bifrostql/react)', () => {
  it('scans the source tree', () => {
    // A walk that found nothing would pass every rule below.
    expect(SOURCE_FILES.some((f) => f.rel === 'utils/row-identity.ts')).toBe(
      true,
    );
    expect(SOURCE_FILES.length).toBeGreaterThan(50);
  });

  for (const rule of RULES) {
    it(`no unreviewed \`${rule.id}\` under packages/@bifrostql/react/src`, () => {
      const offenders: string[] = [];
      const miscounted: string[] = [];
      for (const { rel, code } of SOURCE_FILES) {
        const hits = rule.hits(code);
        const allowed = rule.allow[rel];
        if (allowed) {
          if (hits.length !== allowed.count) {
            miscounted.push(
              `  ${rel}: ${hits.length} hit(s), allowlisted ${allowed.count}\n` +
                hits.map((h) => `    :${h.line} ${h.text}`).join('\n'),
            );
          }
          continue;
        }
        for (const hit of hits)
          offenders.push(`  ${rel}:${hit.line}\n    ${hit.text}`);
      }
      if (offenders.length > 0 || miscounted.length > 0) {
        throw new Error(
          `Found unreviewed use(s) of \`${rule.id}\`.\n${rule.guidance}\n` +
            `If a site is genuinely correct, allowlist its file in pk-hygiene.test.ts WITH ` +
            `the invariant that makes the first element the whole answer, and its hit count.\n` +
            [...offenders, ...miscounted].join('\n'),
        );
      }
    });
  }

  it('anchors every allowlist entry on a positive hit count in a file that exists', () => {
    // A stale entry re-opens a rule for a path that gets recreated later,
    // and a zero count would excuse nothing while looking like coverage.
    const known = new Set(SOURCE_FILES.map((f) => f.rel));
    const problems: string[] = [];
    let total = 0;
    for (const rule of RULES) {
      for (const [file, allowed] of Object.entries(rule.allow)) {
        if (!known.has(file)) problems.push(`${rule.id} -> ${file} (missing)`);
        if (allowed.count < 1)
          problems.push(`${rule.id} -> ${file} (count < 1)`);
        if (allowed.why.trim().length < 20)
          problems.push(`${rule.id} -> ${file} (no reason)`);
        total += allowed.count;
      }
    }
    expect(problems).toEqual([]);
    expect(total).toBe(6);
  });

  it('still catches every allowlisted site in a copy with every local renamed', () => {
    // The scan follows key data, not names: a copy of each reviewed site
    // under other local names, as a new file would hold it, is caught too.
    const rule = RULES[0];
    const caught: Record<string, number> = {};
    const renamedAny: string[] = [];
    for (const file of Object.keys(rule.allow)) {
      const code = SOURCE_FILES.find((f) => f.rel === file)!.code;
      const renamed = renameLocals(code);
      if (renamed !== code) renamedAny.push(file);
      caught[file] = rule.hits(renamed).length;
    }
    // The renamer changed every file (a no-op would prove nothing) ...
    expect(renamedAny.sort()).toEqual(Object.keys(rule.allow).sort());
    // ... and the renamed copies hold exactly the reviewed hits.
    expect(caught).toEqual(
      Object.fromEntries(
        Object.entries(rule.allow).map(([file, allowed]) => [
          file,
          allowed.count,
        ]),
      ),
    );
  });
});

describe('pk-hygiene scanner', () => {
  const hits = (code: string) => keyIndexZeroHits(stripComments(code));

  it('finds a hit split across lines', () => {
    expect(hits('f(rowKey\n  [0])')).toHaveLength(1);
    expect(hits('f(parentColumns\n?.at(0))')).toHaveLength(1);
  });

  it('does not let a // inside a literal hide the code after it', () => {
    expect(hits(`const u = 'http://x'; g(t.primaryKeys[0]);`)).toHaveLength(1);
    expect(
      hits('const u = `a//${b}`; g(join.sourceColumnNames[0]);'),
    ).toHaveLength(1);
  });

  it('scans code inside a template expression and ignores comments', () => {
    expect(hits('`${t.keyColumns[0]}`')).toHaveLength(1);
    expect(hits('// rowKey[0]\n/* primaryKeys[0] */ x')).toHaveLength(0);
  });

  it('follows key data into locals of any name', () => {
    expect(hits('const zz = join.parentColumns;\nuse(zz[0]);')).toHaveLength(1);
    expect(hits('function q(k: RowKeyColumns) { return k[0]; }')).toHaveLength(
      1,
    );
    expect(
      hits(
        'const { primaryKeys: p } = table;\nconst c = p.filter(Boolean);\nc.at(0);',
      ),
    ).toHaveLength(1);
    expect(hits('const [first] = table.primaryKeys;')).toHaveLength(1);
    expect(
      hits(
        'function head(xs: readonly string[]) { return xs[0]; }\nhead(table.primaryKeys);',
      ),
    ).toHaveLength(1);
    expect(
      hits(
        'function cols(z: RowKeyColumns) { return typeof z === "string" ? [z] : z; }\nconst w = cols(opts.k);\nw[0];',
      ),
    ).toHaveLength(1);
  });

  it('does not flag values derived from key data that are not key columns', () => {
    expect(
      hits(
        [
          "q.queryKey[0] === 'bifrost'",
          'segments[0]',
          'filterableColumns[0]?.field',
          'const terms = keys.map((c) => ({ [c]: 1 }));',
          'const keys = rowKeyColumnList(rowKey);',
          'terms.length === 1 ? terms[0] : { _and: terms }',
          'rowIdentity(row, rowKey)[0]',
          "const QUERY = 'x { sourceColumnNames }';",
          'QUERY[0]',
        ].join('\n'),
      ),
    ).toHaveLength(0);
  });

  it('flags a fallback to the first column, and to a literal id', () => {
    const fallback = RULES[1].hits;
    expect(fallback('a ?? join.destinationColumnNames[0]')).toHaveLength(1);
    expect(fallback('const k = join.destinationColumnNames[0]')).toHaveLength(
      0,
    );
    expect(RULES[2].hits("const k = col ?? 'id'")).toHaveLength(1);
  });

  it('flags a key that defaults to id, not a comparison with it', () => {
    const idDefault = (code: string) => RULES[3].hits(stripComments(code));
    expect(idDefault("const { rowKey: rk = 'id' } = options;")).toHaveLength(1);
    expect(idDefault("function f({ rowKey = 'id' }) {}")).toHaveLength(1);
    expect(
      idDefault("const DEFAULT_PRIMARY_KEYS: readonly string[] = ['id'];"),
    ).toHaveLength(1);
    expect(idDefault("if (key === 'id') return;")).toHaveLength(0);
    expect(idDefault("const idField = 'id';")).toHaveLength(0);
  });

  it('renames locals but not properties read through an object', () => {
    expect(
      renameLocals('function f(rowKey: RowKeyColumns) { return join.rowKey; }'),
    ).toBe('function local1(local2: RowKeyColumns) { return join.rowKey; }');
  });
});
