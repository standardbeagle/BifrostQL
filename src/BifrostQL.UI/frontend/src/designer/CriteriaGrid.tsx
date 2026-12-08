import { useState } from "react";
import type { VisualFilterOperator, VisualSort } from "../lib/visual-query";
import {
  type DesignerState,
  type PlacedColumn,
  parseCriterionValue,
} from "./designer-state";

const OPERATORS: VisualFilterOperator[] = [
  "_eq", "_neq", "_lt", "_lte", "_gt", "_gte", "_contains", "_in", "_between", "_null",
];

/** Operator names a user reads; the option value stays the filter token (UI-039). */
export const OPERATOR_LABELS: Record<VisualFilterOperator, string> = {
  _eq: "= equals",
  _neq: "≠ not equal",
  _lt: "< less than",
  _lte: "≤ at most",
  _gt: "> greater than",
  _gte: "≥ at least",
  _contains: "contains",
  _in: "is one of",
  _between: "between",
  _null: "is null",
};

/**
 * The Access-style bottom grid, transposed: one column per selected field, rows
 * for Field, Table, Sort, Show, then a Criteria row and N Or rows. Editing a
 * cell drives the designer state, which derives the VisualFilter tree + sort.
 */
export function CriteriaGrid({
  state,
  onSetSort,
  onToggleShow,
  onSetCriterion,
}: {
  state: DesignerState;
  onSetSort: (ref: string, column: string, sort: VisualSort) => void;
  onToggleShow: (ref: string, column: string) => void;
  onSetCriterion: (ref: string, column: string, orIndex: number, operator: VisualFilterOperator, text: string) => void;
}) {
  const cols = state.columns;
  if (cols.length === 0) {
    return <div className="qbe-grid qbe-grid--empty" style={styles.empty}>Select columns to set sorting and criteria.</div>;
  }

  // Always offer one empty Or row beyond the deepest existing criteria row.
  const maxCriteria = cols.reduce((m, c) => Math.max(m, c.criteria.length), 0);
  const orRowCount = Math.max(1, maxCriteria) + 1;

  return (
    <div className="qbe-grid" style={styles.wrap}>
      <table style={styles.table}>
        <thead>
          <tr>
            <th style={styles.rowHead} />
            {cols.map((c, i) => (
              <th key={i} style={styles.colHead}>{c.column}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          <tr>
            <td style={styles.rowHead}>Table</td>
            {cols.map((c, i) => <td key={i} style={styles.cell}>{c.tableRef}</td>)}
          </tr>
          <tr>
            <td style={styles.rowHead}>Sort</td>
            {cols.map((c, i) => (
              <td key={i} style={styles.cell}>
                <select
                  className="bifrost-control bifrost-control--compact"
                  value={c.sort}
                  onChange={(e) => onSetSort(c.tableRef, c.column, e.target.value as VisualSort)}
                  aria-label={`Sort ${c.column}`}
                >
                  <option value="none">—</option>
                  <option value="asc">Asc</option>
                  <option value="desc">Desc</option>
                </select>
              </td>
            ))}
          </tr>
          <tr>
            <td style={styles.rowHead}>Show</td>
            {cols.map((c, i) => (
              <td key={i} style={styles.cell}>
                <input type="checkbox" checked={c.show} onChange={() => onToggleShow(c.tableRef, c.column)} aria-label={`Show ${c.column}`} />
              </td>
            ))}
          </tr>
          {Array.from({ length: orRowCount }).map((_, orIndex) => (
            <tr key={orIndex}>
              <td style={styles.rowHead}>{orIndex === 0 ? "Criteria" : "or"}</td>
              {cols.map((c, i) => (
                <CriterionCell key={i} column={c} orIndex={orIndex} onSetCriterion={onSetCriterion} />
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function CriterionCell({
  column,
  orIndex,
  onSetCriterion,
}: {
  column: PlacedColumn;
  orIndex: number;
  onSetCriterion: (ref: string, column: string, orIndex: number, operator: VisualFilterOperator, text: string) => void;
}) {
  const expr = column.criteria[orIndex] ?? null;
  // An operator picked in an empty cell has no criterion to live on yet (an
  // empty value clears the criterion), so the cell holds it until a value lands.
  const [draftOperator, setDraftOperator] = useState<VisualFilterOperator>("_eq");
  const operator = expr?.operator ?? draftOperator;
  const valueText = expr == null ? "" : formatValue(expr.value);

  return (
    <td style={styles.cell}>
      <div style={styles.criterion}>
        <select
          className="bifrost-control bifrost-control--compact"
          value={operator}
          onChange={(e) => {
            const next = e.target.value as VisualFilterOperator;
            setDraftOperator(next);
            onSetCriterion(column.tableRef, column.column, orIndex, next, valueText);
          }}
          aria-label={`${column.column} operator ${orIndex}`}
        >
          {OPERATORS.map((op) => <option key={op} value={op}>{OPERATOR_LABELS[op]}</option>)}
        </select>
        <input
          className="bifrost-control bifrost-control--compact"
          style={styles.value}
          value={valueText}
          placeholder={operator === "_null" ? "(null)" : operator === "_in" || operator === "_between" ? "a, b" : "value"}
          disabled={operator === "_null"}
          onChange={(e) => onSetCriterion(column.tableRef, column.column, orIndex, operator, e.target.value)}
          aria-label={`${column.column} value ${orIndex}`}
        />
      </div>
    </td>
  );
}

// Renders a stored criterion value back into the cell's text box.
function formatValue(value: unknown): string {
  if (value == null) return "";
  if (Array.isArray(value)) return value.join(", ");
  if (typeof value === "boolean") return "";
  return String(value);
}

// Re-exported for callers wiring onSetCriterion -> setColumnCriterion.
export { parseCriterionValue };

const styles: Record<string, React.CSSProperties> = {
  wrap: { borderTop: "1px solid var(--ui-border)", overflow: "auto", fontSize: 12 },
  empty: { padding: 16, color: "var(--ui-muted-foreground)" },
  table: { borderCollapse: "collapse", width: "100%" },
  rowHead: { textAlign: "left", padding: "3px 8px", background: "var(--ui-secondary)", fontWeight: 600, position: "sticky", left: 0, whiteSpace: "nowrap" },
  colHead: { padding: "3px 8px", borderBottom: "1px solid var(--ui-border)", textAlign: "left", whiteSpace: "nowrap" },
  cell: { padding: "3px 8px", borderBottom: "1px solid var(--ui-border)", whiteSpace: "nowrap" },
  criterion: { display: "flex", gap: 4 },
  value: { width: 110 },
};
