/**
 * Every default colour pair a shipped theme draws meets WCAG 2.2 AA: text
 * 4.5:1 against the background it sits on (1.4.3), and the parts of a control
 * or graphic a user needs to see 3:1 (1.4.11). A token change that breaks a
 * pair fails here, naming the theme, the pair and the ratio.
 *
 * Disabled controls are exempt (1.4.3), so `paginationButtonDisabled` and
 * `disabledColor` are not checked.
 */
import { describe, it, expect } from 'vitest';
import type { CSSProperties } from 'react';
import {
  createBifrostTheme,
  getTheme,
  getThemeTokens,
  type AnyThemeName,
  type TableTheme,
} from './table-theme';

/** WCAG relative luminance of a #rgb / #rrggbb colour. */
function luminance(hex: string): number {
  let h = hex.replace('#', '');
  if (h.length === 3)
    h = h
      .split('')
      .map((c) => c + c)
      .join('');
  const [r, g, b] = [0, 2, 4].map((i) => {
    const v = parseInt(h.slice(i, i + 2), 16) / 255;
    return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

const HEX = /#[0-9a-f]{3,6}\b/i;

/** The solid colour in a CSS value (`#fff`, `1px solid #6b7280`), or null. */
function solid(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  return value.match(HEX)?.[0] ?? null;
}

function background(style: CSSProperties, fallback: string): string {
  return solid(style.backgroundColor) ?? solid(style.background) ?? fallback;
}

interface Pair {
  name: string;
  fg: string;
  bg: string;
  min: number;
}

/** The pairs a theme draws, with what each must reach. */
function pairsOf(theme: TableTheme, page: string): Pair[] {
  const header = background(theme.headerRow, page);
  const row = background(theme.bodyRow, page);
  const text = (name: string, fg: unknown, bg: string): Pair => ({
    name,
    fg: solid(fg)!,
    bg,
    min: 4.5,
  });
  const ui = (name: string, fg: unknown, bg: string): Pair => ({
    name,
    fg: solid(fg)!,
    bg,
    min: 3,
  });
  return [
    text('header text', theme.headerCell.color, header),
    text('body text', theme.bodyCell.color, row),
    text(
      'body text, hover',
      theme.bodyCell.color,
      background(theme.bodyRowHover, row),
    ),
    text(
      'body text, striped',
      theme.bodyCell.color,
      background(theme.bodyRowStriped, row),
    ),
    text('group row', theme.groupRow.color, background(theme.groupRow, page)),
    text('pagination', theme.pagination.color, page),
    text('page number', theme.paginationInfo.color, page),
    text(
      'pagination button',
      theme.paginationButton.color,
      background(theme.paginationButton, page),
    ),
    text(
      'action button',
      theme.actionButton.color,
      background(theme.actionButton, page),
    ),
    text(
      'toolbar button',
      theme.toolbarButton.color,
      background(theme.toolbarButton, page),
    ),
    text(
      'menu item',
      theme.actionMenuItem.color,
      background(theme.actionMenu, page),
    ),
    text(
      'search text',
      theme.searchInput.color,
      background(theme.searchInput, page),
    ),
    text('search notice', theme.searchNotice.color, page),
    text('empty message', theme.emptyContainer.color, page),
    text('loading message', theme.loadingOverlay.color, page),
    text('error', theme.errorContainer.color, page),
    // An inline cell error is drawn in the error colour on the row, hovered.
    text(
      'cell error, hover',
      theme.errorContainer.color,
      background(theme.bodyRowHover, row),
    ),
    text(
      'child rows loading',
      theme.childLoadingIndicator.color,
      background(theme.expandedRow, page),
    ),
    ui('search input border', theme.searchInput.border, page),
    ui('sort arrow', theme.sortIndicator.color, header),
    ui('expand toggle', theme.expandToggle.color, row),
    ui(
      'expand toggle, hover',
      theme.expandToggle.color,
      background(theme.bodyRowHover, row),
    ),
  ];
}

const THEMES: AnyThemeName[] = [
  'modern',
  'classic',
  'minimal',
  'dense',
  'modern-dark',
  'classic-dark',
  'minimal-dark',
  'dense-dark',
];

/** What a theme's table sits on: its container's colour, else the page's. */
function pageOf(name: AnyThemeName, theme: TableTheme): string {
  return background(
    theme.container,
    name.endsWith('-dark') ? '#111827' : '#ffffff',
  );
}

function failures(theme: TableTheme, page: string): string[] {
  return pairsOf(theme, page)
    .map((p) => ({ ...p, ratio: contrast(p.fg, p.bg) }))
    .filter((p) => p.ratio < p.min)
    .map(
      (p) =>
        `${p.name}: ${p.fg} on ${p.bg} is ${p.ratio.toFixed(2)}:1, needs ${p.min}:1`,
    );
}

describe('theme contrast', () => {
  it('computes WCAG ratios', () => {
    expect(contrast('#000000', '#ffffff')).toBeCloseTo(21, 5);
    expect(contrast('#9ca3af', '#ffffff')).toBeCloseTo(2.54, 2);
  });

  it.each(THEMES)('%s meets AA on every default pair', (name) => {
    const theme = getTheme(name);
    expect(failures(theme, pageOf(name, theme))).toEqual([]);
  });

  it.each(THEMES)(
    'createBifrostTheme from %s tokens meets AA on every default pair',
    (name) => {
      const theme = createBifrostTheme(getThemeTokens(name));
      expect(failures(theme, pageOf(name, theme))).toEqual([]);
    },
  );

  it('createBifrostTheme with no tokens meets AA', () => {
    expect(failures(createBifrostTheme({}), '#ffffff')).toEqual([]);
  });

  it.each(THEMES)(
    "%s's accent (the default focus colour) is 3:1 on its rows",
    (name) => {
      const tokens = getThemeTokens(name);
      const theme = getTheme(name);
      const page = pageOf(name, theme);
      for (const bg of [
        page,
        background(theme.headerRow, page),
        background(theme.bodyRowHover, page),
      ]) {
        expect(contrast(tokens.accentColor, bg)).toBeGreaterThanOrEqual(3);
      }
    },
  );

  it('catches a token change that breaks a pair', () => {
    const theme = createBifrostTheme({ mutedColor: '#9ca3af' });
    expect(failures(theme, '#ffffff')).toContain(
      'pagination: #9ca3af on #ffffff is 2.54:1, needs 4.5:1',
    );
  });
});
