/**
 * Shared columnar result grid, used by both the raw SQL console and the visual
 * query builder's Run output. Takes the same `{columns, rows}` shape produced by
 * the exec-sql and build-and-exec bridge handlers.
 *
 * Rendering is windowed: only the rows currently scrolled into view (plus a
 * small overscan) are mounted. Without this, a query with a large `maxRows`
 * (the bridge default is 1000, but callers can request more) would render
 * every row/cell up front and jank on mount and on every scroll/resize.
 * There is no virtualization dependency in this package, so this is a
 * hand-rolled fixed-row-height window rather than e.g. @tanstack/react-virtual.
 */
import { lazy, Suspense, useRef, useState, useCallback, useLayoutEffect, useMemo } from "react";
import {
  resultCellFormatter,
  buildCsv,
  buildJson,
  filenameFor,
  mimeFor,
  isBinaryDbType,
  type ExportFormat,
} from "@standardbeagle/edit-db";
import { isInspectableBinary, type BinaryCell } from "./BinaryCellDialog.helpers";

// The viewer (and pdf.js behind it) loads only when a binary cell is opened.
const BinaryCellDialog = lazy(() => import("./BinaryCellDialog").then((m) => ({ default: m.BinaryCellDialog })));
import { saveTextFile } from "./lib/save-file";
import { plural } from "./lib/plural";

export interface ResultColumn {
  name: string;
  type: string;
}

/** Header text per column, naming unnamed columns positionally (col1, col2, …). */
function exportHeaders(columns: ResultColumn[]): string[] {
  return columns.map((col, i) => col.name || `col${i + 1}`);
}

// Matches the padding/font-size in `styles.td` below closely enough for a
// stable estimate; rows don't wrap (whiteSpace: "nowrap"), so a fixed height
// is accurate.
const ROW_HEIGHT_PX = 25;
// Extra rows rendered above/below the visible window so fast scrolling
// doesn't flash empty space before the next paint catches up.
const OVERSCAN_ROWS = 10;
// Cells longer than this get their full text as a tooltip (the cell clips it).
const LONG_CELL_CHARS = 40;

