import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { printScopeText } from './data-table';

// Read from disk: the Tailwind plugin turns a `?raw` stylesheet import empty.
const source = (path: string) => readFileSync(`${process.cwd()}/src/${path}`, 'utf8');
const globalsCss = source('globals.css');
const dataTableSource = source('components/data-table.tsx');
const mainFrameSource = source('main-frame.tsx');
const headerSource = source('header.tsx');

/**
 * R1-10: printing the grid printed the screen: the table list, the toolbar,
 * checkboxes and pager, and only the rows inside the grid's one-screen scroll
 * box. jsdom has no print media, so this pins the stylesheet and the markers;
 * the Desktop UI E2E print spec checks the PDF Chromium actually prints.
 */
function printBlock(css: string): string {
  const start = css.indexOf('@media print');
  expect(start).toBeGreaterThan(-1);
  let depth = 0;
  for (let i = css.indexOf('{', start); i < css.length; i++) {
    if (css[i] === '{') depth++;
    else if (css[i] === '}' && --depth === 0) return css.slice(start, i + 1);
  }
  throw new Error('unterminated @media print block');
}

describe('grid print styles', () => {
  const print = printBlock(globalsCss);

  it('hides marked chrome and shows the print-only scope line in print only', () => {
    expect(print).toMatch(/\[data-print="hide"\]\s*\{\s*display: none !important/);
    expect(print).toMatch(/\[data-print="only"\]\s*\{\s*display: block !important/);
    expect(globalsCss.slice(0, globalsCss.indexOf('@media print'))).toMatch(/\[data-print="only"\]\s*\{\s*display: none/);
  });

  it('un-clips every ancestor of the grid so all its rows reach the paper', () => {
    const ancestors = /\*:has\(table\[data-print="grid"\]\)[^{]*\{([^}]*)\}/.exec(print)?.[1] ?? '';
    expect(ancestors).toMatch(/overflow: visible !important/);
    expect(ancestors).toMatch(/height: auto !important/);
    expect(ancestors).toMatch(/max-height: none !important/);
    // The grid body's screen band (contain: size) would print one band of rows.
    expect(ancestors).toMatch(/contain: none !important/);
  });

  // R2-10: overflow-wrap: anywhere let every column shrink to one glyph, so
  // headers printed as letter stacks ("I/d", "Ema/il") and emails split.
  it('breaks printed headers between words only and never sizes cells to one glyph', () => {
    expect(print).not.toMatch(/overflow-wrap:\s*anywhere/);
    expect(print).toMatch(/table\[data-print="grid"\] th \{[^}]*overflow-wrap: normal !important/);
    expect(print).toMatch(/table\[data-print="grid"\] :is\(th, td\) \{[^}]*overflow-wrap: break-word !important/);
  });

  it('hides the controls a cell renders beside its data', () => {
    const columnsSource = source('hooks/useDataTable.tsx');
    const viewerSource = source('components/content-viewer.tsx');
    // Every "Open in side column" button and the child-count chip's icon.
    const sideButtons = columnsSource.match(/aria-label="Open in side column"\s+data-print="hide"/g)?.length ?? 0;
    expect(sideButtons).toBe(columnsSource.match(/aria-label="Open in side column"/g)?.length);
    expect(sideButtons).toBeGreaterThanOrEqual(2);
    expect(columnsSource).toContain('<List className="size-3" data-print="hide" />');
    // The content viewer's expanders all come from one marked button.
    expect(viewerSource.match(/aria-label="Expand content"/g)?.length).toBe(1);
    expect(viewerSource).toMatch(/data-print="hide"[\s\S]{0,200}aria-label="Expand content"/);
  });

  it('marks the chrome it hides and the grid it prints', () => {
    expect(dataTableSource).toContain('data-print="grid"');
    expect(dataTableSource.match(/data-print="hide"/g)?.length).toBeGreaterThanOrEqual(2); // toolbar, pager
    expect(mainFrameSource).toMatch(/<nav aria-label="Tables" data-print="hide"/);
    expect(headerSource.match(/data-print="hide"/g)?.length).toBeGreaterThanOrEqual(3); // back, search, Home/Add
  });
});

describe('printScopeText', () => {
  it('names the rows the printout holds and the whole count', () => {
    expect(printScopeText(1, 16, 16, 252, 16)).toBe('Printed rows 17–32 of 252, page 2 of 16, with the grid\'s sort and filters.');
  });

  it('counts a short last page by the rows it has, not the page size', () => {
    expect(printScopeText(15, 16, 12, 252, 16)).toBe('Printed rows 241–252 of 252, page 16 of 16, with the grid\'s sort and filters.');
  });

  it('drops the page part for a one-page grid and says when it is empty', () => {
    expect(printScopeText(0, 50, 7, 7, 1)).toBe('Printed rows 1–7 of 7, with the grid\'s sort and filters.');
    expect(printScopeText(0, 50, 0, 0, 0)).toBe('Printed rows: none (the grid is empty).');
  });
});
