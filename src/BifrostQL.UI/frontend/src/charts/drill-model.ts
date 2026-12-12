import { pointKey, pointValue, toChartDefinitionV2, type ChartData, type ChartDefinition, type ChartDefinitionV2, type ChartDrillFilter, type ChartField, type ChartPoint, type DateGrain } from "./chart-model";
import { filterValueFor } from "../lib/filter-value";
import { groupKeyFilter, groupKeyLabel, groupKeySpoken } from "../lib/group-key";
import { tableFilterTypeName } from "../lib/visual-filter";
import type { PaneColumn } from "../lib/pane-schema";

/**
 * Drill-down: a chart's levels are its dimension and then its `hierarchy`
 * (Year › Quarter › Month › Day on a date, Category › Product on a fact
 * table). Drilling into a point adds that point's filter and moves to the
 * next level; every level is a fresh `<table>Aggregate` over the filtered
 * rows, so nothing is regrouped from what the previous level drew.
 */

/** The calendar levels a date dimension drills through, coarsest first. */
export const DATE_DRILL_GRAINS: readonly DateGrain[] = ["year", "quarter", "month", "day"];

/** The finer calendar levels below a grained date field: quarter → [month, day]. Week drills to days. */
export function dateLevelsBelow(field: ChartField): ChartField[] {
  if (!field.grain) return [];
  const start = field.grain === "week" ? DATE_DRILL_GRAINS.indexOf("month") : DATE_DRILL_GRAINS.indexOf(field.grain);
  if (start < 0) return [];
  return DATE_DRILL_GRAINS.slice(start + 1).map((grain) => ({ column: field.column, grain }));
}

/** Every level of a chart, top first: the dimension, then the hierarchy. A sankey has one. */
export function drillLevels(definition: ChartDefinition): ChartField[] {
  const v2 = toChartDefinitionV2(definition);
  if (!v2.dimension) return [];
  if (v2.chartType === "sankey") return [v2.dimension];
  return [v2.dimension, ...(v2.hierarchy ?? [])];
}

/**
 * One step down: into a point (`filter` set, `label` its category) or, with
 * a null filter, to the next level over every parent (Power BI's "expand all
 * down one level").
 */
export interface DrillStep { label: string; filter: ChartDrillFilter | null }
export type DrillPath = readonly DrillStep[];

export const canDrillDown = (definition: ChartDefinition, path: DrillPath) => path.length + 1 < drillLevels(definition).length;

/** The level the chart shows after `path`. */
export function currentLevel(definition: ChartDefinition, path: DrillPath): ChartField | undefined {
  const levels = drillLevels(definition);
  return levels[Math.min(path.length, levels.length - 1)];
}

/**
 * The filter a point stands for, as a GraphQL filter would take it: a time
 * bucket's whole period, a SQL NULL point (key null) as `_null`, else the
 * value behind the label (`7` behind "Ada Lovelace", "" behind "(empty)") in
 * the column's scalar.
 */
export function pointFilter(level: ChartField, point: Pick<ChartPoint, "category" | "key" | "range">, column?: Pick<PaneColumn, "paramType">): ChartDrillFilter {
  if (point.range) return { column: level.column, operator: "_between", value: [...point.range] };
  return groupKeyFilter(level.column, pointValue(point), (text) => filterValueFor(column, text));
}

/**
 * The point a visual's click names. Visuals report a click as the grid filter
 * `drillFilter` builds (the key or label as text, or a bucket's range); this
 * finds the drawn point it came from, so the caller has its label and range.
 */
export function pointForDrill(data: ChartData, filter: ChartDrillFilter): ChartPoint | undefined {
  if (data.kind !== "cartesian") return undefined;
  if (filter.operator === "_between" && Array.isArray(filter.value)) {
    const [from, to] = filter.value as unknown[];
    return data.points.find((point) => point.range?.[0] === from && point.range?.[1] === to);
  }
  if (filter.operator === "_null") return data.points.find((point) => pointKey(point) === null);
  return data.points.find((point) => pointKey(point) === filter.value);
}

/** `{ column: { operator: value } }`: one filter as a table filter input. */
export function filterInput(filter: ChartDrillFilter): Record<string, unknown> {
  return { [filter.column]: { [filter.operator]: filter.value } };
}

/** The AND of the given table filters (`and: [...]`, the table filter's own combinator); undefined when none. */
export function andFilters(...filters: ReadonlyArray<Record<string, unknown> | undefined>): Record<string, unknown> | undefined {
  const present = filters.filter((filter): filter is Record<string, unknown> => !!filter && Object.keys(filter).length > 0);
  if (present.length === 0) return undefined;
  return present.length === 1 ? present[0] : { and: present };
}

/**
 * The chart as it runs after `path`: grouped by the current level, over the
 * rows every step above it selected (ANDed onto the chart's own filter).
 */
export function drilledDefinition(definition: ChartDefinition, path: DrillPath): ChartDefinitionV2 {
  const v2 = toChartDefinitionV2(definition);
  const levels = drillLevels(v2);
  const depth = Math.min(path.length, Math.max(levels.length - 1, 0));
  if (depth === 0) return v2;
  const steps = path.slice(0, depth).flatMap((step) => step.filter ? [filterInput(step.filter)] : []);
  const filter = andFilters(v2.source.filter, ...steps);
  return {
    ...v2,
    dimension: levels[depth],
    hierarchy: levels.slice(depth + 1),
    source: { ...v2.source, ...(filter ? { filter, filterType: v2.source.filterType ?? tableFilterTypeName(v2.source.table) } : {}) },
  };
}

/**
 * The grid filters for "Show rows" on a drilled chart's point: the steps
 * above it and the point itself, one per column (a finer period replaces
 * its year), so the grid opens on exactly the rows behind the mark.
 */
export function drillThroughFilters(path: DrillPath, point: ChartDrillFilter[]): ChartDrillFilter[] {
  const byColumn = new Map<string, ChartDrillFilter>();
  for (const filter of [...path.flatMap((step) => step.filter ? [step.filter] : []), ...point]) byColumn.set(filter.column, filter);
  return [...byColumn.values()];
}

/**
 * A point's name in an accessible name ("Show rows for …", "Drill down into
 * …"): a period or a linked row by its label, a value through lib/group-key's
 * spoken form, so "(null)", "NULL" and "" do not all sound like nothing or
 * like each other.
 */
export function pointSpokenName(point: Pick<ChartPoint, "category" | "key" | "range">): string {
  if (point.range) return point.category;
  const key = pointKey(point);
  if (key === undefined) return point.category;
  // A foreign key's linked-row label names the point; only a value's own label is respoken.
  return point.category === groupKeyLabel(key) ? groupKeySpoken(key) : point.category;
}
