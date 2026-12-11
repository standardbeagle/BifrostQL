/**
 * One display-name humanizer for the whole client chain.
 *
 * A legacy `tblOrderHdr` table read "Order Hdr" in edit-db's table list but
 * "Tbl Order Hdr" in the desktop UI's ER diagram and form builder, because each
 * surface split names into words with its own copy. The copies are gone:
 * `@bifrostql/react`'s `humanizeName` / `humanizeTableName`
 * (`packages/@bifrostql/react/src/utils/display-names.ts`) is the only one.
 *
 * This scan reads every source file of the three client packages and fails on
 * a new copy. It is anchored on what a name splitter has to do to the data,
 * not on what it is called: turn a lower/upper-case boundary into a space
 * (`.replace(/([a-z])([A-Z])/g, '$1 $2')`), which every copy needed to read
 * `OrderHdr` as two words. Underscores to spaces alone is not a hit: keys are
 * normalised that way (connection-string keywords) without being displayed.
 * Comments are stripped by a scanner that walks
 * string and template literals, and each file is scanned as one string, so a
 * call wrapped across lines is still found.
 */
import { describe, it, expect } from 'vitest';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '../../../..');

/** The client packages whose displays must agree (.claude/rules/clients.md). */
const SCANNED_ROOTS = [
    'examples/edit-db/src',
    'src/BifrostQL.UI/frontend/src',
    'packages/@bifrostql/react/src',
];

/** The shared helper: its three boundary splits are the whole allowance. */
const ALLOW: Record<string, { count: number; why: string }> = {
    'packages/@bifrostql/react/src/utils/display-names.ts': {
        count: 3,
        why: 'The one humanizer: camelCase, acronym and letter-to-digit boundaries become word breaks.',
    },
};

/**
 * `source` with every comment replaced by spaces (newlines kept), walking
 * string, character and template literals (with `${…}` nesting) so comment
 * markers inside them are left alone.
 */
