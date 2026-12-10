/**
 * The heatmap the Profile view draws its null map with. Slice B owns the shared component
 * (`dba/viz/Heatmap.tsx`); until it merges, this module stands in behind the same narrow
 * interface, and switching is a one-line import change here: nothing else in slice G names
 * the implementation.
 */
export interface HeatmapCell {
  row: string;
  column: string;
  /** 0..1: how strongly the cell is shaded. */
  value: number;
  /** The cell's text equivalent (read by screen readers and shown as its title). */
  label: string;
}

export interface HeatmapProps {
  /** The accessible name of the whole grid. */
  title: string;
  rows: string[];
  columns: string[];
  cells: HeatmapCell[];
}

/** Interim heatmap: a table of shaded, keyboard-focusable cells, each with its text equivalent. */
export function Heatmap({ title, rows, columns, cells }: HeatmapProps) {
  const at = new Map(cells.map((c) => [`${c.row}\u0000${c.column}`, c]));
  return (
    <table className="dba-dt-heatmap" aria-label={title}>
      <thead>
        <tr>
          <td />
          {columns.map((c) => <th key={c} scope="col">{c}</th>)}
        </tr>
      </thead>
      <tbody>
        {rows.map((r) => (
          <tr key={r}>
            <th scope="row">{r}</th>
            {columns.map((c) => {
              const cell = at.get(`${r}\u0000${c}`);
              const value = Math.max(0, Math.min(1, cell?.value ?? 0));
              return (
                <td key={c} tabIndex={0} title={cell?.label} aria-label={cell?.label ?? `${r}, ${c}: no data`}
                  className="dba-dt-heatmap__cell" style={{ background: `color-mix(in srgb, var(--status-warning-border) ${Math.round(value * 100)}%, var(--ui-card))` }}>
                  <span className="dba-dt-sr">{cell?.label}</span>
                </td>
              );
            })}
          </tr>
        ))}
      </tbody>
    </table>
  );
}
