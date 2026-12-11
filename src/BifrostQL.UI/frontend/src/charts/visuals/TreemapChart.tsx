import { formatPercent, formatPlotted, plotKey, plotLabel } from "../derived-measures";
import { inkFor, seriesColor } from "../palette";
import { shortenLabel } from "../chart-axis";
import { categoryClick } from "./CartesianChart";
import type { ChartVisualProps } from "./types";

export interface TreemapRect { index: number; x: number; y: number; w: number; h: number }

/**
 * Squarified treemap layout (Bruls, Huizing and van Wijk): each value gets a
 * rectangle of area proportional to it, laid in rows that keep the aspect
 * ratios near square. `values` must be positive and sorted largest first.
 */
export function squarify(values: readonly number[], width: number, height: number): TreemapRect[] {
  const total = values.reduce((sum, value) => sum + value, 0);
  const out: TreemapRect[] = [];
  if (!(total > 0)) return out;
  const scale = (width * height) / total;
  let x = 0, y = 0, w = width, h = height;
  let row: number[] = [];
  const worst = (items: number[], side: number) => {
    const areas = items.map((index) => values[index] * scale);
    const sum = areas.reduce((a, b) => a + b, 0);
    return Math.max(...areas.map((area) => Math.max((side * side * area) / (sum * sum), (sum * sum) / (side * side * area))));
  };
  const place = (items: number[]) => {
    const sum = items.reduce((acc, index) => acc + values[index] * scale, 0);
    if (w >= h) {
      const rowWidth = sum / h;
      let offset = y;
      for (const index of items) { const size = (values[index] * scale) / rowWidth; out.push({ index, x, y: offset, w: rowWidth, h: size }); offset += size; }
      x += rowWidth; w -= rowWidth;
    } else {
      const rowHeight = sum / w;
      let offset = x;
      for (const index of items) { const size = (values[index] * scale) / rowHeight; out.push({ index, x: offset, y, w: size, h: rowHeight }); offset += size; }
      y += rowHeight; h -= rowHeight;
    }
  };
  for (let index = 0; index < values.length; index++) {
    const side = Math.min(w, h);
    if (row.length === 0 || worst([...row, index], side) <= worst(row, side)) row.push(index);
    else { place(row); row = [index]; }
  }
  if (row.length) place(row);
  return out;
}

/**
 * A treemap of the first measure: one rectangle per category, its area its
 * share of the whole. Groups with no or a negative value have no area and are
 * listed under the map instead of dropped silently.
 */
export function TreemapChart(props: ChartVisualProps) {
  const { data, measures, fill } = props;
  if (data.kind !== "cartesian") return null;
  const measure = measures[0] ?? { op: "count" as const };
  const key = plotKey(measure);
  const items = data.points.map((point, index) => ({ point, value: point.values[key] ?? null, color: seriesColor(index) }));
  const drawn = items.filter((item) => item.value != null && item.value > 0).sort((a, b) => b.value! - a.value!);
  const left = items.filter((item) => !(item.value != null && item.value > 0));
  const total = drawn.reduce((sum, item) => sum + item.value!, 0);
  const W = 480, H = 280;
  const rects = squarify(drawn.map((item) => item.value!), W, H);
  const click = categoryClick(props);
  return <div className={`bifrost-chart-svg${fill ? " bifrost-chart-svg--fill" : ""}`} data-theme-palette="tokens">
    <svg viewBox={`0 0 ${W} ${H}`} preserveAspectRatio="xMidYMid meet" role="img" aria-label={`Treemap of ${plotLabel(measure, measures, data.labels)}: ${drawn.map((item) => `${item.point.category} ${formatPlotted(measure, item.value)}`).join(", ")}`}>
      {rects.map((rect) => {
        const item = drawn[rect.index];
        const label = rect.w > 46 && rect.h > 22;
        const chars = Math.max(3, Math.floor(rect.w / 7.5));
        return <g key={`${item.point.key ?? item.point.category}-${rect.index}`} onClick={click ? () => click(item.point) : undefined} cursor={click ? "pointer" : undefined}>
          <title>{`${item.point.category}: ${formatPlotted(measure, item.value)} (${formatPercent(item.value! / total)})`}</title>
          <rect x={rect.x} y={rect.y} width={rect.w} height={rect.h} fill={item.color} stroke="var(--ui-card)" strokeWidth={2} />
          {label && <text x={rect.x + 6} y={rect.y + 16} fontSize={12} fontWeight={600} fill={inkFor(item.color)}>{shortenLabel(item.point.category, chars)}</text>}
          {label && rect.h > 40 && <text x={rect.x + 6} y={rect.y + 32} fontSize={11} fill={inkFor(item.color)}>{formatPlotted(measure, item.value)}</text>}
        </g>;
      })}
    </svg>
    {left.length > 0 && <p className="bifrost-chart-svg__note">No area (zero, empty or negative): {left.map((item) => item.point.category).join(", ")}</p>}
  </div>;
}