export function stripComments(source: string): string {
    let out = '';
    let i = 0;
    const templates: number[] = [];
    let depth = 0;
    const n = source.length;
    const blank = (s: string) => s.replace(/[^\n]/g, ' ');
    const readQuoted = (quote: string) => {
        let j = i + 1;
        while (j < n && source[j] !== quote && source[j] !== '\n') j += source[j] === '\\' ? 2 : 1;
        out += source.slice(i, j + 1);
        i = j + 1;
    };
    const readTemplate = () => {
        let j = i;
        while (j < n) {
            if (source[j] === '\\') { j += 2; continue; }
            if (source[j] === '`') { out += source.slice(i, j + 1); i = j + 1; return; }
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

// A regex literal on one line, then (across any whitespace, newlines included)
// the replacement string.
const REGEX_ARG = String.raw`\/((?:\\.|\[(?:\\.|[^\]\n])*\]|[^\/\n\\\[])+)\/[a-z]*`;
const STRING_ARG = String.raw`(['"\x60])((?:\\.|(?!\2).)*)\2`;
const REPLACE_CALL = new RegExp(String.raw`\.replace(?:All)?\(\s*${REGEX_ARG}\s*,\s*${STRING_ARG}`, 'g');

export interface Hit { line: number; text: string }

/** Name-splitting `replace` calls in already comment-stripped code. */
export function nameSplitHits(code: string): Hit[] {
    const hits: Hit[] = [];
    for (const m of code.matchAll(REPLACE_CALL)) {
        const [, pattern, , replacement] = m;
        const caseBoundary = /a-z/.test(pattern) && /A-Z/.test(pattern) && /\$\d\s+\$\d/.test(replacement);
        if (!caseBoundary) continue;
        hits.push({ line: code.slice(0, m.index).split('\n').length, text: m[0].replace(/\s+/g, ' ') });
    }
    return hits;
}

/** The shared number formatter: its one constructor call is the whole allowance. */
const NUMBER_ALLOW: Record<string, { count: number; why: string }> = {
    'packages/@bifrostql/react/src/utils/number-display.ts': {
        count: 1,
        why: 'The one number display formatter, cached per option set.',
    },
};

const NUMBER_FORMAT_CALL = /\bIntl\s*\.\s*NumberFormat\s*\(/g;

/** `Intl.NumberFormat(...)` constructions (with or without `new`) in comment-stripped code. */
export function numberFormatHits(code: string): Hit[] {
    return [...code.matchAll(NUMBER_FORMAT_CALL)].map((m) => ({
        line: code.slice(0, m.index).split('\n').length,
        text: m[0],
    }));
}

function walk(dir: string, files: string[] = []): string[] {
    for (const entry of readdirSync(dir)) {
        if (entry === 'node_modules' || entry.startsWith('.')) continue;
        const full = join(dir, entry);
        if (statSync(full).isDirectory()) walk(full, files);
        else if (/\.(ts|tsx)$/.test(entry) && !/\.(test|spec|stories)\.(ts|tsx)$/.test(entry)) files.push(full);
    }
    return files;
}

const SOURCE_FILES = SCANNED_ROOTS.flatMap((root) => walk(join(REPO_ROOT, root))).map((file) => ({
    rel: relative(REPO_ROOT, file).split('\\').join('/'),
    code: stripComments(readFileSync(file, 'utf8')),
}));

describe('display-name hygiene', () => {
    it('scans all three client packages', () => {
        for (const root of SCANNED_ROOTS)
            expect(SOURCE_FILES.filter((f) => f.rel.startsWith(root + '/')).length).toBeGreaterThan(20);
    });

    it('has no humanizer outside @bifrostql/react display-names.ts', () => {
        const problems: string[] = [];
        for (const { rel, code } of SOURCE_FILES) {
            const hits = nameSplitHits(code);
            const allowed = ALLOW[rel];
            if (allowed) {
                if (hits.length !== allowed.count)
                    problems.push(`  ${rel}: ${hits.length} hit(s), allowlisted ${allowed.count}`);
                continue;
            }
            for (const h of hits) problems.push(`  ${rel}:${h.line}\n    ${h.text}`);
        }
        if (problems.length > 0)
            throw new Error(
                'Found a table/column name humanizer outside @bifrostql/react. Import humanizeName ' +
                    '(columns) or humanizeTableName (tables) from @bifrostql/react instead, so every ' +
                    'surface shows the same label.\n' + problems.join('\n'),
            );
    });

    it('builds no Intl.NumberFormat outside @bifrostql/react number-display.ts', () => {
        const problems: string[] = [];
        for (const { rel, code } of SOURCE_FILES) {
            const hits = numberFormatHits(code);
            const allowed = NUMBER_ALLOW[rel];
            if (allowed) {
                if (hits.length !== allowed.count)
                    problems.push(`  ${rel}: ${hits.length} hit(s), allowlisted ${allowed.count}`);
                continue;
            }
            for (const h of hits) problems.push(`  ${rel}:${h.line}\n    ${h.text}`);
        }
        if (problems.length > 0)
            throw new Error(
                'Found a number formatter outside @bifrostql/react. Display numbers with ' +
                    'formatNumberForDisplay / formatCellForDisplay from @bifrostql/react, so money and ' +
                    'decimals read the same on every screen (exports stay raw).\n' + problems.join('\n'),
            );
    });

    it('anchors the allowlist on a positive hit count in a file that exists', () => {
        for (const [file, allowed] of [...Object.entries(ALLOW), ...Object.entries(NUMBER_ALLOW)]) {
            expect(SOURCE_FILES.some((f) => f.rel === file), file).toBe(true);
            expect(allowed.count).toBeGreaterThan(0);
        }
    });

    describe('the pattern', () => {
        const scan = (src: string) => nameSplitHits(stripComments(src));
        it.each([
            ['camelCase split', `const f = (n) => n.replace(/([a-z])([A-Z])/g, '$1 $2');`],
            ['digit split', `x.replace(/([a-z\\d])([A-Z])/g, "$1 $2")`],
            ['acronym split', `x.replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')`],
            ['replaceAll', `x.replaceAll(/([a-z])([A-Z])/g, "$1 $2")`],
            ['wrapped across lines', `x.replace(\n  /([a-z])([A-Z])/g,\n  '$1 $2',\n)`],
            ['renamed locals', `const q = (zz) => zz.replace(/([a-z])([A-Z])/g, \`$1 $2\`);`],
            ['a // inside a literal on the line', `const u = '//'; x.replace(/([a-z])([A-Z])/g, '$1 $2')`],
            ['a // inside a literal on the anchor line', `x.replace(/([a-z])([A-Z])/g, '$1 $2' + '//')`],
        ])('catches a %s', (_, src) => {
            expect(scan(src)).toHaveLength(1);
        });

        it.each([
            ['snake_case conversion', `x.replace(/([a-z])([A-Z])/g, '$1_$2')`],
            ['a commented-out copy', `// x.replace(/([a-z])([A-Z])/g, '$1 $2')`],
            ['underscore to nothing', `x.replace(/_/g, '')`],
            ['a key normalised with spaces', `k.trim().toLowerCase().replace(/[_-]+/g, ' ')`],
            ['image mime', `m.replace('image/', '')`],
        ])('ignores %s', (_, src) => {
            expect(scan(src)).toHaveLength(0);
        });
    });

    describe('the number pattern', () => {
        const scan = (src: string) => numberFormatHits(stripComments(src));
        it.each([
            ['new', `const f = new Intl.NumberFormat(undefined, { maximumFractionDigits: 2 });`],
            ['no new', `Intl.NumberFormat('en').format(x)`],
            ['wrapped', `new Intl\n  .NumberFormat(\n undefined)`],
            ['after a // literal', `const u = '//'; const f = new Intl.NumberFormat();`],
        ])('catches %s', (_, src) => {
            expect(scan(src)).toHaveLength(1);
        });
        it.each([
            ['a type', `const m = new Map<string, Intl.NumberFormat>();`],
            ['an options type', `const o: Intl.NumberFormatOptions = {};`],
            ['a comment', `// new Intl.NumberFormat()`],
        ])('ignores %s', (_, src) => {
            expect(scan(src)).toHaveLength(0);
        });
    });
});
