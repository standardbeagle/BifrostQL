import "./drill.css";
import type { ChartField, DateGrain } from "./chart-model";
import type { DrillPath } from "./drill-model";
import { paneColumnLabel, type PaneTable } from "../lib/pane-schema";

const GRAIN_LEVEL: Record<DateGrain, string> = { year: "Year", quarter: "Quarter", month: "Month", week: "Week", day: "Day", hour: "Hour" };

/** A level's name: "Ordered At" for a column, "Quarter" for a calendar level. */
export function levelName(field: ChartField, table?: Pick<PaneTable, "columns">): string {
  return field.grain ? GRAIN_LEVEL[field.grain] : paneColumnLabel(table, field.column);
}

/** "All years", "All categories": a level over every value. */
const allOf = (name: string) => `All ${name.toLowerCase().replace(/([^aeiou])y$/, "$1ie").replace(/s?$/, "s")}`;

/**
 * Where a drilled chart is: `All years › 2025 › Q2 2025`, each crumb a button
 * back to that level, then Up and "Next level" (every parent at once, Power
 * BI's expand-all). Keyboard-operable: every control is a button.
 */
export function DrillBreadcrumb({ levels, path, table, onPath, label = "Drill levels" }: { levels: ChartField[]; path: DrillPath; table?: Pick<PaneTable, "columns">; onPath: (path: DrillPath) => void; label?: string }) {
  if (levels.length < 2) return null;
  const depth = Math.min(path.length, levels.length - 1);
  const atBottom = depth >= levels.length - 1;
  const root = allOf(levelName(levels[0], table));
  const crumbs = [root, ...path.slice(0, depth).map((step, index) => step.filter ? step.label : allOf(levelName(levels[index + 1], table)))];
  return <nav className="bifrost-drill-breadcrumb" aria-label={label}>
    {/* The › between crumbs is drawn by CSS, so a screen reader reads a plain list. */}
    <ol>{crumbs.map((crumb, index) => <li key={index}>{index === crumbs.length - 1
      ? <span aria-current="location">{crumb}</span>
      : <button type="button" onClick={() => onPath(path.slice(0, index))}>{crumb}</button>}</li>)}</ol>
    <span className="bifrost-drill-breadcrumb__level">Showing {levelName(levels[depth], table).toLowerCase()}</span>
    <button type="button" disabled={depth === 0} onClick={() => onPath(path.slice(0, depth - 1))}>Drill up</button>
    <button type="button" disabled={atBottom} title="Show the next level for every value at once" onClick={() => onPath([...path.slice(0, depth), { label: "", filter: null }])}>Next level</button>
  </nav>;
}
