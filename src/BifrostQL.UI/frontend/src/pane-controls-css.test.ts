// UI-074 / UI-044: the chart, pivot and dashboard panes render bare native
// controls. The chart's Save/New/Open row had no gap (its buttons touched),
// buttons used the browser's font beside app-font selects, and the dashboard
// toolbar was unstyled text buttons. jsdom has no layout and does not apply
// app.css, so this pins the stylesheet rules the panes' classes rely on.
import { describe, expect, it } from 'vitest';
import appCss from './app.css?raw';

/** A selector list split on its top-level commas (not those inside :is(...)). */
function splitSelectors(list: string): string[] {
  const parts: string[] = [];
  let depth = 0;
  let current = '';
  for (const ch of list) {
    if (ch === '(') depth++;
    if (ch === ')') depth--;
    if (ch === ',' && depth === 0) { parts.push(current.trim()); current = ''; continue; }
    current += ch;
  }
  parts.push(current.trim());
  return parts.map((part) => part.replace(/\s+/g, ' '));
}

/** Declarations of every rule whose selector list contains `needle`, merged. */
function declarationsFor(needle: string): Map<string, string> {
  expect(appCss).toContain('.bifrost-chart-pane');
  const css = appCss.replace(/\/\*[\s\S]*?\*\//g, '');
  const merged = new Map<string, string>();
  for (const match of css.matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
    const selectors = splitSelectors(match[1]);
    if (!selectors.includes(needle)) continue;
    for (const part of match[2].split(';')) {
      const colon = part.indexOf(':');
      if (colon > 0) merged.set(part.slice(0, colon).trim(), part.slice(colon + 1).trim());
    }
  }
  return merged;
}

describe('secondary pane controls share one look', () => {
  it.each(['.bifrost-chart-save', '.bifrost-pivot-save', '.bifrost-chart-pane header', '.bifrost-dashboard-toolbar'])(
    '%s is a wrapping flex row with a gap',
    (row) => {
      const rule = declarationsFor(row);
      expect(rule.get('display')).toBe('flex');
      expect(rule.get('flex-wrap')).toBe('wrap');
      expect(rule.get('gap')).toBeTruthy();
    },
  );

  // R2-14: the shared look is one rule set the panes opt into, not a copy per
  // pane: a bare button or field inside .bifrost-controls takes the
  // .bifrost-btn / .bifrost-control look.
  it.each([
    '.bifrost-btn',
    '.bifrost-controls button:not([class])',
    '.bifrost-control',
    '.bifrost-controls :is(select, textarea, input:not([type=checkbox], [type=radio], [type=range], [type=color], [type=file], [type=hidden])):not([class])',
  ])('%s inherits the app font at 13px and takes the shared control colours', (controls) => {
    const rule = declarationsFor(controls);
    expect(rule.get('font')).toBe('inherit');
    expect(rule.get('font-size')).toBe('13px');
    expect(rule.get('background')).toBe('var(--void-surface)');
    expect(rule.get('border')).toBe('1px solid var(--void-border)');
  });

  it('puts every secondary pane that renders bare controls in a .bifrost-controls region', () => {
    const sources = import.meta.glob(['./charts/ChartPane.tsx', './pivot/PivotPane.tsx', './dashboards/DashboardPane.tsx', './erd/ErdPane.tsx', './designer/JoinEditor.tsx'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;
    expect(Object.keys(sources)).toHaveLength(5);
    for (const [file, source] of Object.entries(sources)) expect(source, file).toMatch(/className="[^"]*\bbifrost-controls\b/);
  });

  // A hovered primary button (the SQL console's Run) was light grey under its
  // white text (axe color-contrast 1.23:1, light theme): the shared hover rule
  // was :is(.bifrost-btn, .bifrost-controls button:not([class])):hover, and
  // :is() takes its most specific argument, so it outranked
  // .bifrost-btn--primary:hover. The shared state rules stay plain lists.
  it('never lets a shared button state rule outrank the primary button', () => {
    const css = appCss.replace(/\/\*[\s\S]*?\*\//g, '');
    const lists = [...css.matchAll(/([^{}]+)\{[^{}]*\}/g)].map((match) => splitSelectors(match[1]));
    const shared = lists.flat().filter((selector) => selector.includes('.bifrost-btn') && !selector.includes('--primary'));
    // Control: the shared hover rule is found.
    expect(shared).toContain('.bifrost-btn:hover:not(:disabled)');
    expect(shared.filter((selector) => /:is\([^)]*\.bifrost-btn/.test(selector))).toEqual([]);
    expect(declarationsFor('.bifrost-btn--primary:hover:not(:disabled)').get('background')).toBe('var(--accent-action-fill-hover)');
  });

  it('sets the panes\' text at the grid\'s 13px', () => {
    expect(declarationsFor('.bifrost-pane').get('font-size')).toBe('13px');
  });
});

// The disabled Add kept its blue fill under a faded label (desktop-UI film),
// and so did the shell's own filled buttons: their disabled rule was opacity
// alone. Every rule that paints the action fill is either a filled button,
// which takes the neutral disabled look for :disabled, aria-disabled and an
// aria-disabled hover, or a state that is never disabled (named here).
describe('a filled button that does nothing', () => {
  const NEVER_DISABLED = [
    ".bifrost-pane-button[aria-pressed='true']",
    ".bifrost-theme-switch__option[aria-checked='true']",
    '.welcome-card__button--primary',
    '.quickstart-card__selected',
  ];
  const sheets = import.meta.glob(['./**/*.css'], { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;

  function fillSelectors(): string[] {
    const out: string[] = [];
    for (const css of Object.values(sheets)) {
      for (const match of css.replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/([^{}]+)\{([^{}]*)\}/g)) {
        if (!/background:\s*var\(--accent-action-fill\)\s*(;|$)/.test(match[2])) continue;
        out.push(...splitSelectors(match[1]));
      }
    }
    return out;
  }

  it('finds the fills it checks', () => {
    expect(Object.keys(sheets)).toContain('./connection/connection.css');
    expect(fillSelectors()).toEqual(expect.arrayContaining(['.bifrost-btn--primary', '.conn-form__btn--primary', '.quickstart__launch-btn']));
  });

  it.each(['.bifrost-btn--primary', '.conn-form__btn--primary', '.quickstart__launch-btn'])('%s turns neutral when disabled or aria-disabled, hovered or not', (button) => {
    for (const state of [':disabled', '[aria-disabled="true"]', '[aria-disabled="true"]:hover']) {
      const rule = declarationsFor(`${button}${state}`);
      expect(rule.get('background'), `${button}${state}`).toBe('var(--void-elevated)');
      expect(rule.get('color'), `${button}${state}`).toBe('var(--text-muted)');
    }
  });

  it('leaves no filled button without the disabled look', () => {
    const unguarded = fillSelectors().filter((selector) => !NEVER_DISABLED.includes(selector)
      && !/:hover|:focus/.test(selector)
      && declarationsFor(`${selector}[aria-disabled="true"]`).get('background') !== 'var(--void-elevated)');
    expect(unguarded).toEqual([]);
  });
});
