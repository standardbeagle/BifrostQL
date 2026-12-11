import type { MouseEvent } from "react";
import { chartColumnLabel, drillFilter, measureKey, measureLabel, type ChartData, type ChartDrillFilter, type ChartMeasure, type ChartPoint } from "./chart-model";
import { showNumber } from "./visuals/chart-frame";
import { formatPlotted, plotKey, plotLabel } from "./derived-measures";

/**
 * The numbers a chart draws, as a table: what a screen reader reads instead
 * of the SVG, what a reader checks a bar against, and, with `onDrill`, a
 * keyboard route to each category's rows (a bar is not focusable). It shows
 * the same aggregate result the chart drew, nothing recomputed. `actions` add a
 * button per category beside "Show rows": the keyboard route to what a click
 * on the mark does (drill down a level, filter the dashboard).
 */
export function ChartDataTable({ data, measures, dimensions, caption, onDrill, actions = [] }: { data: ChartData; measures: ChartMeasure[]; dimensions: string[]; caption: string; onDrill?: (filters: ChartDrillFilter[]) => void; actions?: readonly ChartRowAction[] }) {
  const [dimension, flowDimension] = dimensions;
  const labels = data.labels;
  // The first column is named for the dimension it groups by, as the CSV export names it, not "Category".
  const dimensionHeader = dimension ? chartColumnLabel(dimension, labels) : "Category";
  if (data.kind === "sankey") {
    const value = measures[0] ?? { op: "count" as const };
    return <table className="bifrost-chart-table">
      <caption>{caption}</caption>
      <thead><tr><th scope="col">{dimensionHeader}</th><th scope="col">{flowDimension ? chartColumnLabel(flowDimension, labels) : "To"}</th><th scope="col">{measureLabel(value, labels)}</th>{onDrill && <th scope="col"><span className="bifrost-sr-only">Rows</span></th>}</tr></thead>
      <tbody>{data.links.map((link, index) => {
        const source = data.nodes[link.source];
        const target = data.nodes[link.target];
        return <tr key={index}><th scope="row">{source?.name}</th><td>{target?.name}</td><td className="bifrost-chart-table__number">{showNumber(link.value)}</td>
          {onDrill && dimension && flowDimension && source && target && <td><button type="button" aria-label={`Show rows from ${source.name} to ${target.name}`} onClick={() => onDrill([drillFilter(dimension, source.key ?? source.name), drillFilter(flowDimension, target.key ?? target.name)])}>Show rows</button></td>}</tr>;
      })}</tbody>
    </table>;
  }
  // A stacked chart: one column per segment of its Split by column.
  if (data.series) {
    const measure = measures[0] ?? { op: "count" as const };
    return <table className="bifrost-chart-table">
      <caption>{caption}: {measureLabel(measure, labels)}</caption>
      <thead><tr><th scope="col">{dimensionHeader}</th>{data.series.map((segment) => <th scope="col" key={segment.key}>{segment.label}</th>)}{onDrill && <th scope="col"><span className="bifrost-sr-only">Rows</span></th>}</tr></thead>
      <tbody>{data.points.map((point, index) => <tr key={index}><th scope="row">{point.category}</th>
        {data.series!.map((segment) => { const value = point.values[segment.key]; return <td key={segment.key} className="bifrost-chart-table__number">{value == null ? "" : showNumber(value)}</td>; })}
        {onDrill && dimension && <td><button type="button" aria-label={`Show rows for ${point.category}`} onClick={() => onDrill([drillFilter(dimension, point.key ?? point.category, point.range)])}>Show rows</button></td>}</tr>)}</tbody>
    </table>;
  }
  // A KPI card or gauge with no dimension: the grand total alone.
  const rows = data.points.length === 0 && data.totals ? [{ category: "Total", values: data.totals, total: true }] : data.points;
  return <table className="bifrost-chart-table">
    <caption>{caption}</caption>
    <thead><tr><th scope="col">{dimensionHeader}</th>{measures.map((measure, index) => <th scope="col" key={index}>{plotLabel(measure, measures, labels)}</th>)}{actions.map((action) => <th scope="col" key={action.name}><span className="bifrost-sr-only">{action.name}</span></th>)}{onDrill && <th scope="col"><span className="bifrost-sr-only">Rows</span></th>}</tr></thead>
    <tbody>{rows.map((point, index) => <tr key={index}><th scope="row">{point.category}</th>
      {measures.map((measure, column) => { const value = "total" in point ? point.values[measureKey(measure)] : point.values[plotKey(measure)]; return <td key={column} className="bifrost-chart-table__number">{formatPlotted(measure, value)}</td>; })}
      {actions.map((action) => <td key={action.name}>{!("total" in point) && <button type="button" aria-label={action.describe(point)} aria-pressed={action.pressed ? action.pressed(point) : undefined} onClick={(event) => action.run(point, event)}>{action.name}</button>}</td>)}
      {onDrill && dimension && !("total" in point) && <td><button type="button" aria-label={`Show rows for ${point.category}`} onClick={() => onDrill([drillFilter(dimension, point.key ?? point.category, point.range)])}>Show rows</button></td>}</tr>)}</tbody>
  </table>;
}

/** A per-category button in the data table: its visible name, its accessible name for one point, and what it does. */
export interface ChartRowAction {
  name: string;
  describe: (point: ChartPoint) => string;
  run: (point: ChartPoint, event: MouseEvent) => void;
  /** A toggle (a selected filter) reports its state. */
  pressed?: (point: ChartPoint) => boolean;
}
