/**
 * Hygiene guard for `.claude/rules/composite-pk-compliance.md`, for
 * `@bifrostql/react`. Modelled on edit-db's `src/lib/pk-hygiene.test.ts`.
 *
 * Tables can have composite primary keys and composite foreign keys. Taking
 * the FIRST element of a key or FK column list drops the rest and targets
 * the wrong rows, and it never fails loudly. This walks
 * packages/@bifrostql/react/src and fails on those shapes.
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

interface Allow {
  /** Hits this file holds; the test fails on more or fewer. */
  count: number;
  why: string;
}

interface Rule {
  id: string;
  pattern: RegExp;
  guidance: string;
  allow: Record<string, Allow>;
}

// `x[0]`, `x?.[0]` and `x.at(0)`, with any whitespace (newlines included)
// between the parts.
const INDEX_ZERO = String.raw`\s*(?:(?:\?\.\s*)?\[\s*0\s*\]|\??\.\s*at\s*\(\s*0\s*\))`;

// Names that hold a key or FK column list: the schema's own properties
// (primaryKeys, sourceColumnNames, …), react's key options (rowKey,
// parentKeyField, childFilterField), a bare `columns` (the key-column list in
// row-identity and crud-helpers), key-ish `…Columns` lists and any
// `…ColumnNames`. Display column lists (`filterableColumns`) and react-query's
// `queryKey` are not key lists and do not match.
const KEY_LIST = String.raw`\b(?:primaryKeys|rowKey|parentKeyField|childFilterField|columns|(?:key|pk|fk|parent|child|source|destination|target|junctionSource|junctionTarget|primaryKey|parentKey|childKey|destinationKey|sourceKey)Columns|\w*ColumnNames)\b`;

const RULES: Rule[] = [
  {
    id: 'key-list-index-zero',
    pattern: new RegExp(KEY_LIST + INDEX_ZERO, 'g'),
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
    pattern: new RegExp(String.raw`\?\?\s*[\w.]*` + KEY_LIST + INDEX_ZERO, 'g'),
    guidance:
      'Falling back to the first key column turns an unresolved pairing into a confident wrong answer. Throw or return null instead.',
    allow: {},
  },
  {
    // A literal 'id' used as a fallback KEY. There is no guarantee a table
    // has a column called id.
    id: 'hardcoded-id-identity',
    pattern: /\?\?\s*\[?\s*['"`]id['"`]\s*\]?/g,
    guidance:
      'There is no guarantee a table has a column called "id". Refuse to build the query instead of guessing a key column.',
    allow: {},
  },
];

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

export function findHits(
  code: string,
  pattern: RegExp,
): { line: number; text: string }[] {
  const hits: { line: number; text: string }[] = [];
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
        const hits = findHits(code, rule.pattern);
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
});

describe('pk-hygiene scanner', () => {
  const keyList = RULES[0].pattern;

  it('finds a hit split across lines', () => {
    expect(findHits(stripComments('f(rowKey\n  [0])'), keyList)).toHaveLength(
      1,
    );
    expect(
      findHits(stripComments('f(parentColumns\n?.at(0))'), keyList),
    ).toHaveLength(1);
  });

  it('does not let a // inside a literal hide the code after it', () => {
    const code = stripComments(`const u = 'http://x'; g(primaryKeys[0]);`);
    expect(findHits(code, keyList)).toHaveLength(1);
    const tpl = stripComments('const u = `a//${b}`; g(sourceColumnNames[0]);');
    expect(findHits(tpl, keyList)).toHaveLength(1);
  });

  it('scans code inside a template expression and ignores comments', () => {
    expect(findHits(stripComments('`${keyColumns[0]}`'), keyList)).toHaveLength(
      1,
    );
    expect(
      findHits(stripComments('// rowKey[0]\n/* primaryKeys[0] */ x'), keyList),
    ).toHaveLength(0);
  });

  it('does not flag a react-query cache key or a non-key list', () => {
    expect(
      findHits(
        "q.queryKey[0] === 'bifrost'; segments[0]; sort[0]; filterableColumns[0]?.field",
        keyList,
      ),
    ).toHaveLength(0);
  });

  it('flags a fallback to the first column and to a literal id', () => {
    expect(
      findHits('a ?? join.destinationColumnNames[0]', RULES[1].pattern),
    ).toHaveLength(1);
    expect(findHits("const k = col ?? 'id'", RULES[2].pattern)).toHaveLength(1);
  });
});
