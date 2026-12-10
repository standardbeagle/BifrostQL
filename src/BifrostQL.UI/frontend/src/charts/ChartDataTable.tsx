import { drillFilter, measureKey, measureLabel, type ChartData, type ChartDrillFilter, type ChartMeasure } from "./chart-model";
import { showNumber } from "./visuals/chart-frame";
import { formatPlotted, plotKey, plotLabel } from "./derived-measures";

/**
 * The numbers a chart draws, as a table: what a screen reader reads instead
 * of the SVG, what a reader checks a bar against, and, with `onDrill`, a
 * keyboard route to each category's rows (a bar is not focusable). It shows
 * the same aggregate result the chart drew, nothing recomputed.
 */
export function ChartDataTable({ data, measures, dimensions, caption, onDrill }: { data: ChartData; measures: ChartMeasure[]; dimensions: string[]; caption: string; onDrill?: (filters: ChartDrillFilter[]) => void }) {
  const [dimension, flowDimension] = dimensions;
  if (data.kind === "sankey") {
    const value = measures[0] ?? { op: "count" as const };
    return <table className="bifrost-chart-table">
      <caption>{caption}</caption>
      <thead><tr><th scope="col">From</th><th scope="col">To</th><th scope="col">{measureLabel(value)}</th>{onDrill && <th scope="col"><span className="bifrost-sr-only">Rows</span></th>}</tr></thead>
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
      <caption>{caption}: {measureLabel(measure)}</caption>
      <thead><tr><th scope="col">Category</th>{data.series.map((segment) => <th scope="col" key={segment.key}>{segment.label}</th>)}{onDrill && <th scope="col"><span className="bifrost-sr-only">Rows</span></th>}</tr></thead>
      <tbody>{data.points.map((point, index) => <tr key={index}><th scope="row">{point.category}</th>
        {data.series!.map((segment) => { const value = point.values[segment.key]; return <td key={segment.key} className="bifrost-chart-table__number">{value == null ? "" : showNumber(value)}</td>; })}
        {onDrill && dimension && <td><button type="button" aria-label={`Show rows for ${point.category}`} onClick={() => onDrill([drillFilter(dimension, point.key ?? point.category, point.range)])}>Show rows</button></td>}</tr>)}</tbody>
    </table>;
  }
  // A KPI card or gauge with no dimension: the grand total alone.
  const rows = data.points.length === 0 && data.totals ? [{ category: "Total", values: data.totals, total: true }] : data.points;
  return <table className="bifrost-chart-table">
    <caption>{caption}</caption>
    <thead><tr><th scope="col">Category</th>{measures.map((measure, index) => <th scope="col" key={index}>{plotLabel(measure, measures)}</th>)}{onDrill && <th scope="col"><span className="bifrost-sr-only">Rows</span></th>}</tr></thead>
    <tbody>{rows.map((point, index) => <tr key={index}><th scope="row">{point.category}</th>
      {measures.map((measure, column) => { const value = "total" in point ? point.values[measureKey(measure)] : point.values[plotKey(measure)]; return <td key={column} className="bifrost-chart-table__number">{formatPlotted(measure, value)}</td>; })}
      {onDrill && dimension && !("total" in point) && <td><button type="button" aria-label={`Show rows for ${point.category}`} onClick={() => onDrill([drillFilter(dimension, point.key ?? point.category, point.range)])}>Show rows</button></td>}</tr>)}</tbody>
  </table>;
}
