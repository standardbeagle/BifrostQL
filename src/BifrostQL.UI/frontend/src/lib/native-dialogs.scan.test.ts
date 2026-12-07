import { describe, expect, it } from 'vitest';

/**
 * UI-040: the shell asked through window.prompt / window.confirm (save, rename,
 * delete, discard, the export row cap): unstyled, page-blocking, untestable
 * dialogs that ignore the theme. The in-app replacements are `useDialogs`
 * (lib/dialogs.tsx) here and edit-db's ConfirmDialog / PromptDialog. This scan
 * keeps the browser's dialogs out of every shipped source file of the shell
 * and of edit-db.
 */
const shell = import.meta.glob(['../**/*.{ts,tsx}', '!../**/*.test.{ts,tsx}'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;
const editDb = import.meta.glob(['../../../../../examples/edit-db/src/**/*.{ts,tsx}', '!../../../../../examples/edit-db/src/**/*.test.{ts,tsx}', '!../../../../../examples/edit-db/src/**/*.stories.tsx'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;

/** Source with // and /* comments removed, string and template literals kept. */
function stripComments(source: string): string {
  let out = '';
  for (let i = 0; i < source.length; i++) {
    const c = source[i];
    const next = source[i + 1];
    if (c === '"' || c === "'" || c === '`') {
      const quote = c;
      out += c;
      for (i++; i < source.length; i++) {
        out += source[i];
        if (source[i] === '\\') { out += source[++i] ?? ''; continue; }
        if (source[i] === quote) break;
      }
    } else if (c === '/' && next === '/') {
      while (i < source.length && source[i] !== '\n') i++;
      out += '\n';
    } else if (c === '/' && next === '*') {
      i += 2;
      while (i < source.length && !(source[i] === '*' && source[i + 1] === '/')) i++;
      i++;
    } else out += c;
  }
  return out;
}

const NATIVE_DIALOG = /\bwindow\s*\.\s*(prompt|confirm|alert)\s*\(/g;

describe('native browser dialogs', () => {
  it('reads the shell and edit-db sources (the scan is not empty)', () => {
    expect(Object.keys(shell).length).toBeGreaterThan(50);
    expect(Object.keys(editDb).length).toBeGreaterThan(50);
    // Anchors: the two files that replaced the native calls are in the set.
    expect(Object.keys(shell).some((path) => path.endsWith('designer/QueryBuilderPane.tsx'))).toBe(true);
    expect(Object.keys(editDb).some((path) => path.endsWith('components/export-button.tsx'))).toBe(true);
  });

  it('are never called from shipped code', () => {
    const hits = Object.entries({ ...shell, ...editDb }).flatMap(([path, source]) =>
      [...stripComments(source).matchAll(NATIVE_DIALOG)].map((match) => `${path}: window.${match[1]}(`));
    expect(hits).toEqual([]);
  });
});
