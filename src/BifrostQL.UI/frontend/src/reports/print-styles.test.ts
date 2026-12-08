import { describe, expect, it } from 'vitest';
import appCss from '../app.css?raw';

/**
 * The report's print contract, read from the shipped stylesheet. This test used
 * to assert a string literal it declared itself ("kept in sync with app.css"),
 * so it passed whatever app.css said, and print was broken unseen: the dark
 * theme's light text printed near-invisible on paper and the whole shell
 * printed around a one-screen clipped report. The browser half (what actually
 * paints in print media) is pinned by the Desktop UI E2E saved-objects spec.
 */
function printBlock(css: string): string {
  // Every @media print block, joined: the palette's (unlayered, at the top)
  // and the shell's (in app-shell).
  const blocks: string[] = [];
  for (let start = css.indexOf('@media print'); start >= 0; start = css.indexOf('@media print', start + 1)) {
    let depth = 0;
    for (let i = css.indexOf('{', start); i < css.length; i++) {
      if (css[i] === '{') depth++;
      else if (css[i] === '}' && --depth === 0) { blocks.push(css.slice(start, i + 1)); break; }
    }
  }
  expect(blocks.length).toBeGreaterThan(0);
  return blocks.join('\n').replace(/\/\*[\s\S]*?\*\//g, '');
}

const print = printBlock(appCss);
const rule = (selector: string) => {
  const match = new RegExp(`(^|[},])\\s*[^{}]*${selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}[^{}]*\\{([^}]*)\\}`).exec(print);
  return match?.[2] ?? '';
};

describe('report print styles', () => {
  it('keeps headers repeating and group boundaries intact', () => {
    expect(rule('.bifrost-report thead')).toContain('display: table-header-group');
    expect(rule('.bifrost-report tbody tr')).toContain('break-inside: avoid');
  });

  // R2-11: a group heading printed alone at the foot of a sheet.
  it('keeps a group heading with its first row and a subtotal with its last', () => {
    expect(rule('.bifrost-report .bifrost-report__band')).toMatch(/(^|;)\s*break-after: avoid/);
    expect(rule('.bifrost-report .bifrost-report__subtotal')).toMatch(/(^|;)\s*break-before: avoid/);
  });

  it('prints the report in black on white, without the shell around it', () => {
    expect(rule('.bifrost-report *')).toMatch(/color: #000 !important/);
    expect(rule('.bifrost-header')).toMatch(/display: none !important/);
    expect(rule('.bifrost-pane-sidebar')).toMatch(/display: none !important/);
  });

  it('lets a long report run onto later pages instead of one clipped screen', () => {
    const shell = rule('.app-container');
    expect(shell).toMatch(/height: auto !important/);
    expect(shell).toMatch(/overflow: visible !important/);
  });

  // R1-07: counter(pages) has a value only inside an @page margin box; an
  // in-flow ::after printed "Page 0 of 0" on every page.
  it('prints page numbers from the page box, never from an in-flow element', () => {
    const outsidePages = print.replace(/@page[^{]*\{(?:[^{}]|\{[^{}]*\})*\}/g, '');
    expect(outsidePages).not.toContain('counter(pages)');
    for (const [name, box] of [['bifrost-report-top', '@top-right'], ['bifrost-report-bottom', '@bottom-right']]) {
      const page = new RegExp(`@page ${name}\\s*\\{\\s*${box}\\s*\\{[^}]*counter\\(page\\)[^}]*counter\\(pages\\)`).test(print);
      expect(page, name).toBe(true);
    }
    expect(rule('.bifrost-report--numbered-top')).toContain('page: bifrost-report-top');
    expect(rule('.bifrost-report__page-number')).toMatch(/display: none !important/);
  });

  it('prints every pane ink on white: the palette itself turns light on paper', () => {
    const palette = /:root,\s*:root\.light\s*\{([^}]*)\}/.exec(print)?.[1] ?? '';
    expect(palette).toMatch(/--void: #fff/);
    expect(palette).toMatch(/--text-primary: #000/);
    expect(palette).toMatch(/--text-bright: #000/);
  });

  it('prints ink on white from the light theme too', () => {
    // The light theme's palette is `:root.light`, which outranks a bare
    // `:root`: a print palette on `:root` alone printed the light theme's
    // slate text and tinted surfaces. The print palette names both.
    expect(print).toMatch(/:root,\s*:root\.light\s*\{/);
    expect(appCss).toMatch(/(^|\n):root\.light\s*\{/);
  });
});
