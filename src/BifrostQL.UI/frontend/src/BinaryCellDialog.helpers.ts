/** One console cell opened in the binary viewer. */
export interface BinaryCell {
  column: string;
  type: string;
  row: number;
  base64: string;
}

/** Standard or URL-safe base64, whitespace allowed, padded or not: what `base64ToBytes` decodes. */
const BASE64 = /^[A-Za-z0-9+/_\-\s]*={0,2}\s*$/;

/**
 * Whether a console cell holds bytes the viewer can open: a binary column's base64 string.
 * Checked by its characters and length, never by decoding it: the grid asks for every visible
 * binary cell on every render, and a cell can hold megabytes.
 */
export function isInspectableBinary(isBinaryColumn: boolean, value: unknown): value is string {
  if (!isBinaryColumn || typeof value !== "string" || !BASE64.test(value)) return false;
  // One base64 character past a whole group carries 6 bits, less than a byte: atob refuses it.
  return value.replace(/[\s=]/g, "").length % 4 !== 1;
}
