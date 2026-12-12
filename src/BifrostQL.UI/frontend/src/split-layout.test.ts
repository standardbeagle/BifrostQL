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

  it('uses the same breakpoint as the pane select (H-51)', () => {
    expect(declarations(NARROW, '.bifrost-header__pane-select').get('display')).toBe('block');
  });
});