export function ResultGrid({
  columns,
  rows,
  label,
}: {
  columns: ResultColumn[];
  rows: unknown[][];
  /**
   * Which result this is, when a pane shows several ("Statement 2"): added to the
   * export buttons' and the region's accessible names, which otherwise read the
   * same in every block (A-18).
   */
  label?: string;
}) {
  const scrollRef = useRef<HTMLDivElement | null>(null);
  const [viewportHeight, setViewportHeight] = useState(0);
  const [scrollTop, setScrollTop] = useState(0);
  const [exportStatus, setExportStatus] = useState<string | null>(null);

  // Export the whole in-memory result (already fully materialized here — no
  // paging) through the shared edit-db util, so the console reuses the one
  // serializer rather than carrying a second CSV/JSON implementation.
  const handleExport = useCallback(
    (format: ExportFormat) => {
      const headers = exportHeaders(columns);
      const content =
        format === "csv"
          ? buildCsv(headers, rows, { bom: true })
          : buildJson(headers, rows);
      // The desktop window's save dialog, else a browser download (lib/save-file).
      setExportStatus(null);
      saveTextFile(filenameFor("query-result", format), content, mimeFor(format))
        .then((path) => setExportStatus(path ? `Saved ${path}` : null))
        .catch((reason: unknown) => setExportStatus(`Export failed: ${reason instanceof Error ? reason.message : String(reason)}`));
    },
    [columns, rows],
  );
  // A result with columns and no rows still exports: a header-only CSV, an empty
  // JSON array (A-16). Only a statement with no result set has nothing to export.
  const canExport = columns.length > 0;
  const exportName = (format: string) => (label ? `Export ${format}, ${label}` : undefined);

  const handleScroll = useCallback(() => {
    if (scrollRef.current) setScrollTop(scrollRef.current.scrollTop);
  }, []);

  useLayoutEffect(() => {
    const el = scrollRef.current;
    if (!el) return;
    setViewportHeight(el.clientHeight);
    if (typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver((entries) => {
      const entry = entries[0];
      if (entry) setViewportHeight(entry.contentRect.height);
    });
    observer.observe(el);
    return () => observer.disconnect();
  }, []);

  const rowCount = rows.length;
  const totalHeight = rowCount * ROW_HEIGHT_PX;

  // Fall back to rendering everything until the viewport has been measured
  // (e.g. first paint), rather than showing a zero-height grid.
  const hasMeasured = viewportHeight > 0;
  const firstVisible = hasMeasured
    ? Math.max(0, Math.floor(scrollTop / ROW_HEIGHT_PX) - OVERSCAN_ROWS)
    : 0;
  const visibleCount = hasMeasured
    ? Math.ceil(viewportHeight / ROW_HEIGHT_PX) + OVERSCAN_ROWS * 2
    : rowCount;
  const lastVisible = hasMeasured
    ? Math.min(rowCount, firstVisible + visibleCount)
    : rowCount;

  const topSpacerHeight = firstVisible * ROW_HEIGHT_PX;
  const bottomSpacerHeight = Math.max(0, totalHeight - lastVisible * ROW_HEIGHT_PX);

  const visibleRows = rows.slice(firstVisible, lastVisible);
  // One formatter per column, from its driver type: the grid's formatting.
  const formatters = useMemo(() => columns.map((col) => resultCellFormatter(col.type)), [columns]);
  // Binary columns (by the driver's type name) get a cell action that opens the binary viewer.
  const binaryColumns = useMemo(() => columns.map((col) => isBinaryDbType(col.type ?? "")), [columns]);
  const [openCell, setOpenCell] = useState<BinaryCell | null>(null);

  return (
    <div style={styles.wrap}>
      <div style={styles.toolbar}>
        <button
          type="button"
          className="bifrost-btn"
          onClick={() => handleExport("csv")}
          disabled={!canExport}
          aria-label={exportName("CSV")}
        >
          Export CSV
        </button>
        <button
          type="button"
          className="bifrost-btn"
          onClick={() => handleExport("json")}
          disabled={!canExport}
          aria-label={exportName("JSON")}
        >
          Export JSON
        </button>
        <span role="status">{exportStatus}</span>
      </div>
      <div
        className="result-grid"
        // A scroller with no focusable content inside is unreachable from the
        // keyboard: focusable, it scrolls with the arrow and page keys (UI-036).
        tabIndex={0}
        role="region"
        aria-label={`${label ? `${label} results` : "Query results"}, ${plural(rowCount, "row")}`}
        style={styles.gridWrap}
        ref={scrollRef}
        onScroll={handleScroll}
      >
      <table style={styles.table}>
        <thead>
          <tr>
            {columns.map((col, i) => (
              <th key={i} style={styles.th} title={col.type}>
                {col.name || `col${i + 1}`}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {topSpacerHeight > 0 && (
            <tr aria-hidden="true">
              <td colSpan={columns.length || 1} style={{ ...styles.spacer, height: topSpacerHeight }} />
            </tr>
          )}
          {visibleRows.map((row, i) => {
            const r = firstVisible + i;
            return (
              <tr key={r}>
                {row.map((cell, c) => {
                  const raw = rawText(cell);
                  // Long text is clipped to the cell with its full value in the
                  // tooltip; unclipped it ran the row past every other column.
                  const inspectable = isInspectableBinary(binaryColumns[c] ?? false, cell);
                  return (
                    <td key={c} style={styles.td} title={!inspectable && raw.length > LONG_CELL_CHARS ? raw : undefined}>
                      {inspectable ? (
                        <button
                          type="button"
                          className="bifrost-btn result-grid__binary"
                          style={styles.binaryButton}
                          aria-label={`Inspect ${columns[c]?.name || `col${c + 1}`} of row ${r + 1}`}
                          onClick={() => setOpenCell({ column: columns[c]?.name ?? "", type: columns[c]?.type ?? "", row: r, base64: cell })}
                        >
                          Inspect
                        </button>
                      ) : null}
                      {(formatters[c] ?? resultCellFormatter(undefined))(cell)}
                    </td>
                  );
                })}
              </tr>
            );
          })}
          {bottomSpacerHeight > 0 && (
            <tr aria-hidden="true">
              <td colSpan={columns.length || 1} style={{ ...styles.spacer, height: bottomSpacerHeight }} />
            </tr>
          )}
        </tbody>
      </table>
      </div>
      {openCell && (
        <Suspense fallback={null}>
          <BinaryCellDialog cell={openCell} onClose={() => setOpenCell(null)} />
        </Suspense>
      )}
    </div>
  );
}

/** A cell's stored value as text: the long-cell tooltip and nothing else. */
function rawText(value: unknown): string {
  if (value === null || value === undefined) return "";
  return typeof value === "object" ? JSON.stringify(value) : String(value);
}

const styles: Record<string, React.CSSProperties> = {
  wrap: { display: "flex", flexDirection: "column", flex: 1, minHeight: 0 },
  toolbar: { display: "flex", gap: 6, justifyContent: "flex-end", padding: "0 0 6px" },
  gridWrap: { flex: 1, minHeight: 0, overflow: "auto", border: "1px solid var(--ui-border)", borderRadius: 6 },
  table: { borderCollapse: "collapse", width: "100%", fontSize: 13 },
  th: {
    position: "sticky",
    top: 0,
    background: "var(--ui-secondary)",
    textAlign: "left",
    padding: "6px 10px",
    borderBottom: "1px solid var(--ui-border)",
    whiteSpace: "nowrap",
  },
  td: {
    padding: "4px 10px",
    borderBottom: "1px solid var(--ui-border)",
    whiteSpace: "nowrap",
    maxWidth: "32rem",
    overflow: "hidden",
    textOverflow: "ellipsis",
    // Values read as the grid's do (proportional, tabular figures), not a terminal.
    fontVariantNumeric: "tabular-nums",
  },
  binaryButton: { padding: "0 6px", marginRight: 6, fontSize: 12 },
  spacer: {
    padding: 0,
    border: "none",
  },
};
