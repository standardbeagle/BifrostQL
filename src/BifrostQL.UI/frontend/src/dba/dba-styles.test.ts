// jsdom has no layout and applies no stylesheet, so these pin the rules and classes the DBA
// pane's look depends on.
import { describe, expect, it } from 'vitest';
import monitorCss from './monitor/monitor.css?raw';
import datatoolsCss from './datatools.css?raw';

/** Declarations of the rule whose selector list is exactly `selector`, merged. */
function declarations(css: string, selector: string): Map<string, string> {
  const merged = new Map<string, string>();
  for (const match of css.replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    if (!match[1].split(',').map((s) => s.trim()).includes(selector)) continue;
    for (const part of match[2].split(';')) {
      const colon = part.indexOf(':');
      if (colon > 0) merged.set(part.slice(0, colon).trim(), part.slice(colon + 1).trim());
    }
  }
  return merged;
}

describe('DBA pane styles', () => {
  it('lets the Sessions counters wrap instead of running into each other (H-12)', () => {
    const row = declarations(monitorCss, '.dba-mon-pairs--row').get('grid-template-columns') ?? '';
    // Four equal columns put "Idle in transaction 0" over the "Blocked" label.
    expect(row).toMatch(/^repeat\(auto-(fit|fill), minmax\((\d+(\.\d+)?)rem, 1fr\)\)$/);
    expect(Number(/minmax\(([\d.]+)rem/.exec(row)![1])).toBeGreaterThanOrEqual(10);
    expect(declarations(monitorCss, '.dba-mon-pairs dd').get('white-space')).toBe('nowrap');
  });

  it('keeps one long value from widening a data-tools table (H-06)', () => {
    // A 4,000-character value stretched View diff's table far past the pane.
    const cell = declarations(datatoolsCss, '.dba-dt-table td');
    expect(cell.get('max-width')).toMatch(/^\d+(\.\d+)?rem$/);
    expect(cell.get('overflow-wrap')).toBe('anywhere');
  });

  it('gives every button in the pane a class, so none is drawn as bare text (H-13)', () => {
    const sources = import.meta.glob(['./**/*.tsx', '!./**/*.test.tsx'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;
    const bare: string[] = [];
    let buttons = 0;
    for (const [file, text] of Object.entries(sources)) {
      // The opening tag runs to the first `>` that is not part of an arrow `=>` or inside braces.
      for (const match of text.matchAll(/<button\b/g)) {
        let depth = 0;
        let end = match.index! + 7;
        for (; end < text.length; end++) {
          const ch = text[end];
          if (ch === '{') depth++;
          else if (ch === '}') depth--;
          else if (ch === '>' && depth === 0) break;
        }
        buttons++;
        if (!/\bclassName=/.test(text.slice(match.index!, end))) bare.push(`${file}:${text.slice(0, match.index).split('\n').length}`);
      }
    }
    expect(buttons).toBeGreaterThan(20);
    expect(bare).toEqual([]);
  });

  it('formats bytes in one place, so every tab labels the same number the same way (H-14)', async () => {
    const sources = import.meta.glob(['./**/*.{ts,tsx}', '!./**/*.test.{ts,tsx}'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;
    expect(Object.keys(sources)).toContain('./bytes.ts');
    // A unit list ('KB'/'KiB'/'MB'/'MiB' as a string literal) is a byte formatter.
    const formatters = Object.entries(sources)
      .filter(([, text]) => /['"](KB|KiB|MB|MiB)['"]/.test(text))
      .map(([file]) => file);
    expect(formatters).toEqual(['./bytes.ts']);
    const { formatBytes } = await import('./bytes');
    expect([formatBytes(512), formatBytes(1536), formatBytes(320 * 1024), formatBytes(250 * 1024 * 1024)])
      .toEqual(['512 B', '1.50 KiB', '320 KiB', '250 MiB']);
  });
});
