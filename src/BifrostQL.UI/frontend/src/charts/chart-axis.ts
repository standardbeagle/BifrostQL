/**
 * How a chart's category (x) axis lays out its labels so every category stays
 * named (T-05). Recharts' default tick interval culls any label that would
 * overlap its neighbour, so a 3-column dashboard tile showed "Open" and
 * "Shipped" under three bars. Instead every category gets a tick: horizontal
 * when the longest label fits its band, otherwise rotated and shortened (the
 * tick's <title> carries the full name). Only when there are more categories
 * than lines of text fit along the axis are ticks thinned; the tooltip still
 * names each bar.
 */
export const CATEGORY_TICK_FONT_PX = 12;
/** A generous average glyph width at 12px, so an estimate errs toward rotating. */
const CHAR_PX = 7;
/** Clear space a horizontal label keeps from its neighbours. */
const GAP_PX = 6;
/** Spacing at which 45° labels stop colliding; below it labels stand vertical. */
const DIAGONAL_MIN_BAND_PX = 20;
/** One line of 12px text: the closest two vertical labels can sit. */
const LINE_PX = 14;
/** The longest a rotated label runs before it is shortened with an ellipsis. */
const MAX_ROTATED_CHARS = 12;
const DEFAULT_AXIS_HEIGHT = 30;

export interface CategoryAxisLayout {
  /** Tick label rotation in degrees: 0, -45 or -90. */
  angle: 0 | -45 | -90;
  /** Recharts XAxis interval: 0 shows every tick, k shows every (k+1)th. */
  interval: number;
  /** XAxis height reserving room for the (rotated) labels. */
  height: number;
  /** Labels longer than this are shortened, with the full name in a <title>. */
  maxChars: number;
}

/** The layout for `labels` on an axis `axisWidth` px wide; an unknown width (0) lays out horizontally. */
export function categoryAxisLayout(labels: readonly string[], axisWidth: number): CategoryAxisLayout {
  const horizontal: CategoryAxisLayout = { angle: 0, interval: 0, height: DEFAULT_AXIS_HEIGHT, maxChars: Infinity };
  if (labels.length === 0 || !(axisWidth > 0)) return horizontal;
  const band = axisWidth / labels.length;
  const longest = Math.max(...labels.map((label) => label.length));
  if (longest * CHAR_PX + GAP_PX <= band) return horizontal;
  const runPx = Math.min(longest, MAX_ROTATED_CHARS) * CHAR_PX;
  if (band >= DIAGONAL_MIN_BAND_PX) {
    return { angle: -45, interval: 0, height: Math.ceil((runPx + CATEGORY_TICK_FONT_PX) * Math.SQRT1_2) + 10, maxChars: MAX_ROTATED_CHARS };
  }
  return { angle: -90, interval: band >= LINE_PX ? 0 : Math.ceil(LINE_PX / band) - 1, height: runPx + 10, maxChars: MAX_ROTATED_CHARS };
}

/** `label` cut to `maxChars` characters, the last one an ellipsis. */
export function shortenLabel(label: string, maxChars: number): string {
  const chars = Array.from(label);
  return chars.length <= maxChars ? label : `${chars.slice(0, Math.max(1, maxChars - 1)).join("")}…`;
}
