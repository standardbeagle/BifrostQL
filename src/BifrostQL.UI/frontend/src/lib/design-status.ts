import { useCallback, useState } from "react";

/**
 * A pane's status line speaks for the design it was set on: "Saved "X"."
 * beside an edited design read as saved (R2-07). The status is bound to the
 * design of the render that first shows it, and dropped when the design
 * changes. `sticks` names the ones that are not about the design.
 */
export function useDesignStatus<T>(design: unknown, sticks?: (status: T) => boolean): [T | null, (status: T | null) => void] {
  const current = JSON.stringify(design) ?? "";
  const [entry, setEntry] = useState<{ status: T; design?: string } | null>(null);
  const stale = entry !== null && entry.design !== undefined && entry.design !== current && !sticks?.(entry.status);
  // Set during render (React's pattern for state that follows a value), so no frame shows a stale line.
  if (entry !== null && entry.design === undefined) setEntry({ status: entry.status, design: current });
  else if (stale) setEntry(null);
  const set = useCallback((status: T | null) => setEntry(status === null ? null : { status }), []);
  return [entry === null || stale ? null : entry.status, set];
}
