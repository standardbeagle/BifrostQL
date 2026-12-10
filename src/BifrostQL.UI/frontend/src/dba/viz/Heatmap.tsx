import { useId, useMemo, useRef, useState, type KeyboardEvent } from 'react';
import {
  cellText,
  formatHeatValue,
  heatColor,
  heatDomain,
  heatShare,
  type HeatmapAxis,
  type HeatmapCell,
  type HeatmapScale,
} from './heatmap-model';
import './heatmap.css';

export type { HeatmapAxis, HeatmapCell, HeatmapScale } from './heatmap-model';

/**
 * Props of the shared DBA heatmap (owned by the index-health slice; the recording, monitor
 * and data-issues views import it). The API is stable: add optional props, never change these.
 */
export interface HeatmapProps {
  /** The caption and the grid's accessible name ("Index usage: reads against writes"). */
  title: string;
  /** Rows top to bottom, columns left to right. Cells join to them by key. */
  rows: readonly HeatmapAxis[];
  columns: readonly HeatmapAxis[];
  /** Sparse: a (row, column) with no cell is drawn empty and read as "no data". */
  cells: readonly HeatmapCell[];
  /** Default `sequential`. */
  scale?: HeatmapScale;
  /** The value range the colours span; default from the values (`heatDomain`). */
  domain?: [number, number];
  /** How values read in text and the data table. Default: thousands separators. */
  formatValue?: (value: number) => string;
  /** Legend words for the two ends ("Fewer reads" / "More reads"). */
  lowLabel?: string;
  highLabel?: string;
  /** Enter, Space or a click on a cell. */
  onCellActivate?: (cell: HeatmapCell) => void;
  /** Hide the row (or column) headers when the axis says nothing (one-row strips). */
  hideRowHeaders?: boolean;
  hideColumnHeaders?: boolean;
  /** Pixel size of a cell. Default 22. */
  cellSize?: number;
}

/**
 * A heatmap as an ARIA grid: one Tab stop, arrow keys move between cells (Home/End within a
 * row, Ctrl+Home/End to the corners), and every cell has a text equivalent as its accessible
 * name and tooltip. "Show as table" swaps the colours for a plain table of the same values
 * (for reading, copying and screen readers that prefer tables). Colours are theme tokens.
 */
