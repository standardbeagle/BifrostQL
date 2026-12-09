import { describe, expect, it } from "vitest";
import css from "../app.css?raw";
import { CATEGORICAL_COLORS, DIVERGING_COLORS, divergingColor, OTHER_COLOR, SEQUENTIAL_COLORS, sequentialColor, seriesColor } from "./palette";

/** The custom properties a theme block (`:root {` or `:root.light {`) defines, outside print. */
function tokens(selector: RegExp): Map<string, string> {
  const screen = css.replace(/@media\s+print\s*\{[\s\S]*?\n\}/g, "");
  const out = new Map<string, string>();
  for (const match of screen.matchAll(selector)) {
    let depth = 1;
    let end = match.index! + match[0].length;
    for (; end < screen.length && depth > 0; end++) depth += screen[end] === "{" ? 1 : screen[end] === "}" ? -1 : 0;
    for (const m of screen.slice(match.index!, end).matchAll(/(--[\w-]+)\s*:\s*(#[0-9a-f]{6})\s*;/gi)) out.set(m[1], m[2]);
  }
  return out;
}
const themes = { dark: tokens(/(?<![\w.-]):root\s*\{/g), light: tokens(/(?<![\w.-]):root\.light\s*\{/g) };

function luminance(hex: string): number {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255).map((c) => c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}
const contrast = (a: string, b: string) => { const [x, y] = [luminance(a), luminance(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
const tokenOf = (reference: string) => /var\((--[\w-]+)\)/.exec(reference)![1];

describe.each(Object.entries(themes))("chart palette, %s theme", (_, theme) => {
  // Charts sit on --ui-card, which is --void-surface in both themes.
  const surface = () => theme.get("--void-surface")!;

  it("defines every palette token as a colour", () => {
    expect(surface()).toMatch(/^#/);
    for (const reference of [...CATEGORICAL_COLORS, OTHER_COLOR, ...SEQUENTIAL_COLORS, ...DIVERGING_COLORS]) expect(theme.get(tokenOf(reference)), reference).toMatch(/^#[0-9a-f]{6}$/i);
  });

  it("gives every categorical colour, and the shared other colour, 3:1 against the chart surface (WCAG 1.4.11)", () => {
    const weak = [...CATEGORICAL_COLORS, OTHER_COLOR].map(tokenOf).filter((name) => contrast(theme.get(name)!, surface()) < 3);
    expect(weak).toEqual([]);
  });

  it("keeps the eight categorical hues distinct", () => {
    expect(new Set(CATEGORICAL_COLORS.map((reference) => theme.get(tokenOf(reference))!.toLowerCase())).size).toBe(8);
  });

  it("steps the sequential ramp from the surface outward, and each diverging arm outward from its midpoint", () => {
    const away = (references: readonly string[]) => references.map((reference) => contrast(theme.get(tokenOf(reference))!, surface()));
    const increasing = (values: number[]) => values.every((value, index) => index === 0 || value > values[index - 1]);
    expect(increasing(away(SEQUENTIAL_COLORS))).toBe(true);
    // Strongest first on the negative arm, strongest last on the positive arm, so each arm read from the middle grows.
    expect(increasing(away(DIVERGING_COLORS.slice(0, 3)).reverse())).toBe(true);
    expect(increasing(away(DIVERGING_COLORS.slice(4)))).toBe(true);
  });
});

describe("palette helpers", () => {
  it("assigns series colours in a fixed order and never cycles past the eighth", () => {
    expect([0, 1, 7].map(seriesColor)).toEqual(["var(--chart-cat-1)", "var(--chart-cat-2)", "var(--chart-cat-8)"]);
    expect(seriesColor(8)).toBe(OTHER_COLOR);
    expect(seriesColor(15)).toBe(OTHER_COLOR);
  });

  it("maps magnitudes to sequential steps and signed values to the diverging arms", () => {
    expect(sequentialColor(0, 0, 100)).toBe(SEQUENTIAL_COLORS[0]);
    expect(sequentialColor(100, 0, 100)).toBe(SEQUENTIAL_COLORS[4]);
    expect(sequentialColor(5, 5, 5)).toBe(SEQUENTIAL_COLORS[2]);
    expect(divergingColor(0, -10, 10)).toBe(DIVERGING_COLORS[3]);
    expect(divergingColor(-10, -10, 10)).toBe(DIVERGING_COLORS[0]);
    expect(divergingColor(10, -4, 10)).toBe(DIVERGING_COLORS[6]);
    expect(divergingColor(1, -4, 10)).toBe(DIVERGING_COLORS[4]);
  });
});
