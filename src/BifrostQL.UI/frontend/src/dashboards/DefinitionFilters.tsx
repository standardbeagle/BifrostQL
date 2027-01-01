import { andFilters } from "../charts/drill-model";
import { paneColumnLabel, type PaneTable } from "../lib/pane-schema";
import { groupKeyLabel } from "../lib/group-key";
import { describeFilter, FILTER_OPS, type FilterOp } from "./filter-context";
import "./dashboard.css";

/**
 * The filter a chart or pivot definition carries (the grid's Visualize, a
 * saved object, an Assistant card), as the dashboard's filter strip shows one.
 * Without it the numbers were narrowed with nothing on screen saying so.
 */

type Filter = Record<string, unknown>;

/** `{ _gt: 10 }`: a column's operators, not a linked table's filter. */
const isOperators = (value: unknown): value is Filter =>
  !!value && typeof value === "object" && !Array.isArray(value) && Object.keys(value).every((key) => key.startsWith("_"));

/** The parts ANDed together, each removable on its own. */
function parts(filter: Filter): Filter[] {
  return Object.entries(filter).flatMap(([key, value]) => {
    if (key === "and") return (value as Filter[]).flatMap(parts);
    if (key !== "or" && isOperators(value)) return Object.entries(value).map(([op, operand]) => ({ [key]: { [op]: operand } }));
    return [{ [key]: value }];
  });
}

const OPERATOR_WORDS: Record<string, string> = {
  _neq: "is not", _gt: "is over", _gte: "is at least", _lt: "is under", _lte: "is at most",
  _nin: "is not any of", _ncontains: "does not contain", _starts_with: "starts with", _ends_with: "ends with",
};

/** One part in the grid's words: "Status: open", "Total is over 10", "Customer → Region: West". */
function describePart(part: Filter, table: PaneTable | undefined): string {
  const [key, value] = Object.entries(part)[0];
  if (key === "or") {
    return (value as Filter[]).map((branch) => {
      const all = parts(branch).map((item) => describePart(item, table));
      return all.length > 1 ? `(${all.join(" and ")})` : all[0];
    }).join(" or ");
  }
  if (!isOperators(value)) return `${paneColumnLabel(table, key)} → ${parts(value as Filter).map((item) => describePart(item, undefined)).join(" and ")}`;
  const [op, operand] = Object.entries(value)[0];
  const values = Array.isArray(operand) ? operand : [operand];
  if (FILTER_OPS.includes(op as FilterOp) && !(op === "_null" && !operand)) {
    return describeFilter({ target: { table: table?.graphQlName ?? "", column: key }, op: op as FilterOp, values, labels: [], origin: "" }, table ? [table] : undefined);
  }
  const words = op === "_null" ? "is not null" : `${OPERATOR_WORDS[op] ?? op.slice(1).replace(/_/g, " ")} ${values.map((item) => groupKeyLabel(item)).join(", ")}`;
  return `${paneColumnLabel(table, key)} ${words}`;
}

export function DefinitionFilters({ label, filter, table, onChange }: { label: string; filter: Filter | undefined; table: PaneTable | undefined; onChange: (filter: Filter | undefined) => void }) {
  const all = filter ? parts(filter) : [];
  if (all.length === 0) return null;
  return <section className="bifrost-dashboard-filters" aria-label={label}>
    <h3>Filtered to</h3>
    <ul>{all.map((part, index) => {
      const text = describePart(part, table);
      return <li key={`${index}:${text}`}><span>{text}</span><button type="button" aria-label={`Remove filter ${text}`} onClick={() => onChange(andFilters(...all.filter((_, i) => i !== index)))}>×</button></li>;
    })}</ul>
  </section>;
}
