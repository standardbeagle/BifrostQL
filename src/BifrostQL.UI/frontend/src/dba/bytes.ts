/**
 * The one byte formatter of the DBA pane. Every tab divides by 1024, so the labels are the
 * binary ones (KiB, MiB): Monitor said MiB and the other tabs said MB for the same numbers
 * (H-14). Import this; do not write another.
 */
const BYTE_UNITS = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'];

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes)) return '–';
  let value = Math.abs(bytes);
  let unit = 0;
  while (value >= 1024 && unit < BYTE_UNITS.length - 1) { value /= 1024; unit += 1; }
  const shown = unit === 0 ? value.toFixed(0) : value >= 100 ? value.toFixed(0) : value >= 10 ? value.toFixed(1) : value.toFixed(2);
  return `${bytes < 0 ? '-' : ''}${shown} ${BYTE_UNITS[unit]}`;
}

/** An axis tick at a round size: "1 KiB", "1 MiB", not "1.00 KiB". */
export function formatByteTick(bytes: number): string {
  return formatBytes(bytes).replace(/\.0+(?= )/, '');
}
