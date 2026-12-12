import { useId, useState } from "react";
import type { BuilderSchema } from "../lib/builder-bridge";
import { tableLabel } from "./table-label";

/**
 * Left-hand palette listing every table in the active connection's schema. The
 * user clicks Add to place a table on the design canvas. A search box narrows
 * the list by what it shows or by the database name ("order" finds "Order
 * Lines" and "sales.orders"); a database with hundreds of tables was a long
 * scroll. Placement lives in the designer state owned by the parent.
 */
export function TablePalette({
  schema,
  onAddTable,
}: {
  schema: BuilderSchema;
  onAddTable: (qualified: string) => void;
}) {
  const [query, setQuery] = useState("");
  const searchId = useId();
  const needle = query.trim().toLowerCase();
  const rows = schema.tables
    .map((t) => ({ table: t, label: tableLabel(t.qualified, schema.tables) }))
    .filter(({ table, label }) => needle === ""
      || label.toLowerCase().includes(needle)
      || table.qualified.toLowerCase().includes(needle));
  return (
    <div className="qbe-palette bifrost-split__side" style={styles.palette}>
      <div style={styles.header}>Tables</div>
      {schema.tables.length > 0 && (
        <div style={styles.search}>
          <label htmlFor={searchId} style={styles.visuallyHidden}>Search tables</label>
          <input
            id={searchId}
            type="search"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="Search tables"
            className="bifrost-control bifrost-control--compact"
            style={styles.searchInput}
          />
        </div>
      )}
      <ul style={styles.list} aria-label="Tables">
        {rows.map(({ table: t, label }) => (
          <li key={t.qualified} style={styles.row}>
            <span style={styles.name} title={t.qualified}>
              {label}
            </span>
            <button
              type="button"
              style={styles.add}
              onClick={() => onAddTable(t.qualified)}
              aria-label={`Add ${label}`}
              title={`Add ${t.qualified} to the query`}
            >
              +
            </button>
          </li>
        ))}
        {schema.tables.length === 0 && <li style={styles.empty}>No tables</li>}
        {schema.tables.length > 0 && rows.length === 0 && (
          <li style={styles.empty} role="status">No table matches “{query.trim()}”.</li>
        )}
      </ul>
    </div>
  );
}

const styles: Record<string, React.CSSProperties> = {
  // Width, border and scrolling come from .bifrost-split__side (app.css), which
  // stacks the palette above the canvas in a narrow window (A-04).
  palette: { "--bifrost-split-size": "220px" } as React.CSSProperties,
  header: { fontWeight: 600, padding: "8px 12px", fontSize: 13, borderBottom: "1px solid var(--ui-border)" },
  search: { padding: "6px 12px", borderBottom: "1px solid var(--ui-border)" },
  // Look (border token, font, padding) from the shared .bifrost-control; only the fit here.
  searchInput: { width: "100%", boxSizing: "border-box" },
  visuallyHidden: { position: "absolute", width: 1, height: 1, overflow: "hidden", clip: "rect(0 0 0 0)", whiteSpace: "nowrap" },
  list: { listStyle: "none", margin: 0, padding: 0 },
  row: { display: "flex", alignItems: "center", justifyContent: "space-between", padding: "4px 12px", fontSize: 13 },
  name: { overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" },
  add: { border: "1px solid currentColor", background: "transparent", borderRadius: 4, cursor: "pointer", width: 22, lineHeight: "18px" },
  empty: { padding: "8px 12px", color: "var(--ui-muted-foreground)", fontSize: 12 },
};
