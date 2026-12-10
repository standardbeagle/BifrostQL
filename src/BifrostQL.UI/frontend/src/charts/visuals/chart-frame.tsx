import type { ReactElement } from "react";
import { ResponsiveContainer } from "recharts";
import { formatNumberForDisplay } from "@bifrostql/react";
import { CATEGORY_TICK_FONT_PX, shortenLabel } from "../chart-axis";

/** Axis ticks and tooltips show measures through the shared number formatter. */
export const showNumber = (value: unknown): string => formatNumberForDisplay(value) ?? String(value);

/**
 * The chart box. In the Charts pane it is 320px tall; with `fill` (a dashboard
 * tile) it takes the box it is given, so a tile narrower than the pane's
 * 18rem minimum no longer clips the chart's right edge and x-axis (R1-11).
 */
export function ChartBox({ fill, onWidth, children }: { fill?: boolean; onWidth?: (width: number) => void; children: ReactElement }) {
  const onResize = onWidth ? (width: number) => onWidth(width) : undefined;
  if (!fill) return <div className="bifrost-chart-preview" data-theme-palette="tokens"><ResponsiveContainer width="100%" height={320} onResize={onResize}>{children}</ResponsiveContainer></div>;
  return <div className="bifrost-chart-preview bifrost-chart-preview--fill" data-theme-palette="tokens"><div className="bifrost-chart-preview__frame"><ResponsiveContainer width="100%" height="100%" onResize={onResize}>{children}</ResponsiveContainer></div></div>;
}

/** The plot's margins and value-axis width, the part of the box the category axis does not get. */
export const CHART_MARGIN = { top: 8, right: 24, bottom: 0, left: 0 };
export const VALUE_AXIS_WIDTH = 60;

/**
 * One category tick (T-05), laid out by `categoryAxisLayout`: shortened when it
 * would not fit, with the full name in a <title>.
 */
export function CategoryTick({ x = 0, y = 0, payload, angle, maxChars }: { x?: number; y?: number; payload?: { value?: unknown }; angle: number; maxChars: number }) {
  const full = String(payload?.value ?? "");
  const shown = shortenLabel(full, maxChars);
  const top = y + 4;
  return <text x={x} y={top} dy={angle ? "0.35em" : "0.71em"} textAnchor={angle ? "end" : "middle"}
    transform={angle ? `rotate(${angle}, ${x}, ${top})` : undefined}
    fill="var(--text-secondary)" fontSize={CATEGORY_TICK_FONT_PX}>{shown}{shown !== full && <title>{full}</title>}</text>;
}