export function Heatmap({
  title,
  rows,
  columns,
  cells,
  scale = 'sequential',
  domain,
  formatValue = formatHeatValue,
  lowLabel = 'Low',
  highLabel = 'High',
  onCellActivate,
  hideRowHeaders,
  hideColumnHeaders,
  cellSize = 22,
}: HeatmapProps) {
  const captionId = useId();
  const [asTable, setAsTable] = useState(false);
  const [focus, setFocus] = useState<[number, number]>([0, 0]);
  const cellRefs = useRef(new Map<string, HTMLTableCellElement>());

  const lookup = useMemo(() => {
    const map = new Map<string, HeatmapCell>();
    for (const cell of cells) map.set(`${cell.row}\u0000${cell.column}`, cell);
    return map;
  }, [cells]);
  const range = useMemo(() => domain ?? heatDomain(cells.map((c) => c.value), scale), [domain, cells, scale]);

  if (rows.length === 0 || columns.length === 0) {
    return <p className="dba-heatmap__empty">{title}: nothing to show.</p>;
  }

  const [fr, fc] = [Math.min(focus[0], rows.length - 1), Math.min(focus[1], columns.length - 1)];
  const at = (r: number, c: number) => lookup.get(`${rows[r].key}\u0000${columns[c].key}`);

  const move = (r: number, c: number) => {
    const next: [number, number] = [Math.max(0, Math.min(rows.length - 1, r)), Math.max(0, Math.min(columns.length - 1, c))];
    setFocus(next);
    cellRefs.current.get(`${next[0]}:${next[1]}`)?.focus();
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTableCellElement>, r: number, c: number) => {
    const keys: Record<string, () => void> = {
      ArrowRight: () => move(r, c + 1),
      ArrowLeft: () => move(r, c - 1),
      ArrowDown: () => move(r + 1, c),
      ArrowUp: () => move(r - 1, c),
      Home: () => (event.ctrlKey ? move(0, 0) : move(r, 0)),
      End: () => (event.ctrlKey ? move(rows.length - 1, columns.length - 1) : move(r, columns.length - 1)),
      PageDown: () => move(r + 5, c),
      PageUp: () => move(r - 5, c),
    };
    const action = keys[event.key];
    if (action) {
      event.preventDefault();
      action();
      return;
    }
    if ((event.key === 'Enter' || event.key === ' ') && onCellActivate) {
      const cell = at(r, c);
      if (cell && cell.value !== null) {
        event.preventDefault();
        onCellActivate(cell);
      }
    }
  };

  const [lo, hi] = range;
  return (
    <figure className="dba-heatmap">
      <figcaption id={captionId} className="dba-heatmap__caption">
        <span>{title}</span>
        <button type="button" className="dba-link-button" aria-pressed={asTable} onClick={() => setAsTable((v) => !v)}>
          {asTable ? 'Show as heatmap' : 'Show as table'}
        </button>
      </figcaption>
      {asTable ? (
        <div className="dba-heatmap__scroll">
          <table className="dba-heatmap__table" aria-labelledby={captionId}>
            <thead>
              <tr>
                <th scope="col">Row</th>
                <th scope="col">Column</th>
                <th scope="col">Value</th>
              </tr>
            </thead>
            <tbody>
              {rows.flatMap((row) =>
                columns.map((column) => {
                  const cell = lookup.get(`${row.key}\u0000${column.key}`);
                  if (!cell || cell.value === null) return null;
                  return (
                    <tr key={`${row.key}\u0000${column.key}`}>
                      <th scope="row">{row.label}</th>
                      <td>{column.label}</td>
                      <td>{cell.label ?? formatValue(cell.value)}{cell.detail ? ` (${cell.detail})` : ''}</td>
                    </tr>
                  );
                }),
              )}
            </tbody>
          </table>
        </div>
      ) : (
        <>
          <div className="dba-heatmap__scroll">
            <table role="grid" className="dba-heatmap__grid" aria-labelledby={captionId} style={{ ['--dba-heat-cell' as string]: `${cellSize}px` }}>
              {!hideColumnHeaders && (
                <thead>
                  <tr role="row">
                    {!hideRowHeaders && <td aria-hidden="true" />}
                    {columns.map((column) => (
                      <th key={column.key} role="columnheader" scope="col" className="dba-heatmap__colhead" title={column.label}>
                        <span>{column.label}</span>
                      </th>
                    ))}
                  </tr>
                </thead>
              )}
              <tbody>
                {rows.map((row, r) => (
                  <tr key={row.key} role="row">
                    {!hideRowHeaders && (
                      <th role="rowheader" scope="row" className="dba-heatmap__rowhead" title={row.label}>{row.label}</th>
                    )}
                    {columns.map((column, c) => {
                      const cell = at(r, c);
                      const text = cellText(cell, row, column, formatValue);
                      const share = heatShare(cell?.value ?? null, range, scale);
                      return (
                        <td
                          key={column.key}
                          role="gridcell"
                          ref={(el) => {
                            const key = `${r}:${c}`;
                            if (el) cellRefs.current.set(key, el);
                            else cellRefs.current.delete(key);
                          }}
                          tabIndex={r === fr && c === fc ? 0 : -1}
                          aria-label={text}
                          title={cell?.detail ? `${text}\n${cell.detail}` : text}
                          className={share === null ? 'dba-heatmap__cell dba-heatmap__cell--empty' : 'dba-heatmap__cell'}
                          style={{ background: heatColor(share, scale) }}
                          data-value={cell?.value ?? undefined}
                          onFocus={() => setFocus([r, c])}
                          onKeyDown={(event) => onKeyDown(event, r, c)}
                          onClick={() => { if (cell && cell.value !== null) onCellActivate?.(cell); }}
                        />
                      );
                    })}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          <div className="dba-heatmap__legend" aria-hidden="true">
            <span>{lowLabel} ({formatValue(lo)})</span>
            <span
              className="dba-heatmap__ramp"
              style={{
                background: scale === 'diverging'
                  ? `linear-gradient(to right, ${heatColor(-1, scale)}, ${heatColor(0, scale)}, ${heatColor(1, scale)})`
                  : `linear-gradient(to right, ${heatColor(0, scale)}, ${heatColor(1, scale)})`,
              }}
            />
            <span>{highLabel} ({formatValue(hi)})</span>
          </div>
        </>
      )}
    </figure>
  );
}
