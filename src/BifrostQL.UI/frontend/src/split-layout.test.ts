// A-04 / A-05: at 375 px the query builder's Add button and the form builder's
// order arrows sat past .bifrost-pane's clip, beside fixed-width columns. One
// rule in app.css stacks a pane's columns below the shell's 640 px breakpoint
// (H-51). jsdom does not apply app.css, so this pins the rule's text.
import { describe, expect, it } from 'vitest';
import appCss from './app.css?raw';

function declarations(media: string | null, selector: string): Map<string, string> {
  const css = appCss.replace(/\/\*[\s\S]*?\*\//g, '');
  let scope = css;
  if (media !== null) {
    const start = css.indexOf(`@media (${media})`);
    expect(start).toBeGreaterThan(-1);
    const blocks: string[] = [];
    for (let at = start; at > -1; at = css.indexOf(`@media (${media})`, at + 1)) {
      let i = css.indexOf('{', at) + 1;
      const open = i;
      for (let depth = 1; depth > 0; i++) depth += css[i] === '{' ? 1 : css[i] === '}' ? -1 : 0;
      blocks.push(css.slice(open, i - 1));
    }
    scope = blocks.join('\n');
  } else {
    scope = css.replace(/@media[^{]*\{(?:[^{}]*\{[^{}]*\})*[^{}]*\}/g, '');
  }
  const merged = new Map<string, string>();
  for (const m of scope.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    if (!m[1].split(',').map((s) => s.trim().replace(/\s+/g, ' ')).includes(selector)) continue;
    for (const part of m[2].split(';')) {
      const colon = part.indexOf(':');
      if (colon > 0) merged.set(part.slice(0, colon).trim(), part.slice(colon + 1).trim());
    }
  }
  return merged;
}

const NARROW = 'max-width: 639.98px';

describe('the narrow-window split rule', () => {
  it('lays a split out side by side on a wide window, a side at its own width', () => {
    expect(declarations(null, '.bifrost-split').get('display')).toBe('flex');
    expect(declarations(null, '.bifrost-split').get('flex-direction')).toBeUndefined();
    expect(declarations(null, '.bifrost-split__side').get('flex')).toBe('0 0 var(--bifrost-split-size, 13rem)');
    expect(declarations(null, '.bifrost-split__main').get('min-width')).toBe('0');
  });

  it('stacks the columns below 640 px, each side at the pane width, the resize handle gone', () => {
    expect(declarations(NARROW, '.bifrost-split').get('flex-direction')).toBe('column');
    expect(declarations(NARROW, '.bifrost-split').get('overflow-y')).toBe('auto');
    expect(declarations(NARROW, '.bifrost-split > .bifrost-split__side').get('flex')).toBe('0 0 auto');
    expect(declarations(NARROW, '.bifrost-split > .bifrost-split__side').get('border-right')).toBe('0');
    expect(declarations(NARROW, '.bifrost-split > .bifrost-resize-handle--col').get('display')).toBe('none');
  });

  it('turns a side after the main column round: its border faces the main column, beside or under it', () => {
    expect(declarations(null, '.bifrost-split__side--end').get('border-left')).toBe('1px solid var(--ui-border)');
    expect(declarations(null, '.bifrost-split__side--end').get('border-right')).toBe('0');
    expect(declarations(NARROW, '.bifrost-split > .bifrost-split__side--end').get('border-top')).toBe('1px solid var(--ui-border)');
    expect(declarations(NARROW, '.bifrost-split > .bifrost-split__side--end').get('border-bottom')).toBe('0');
  });

  it('gives a stacked side the pane width, whatever width a pane rule gave it', () => {
    expect(declarations(NARROW, '.bifrost-split > .bifrost-split__side').get('width')).toBe('auto');
  });

  it('uses the same breakpoint as the pane select (H-51)', () => {
    expect(declarations(NARROW, '.bifrost-header__pane-select').get('display')).toBe('block');
  });
});

// A pane's stylesheet is unlayered, so a rule in it beats app.css's layered
// split rule at any specificity: the Dashboards, Reports and Metadata panes
// each had their own 640 px copy (A-22, A-23, A-06), and a pane rule giving a
// side a width, flex or border kept it beside the editor. One copy, in app.css.
const paneCss = import.meta.glob<string>(['./**/*.css', '!./app.css'], { query: '?raw', import: 'default', eager: true });

describe('pane stylesheets', () => {
  it('finds the pane stylesheets', () => {
    expect(Object.keys(paneCss)).toEqual(expect.arrayContaining(['./dashboards/dashboard.css', './reports/reports.css', './metadata/metadata.css', './dba/plan/plan.css']));
  });

  it('have no 640 px query of their own', () => {
    const copies = Object.entries(paneCss).filter(([, css]) => /@media[^{]*max-width:\s*639\.98px/.test(css.replace(/\/\*[\s\S]*?\*\//g, ''))).map(([file]) => file);
    expect(copies).toEqual([]);
  });

  it('do not size or border a split side or main column the split rule sizes', () => {
    // The classes each pane puts on its split columns, and the declarations the
    // split rule owns there.
    const owned: Record<string, RegExp> = {
      './dashboards/dashboard.css': /\.bifrost-dashboard-(list|main)\s*\{[^}]*(?<![-\w])(width|flex|flex-basis|border-right)\s*:|\.bifrost-dashboard-pane\s*\{[^}]*flex-direction\s*:/,
      './reports/reports.css': /\.bifrost-reports-pane[\w-]*\s*(>\s*\.bifrost-pane-sidebar\s*)?\{[^}]*(?<![-\w])(width|flex|flex-direction|border-right)\s*:/,
      './metadata/metadata.css': /^\.bifrost-metadata-(pane__main|assistant)\s*\{[^}]*(?<![-\w])(width|flex|flex-basis|border-left|border-right)\s*:|^\.bifrost-metadata-pane\s*\{[^}]*(?<![-\w])(flex-direction|overflow)\s*:/m,
      './dba/plan/plan.css': /\.dba-plan__(main|side)\s*\{[^}]*(?<![-\w])(width|flex|flex-shrink)\s*:/,
    };
    for (const [file, pattern] of Object.entries(owned)) {
      const css = paneCss[file].replace(/\/\*[\s\S]*?\*\//g, '').replace(/@media[^{]*\{(?:[^{}]*\{[^{}]*\})*[^{}]*\}/g, '');
      expect(pattern.exec(css)?.[0] ?? null, file).toBeNull();
    }
  });
});
