import { buildCsv } from "@standardbeagle/edit-db";
import { measureKey, measureLabel, type ChartData, type ChartMeasure } from "./chart-model";
import { plotKey, plotLabel, plotsPercent } from "./derived-measures";

/** Excel reads a CSV as UTF-8 by its byte-order mark, as the grid exports do. */
const EXCEL = { bom: true } as const;

/**
 * What a chart shows, as CSV: the groups it drew, named as it names them (a
 * foreign key's label, a period's name), with the values it plotted. Nothing
 * is recomputed; a share or a change is written as a percentage number.
 */
export function chartCsv(data: ChartData, measures: readonly ChartMeasure[], dimensionLabel: string, flowLabel = "To"): string {
  if (data.kind === "sankey") {
    const measure = measures[0] ?? { op: "count" as const };
    return buildCsv([dimensionLabel, flowLabel, measureLabel(measure, data.labels)], data.links.map((link) => [data.nodes[link.source]?.name ?? "", data.nodes[link.target]?.name ?? "", link.value]), EXCEL);
  }
  if (data.series) {
    return buildCsv([dimensionLabel, ...data.series.map((segment) => segment.label)], data.points.map((point) => [point.category, ...data.series!.map((segment) => point.values[segment.key] ?? null)]), EXCEL);
  }
  const percent = (measure: ChartMeasure, value: number | null | undefined) => value == null ? null : plotsPercent(measure) ? Math.round(value * 1_000_000) / 10_000 : value;
  const headers = [dimensionLabel, ...measures.map((measure) => `${plotLabel(measure, measures, data.labels)}${plotsPercent(measure) ? " (%)" : ""}`)];
  if (data.points.length === 0 && data.totals) return buildCsv(headers, [["Total", ...measures.map((measure) => data.totals![measureKey(measure)] ?? null)]], EXCEL);
  return buildCsv(headers, data.points.map((point) => [point.category, ...measures.map((measure) => percent(measure, point.values[plotKey(measure)]))]), EXCEL);
}
