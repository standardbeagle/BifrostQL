/**
 * The server clamps every read to its `max-query-rows` (`_maxQueryRows`, which
 * the pane schema carries). A read that asks for more than that and comes back
 * with that many rows was cut there, or may have been: the row past a pane's
 * own cap, its usual sign of more, never arrives.
 */
export function cutAtCeiling(rows: number, asked: number, ceiling: number | null | undefined): boolean {
  return !!ceiling && asked > ceiling && rows >= ceiling;
}

export const ceilingNote = (ceiling: number) => `the server returns at most ${ceiling} rows per request`;
