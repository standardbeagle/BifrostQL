/**
 * The chart palettes, as references to the theme tokens in app.css
 * (`--chart-*`), so a chart follows the light and dark themes. Each token is
 * written out whole: theme-tokens.test.ts checks every var() a source reads. The values,
 * and why they pass contrast and colour-vision checks, live with the tokens.
 */

/** Categorical: identity. Eight hues in a fixed order. */
export const CATEGORICAL_COLORS: readonly string[] = [
  "var(--chart-cat-1)", "var(--chart-cat-2)", "var(--chart-cat-3)", "var(--chart-cat-4)",
  "var(--chart-cat-5)", "var(--chart-cat-6)", "var(--chart-cat-7)", "var(--chart-cat-8)",
];
/** The colour every series past the eighth shares: a hue is never reused, so a ninth series cannot pass for the first. */
export const OTHER_COLOR = "var(--chart-other)";
/** Sequential: magnitude, from near the surface (low) to the most contrast (high). */
export const SEQUENTIAL_COLORS: readonly string[] = ["var(--chart-seq-1)", "var(--chart-seq-2)", "var(--chart-seq-3)", "var(--chart-seq-4)", "var(--chart-seq-5)"];
/** Diverging: below and above a midpoint, strongest negative first, neutral in the middle. */
export const DIVERGING_COLORS: readonly string[] = [
  "var(--chart-div-neg-3)", "var(--chart-div-neg-2)", "var(--chart-div-neg-1)",
  "var(--chart-div-mid)",
  "var(--chart-div-pos-1)", "var(--chart-div-pos-2)", "var(--chart-div-pos-3)",
];
/**
 * A gain and a loss as single marks (a waterfall's rise and fall): the middle
 * step of the arm divergingColor gives a value of the same sign, so "up" is
 * one colour on every chart and pivot of a dashboard.
 */
export const GAIN_COLOR = DIVERGING_COLORS[5];
export const LOSS_COLOR = DIVERGING_COLORS[1];

/**
 * The colour of the series (or pie slice) at `index`, in the fixed order.
 * Colour follows the series' position in its definition, never its rank in
 * the data, so re-sorting or filtering does not repaint a series.
 */
export function seriesColor(index: number): string {
  return CATEGORICAL_COLORS[index] ?? OTHER_COLOR;
}

/**
 * The sequential step for `value` between `min` and `max` (inclusive). A flat
 * range (min equals max) takes the middle step.
 */
export function sequentialColor(value: number, min: number, max: number): string {
  if (!(max > min)) return SEQUENTIAL_COLORS[Math.floor(SEQUENTIAL_COLORS.length / 2)];
  const t = Math.min(1, Math.max(0, (value - min) / (max - min)));
  return SEQUENTIAL_COLORS[Math.min(SEQUENTIAL_COLORS.length - 1, Math.floor(t * SEQUENTIAL_COLORS.length))];
}

/**
 * The diverging step for `value` around `mid` (0 by default), scaled by the
 * larger distance of `min` or `max` from it so both arms share one scale.
 */
export function divergingColor(value: number, min: number, max: number, mid = 0): string {
  const reach = Math.max(Math.abs(min - mid), Math.abs(max - mid));
  const center = (DIVERGING_COLORS.length - 1) / 2;
  if (!(reach > 0) || value === mid) return DIVERGING_COLORS[center];
  const steps = Math.min(center, Math.ceil((Math.abs(value - mid) / reach) * center));
  return DIVERGING_COLORS[value < mid ? center - steps : center + steps];
}

/**
 * The text colour for a label drawn on a palette colour: `var(--chart-x)`
 * becomes `var(--chart-x-ink)`, black or white, whichever reads 4.5:1 on it
 * in the current theme. Any other colour gets the theme's bright text.
 */
export function inkFor(color: string): string {
  const match = /^var\((--chart-[\w-]+)\)$/.exec(color);
  return match ? `var(${match[1]}-ink)` : "var(--text-bright)";
}
