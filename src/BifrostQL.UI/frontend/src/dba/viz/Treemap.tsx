import { useEffect, useRef, useState } from 'react';
import { formatBytes } from '../bytes';
import { heatFill, squarify, type SpaceCell } from './space-model';
import { plural } from '../../lib/plural';

export interface TreemapProps {
  cells: readonly SpaceCell[];
  /** What the area measures, for the accessible description ("used space"). */
  measureLabel: string;
  /** What the colour shows ("unused share"). */
  colourLabel: string;
  height?: number;
  onDrill?: (cell: SpaceCell) => void;
}

const LABEL_MIN_W = 48;
const LABEL_MIN_H = 30;

/**
 * A squarified treemap of one level of a space tree (spec 2d): one rectangle per child, area
 * by the chosen measure, colour by unused or fragmented share through theme tokens. Clicking a
 * cell with children drills into it. The SVG is a picture (role="img" with a summary); the
 * keyboard path and the numbers are the data table next to it, which the Explorer always
 * offers, so the rectangles themselves take no focus.
 */
export function Treemap({ cells, measureLabel, colourLabel, height = 360, onDrill }: TreemapProps) {
  const box = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(800);

  useEffect(() => {
    const el = box.current;
    if (!el || typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(([entry]) => {
      const w = Math.floor(entry.contentRect.width);
      if (w > 0) setWidth(w);
    });
    observer.observe(el);
    return () => observer.disconnect();
  }, []);

  const rects = squarify(cells.map((c) => c.value), { x: 0, y: 0, w: width, h: height });
  const shown = cells.filter((_, i) => rects[i]);
  const largest = shown.slice(0, 3).map((c) => `${c.name} ${c.share.toFixed(0)} %`).join(', ');
  const summary = shown.length === 0
    ? 'Nothing to show at this level.'
    : `Treemap of ${plural(shown.length, 'object')} by ${measureLabel}, coloured by ${colourLabel}. Largest: ${largest}.`;

  return (
    <div ref={box} className="dba-treemap">
      <svg role="img" aria-label={summary} width={width} height={height} viewBox={`0 0 ${width} ${height}`} className="dba-treemap__svg">
        {cells.map((cell, i) => {
          const r = rects[i];
          if (!r) return null;
          const label = r.w >= LABEL_MIN_W && r.h >= LABEL_MIN_H;
          return (
            <g
              key={`${cell.index}-${cell.name}`}
              data-cell-kind={cell.kind}
              data-cell-name={cell.name}
              className={cell.drillable && onDrill ? 'dba-treemap__cell dba-treemap__cell--drill' : 'dba-treemap__cell'}
              onClick={cell.drillable && onDrill ? () => onDrill(cell) : undefined}
            >
              <rect x={r.x} y={r.y} width={Math.max(0, r.w)} height={Math.max(0, r.h)} fill={heatFill(cell.heat)} stroke="var(--ui-card)" strokeWidth={1}>
                <title>{`${cell.name}: ${formatBytes(cell.value)} (${cell.share.toFixed(1)} %)`}</title>
              </rect>
              {label && (
                <text x={r.x + 6} y={r.y + 16} className="dba-treemap__label">
                  <tspan>{truncate(cell.name, Math.floor((r.w - 10) / 7))}</tspan>
                  <tspan x={r.x + 6} dy={14} className="dba-treemap__size">{formatBytes(cell.value)}</tspan>
                </text>
              )}
            </g>
          );
        })}
      </svg>
    </div>
  );
}

function truncate(text: string, max: number): string {
  if (max <= 1) return '';
  return text.length <= max ? text : `${text.slice(0, Math.max(1, max - 1))}…`;
}
