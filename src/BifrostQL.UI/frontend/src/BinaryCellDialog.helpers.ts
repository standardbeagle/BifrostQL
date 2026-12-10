import { base64ToBytes } from "@standardbeagle/edit-db";

/** One console cell opened in the binary viewer. */
export interface BinaryCell {
  column: string;
  type: string;
  row: number;
  base64: string;
}

/** Whether a console cell holds bytes the viewer can open: a binary column's base64 string. */
export function isInspectableBinary(isBinaryColumn: boolean, value: unknown): value is string {
  if (!isBinaryColumn || typeof value !== "string") return false;
  try {
    base64ToBytes(value);
    return true;
  } catch {
    return false;
  }
}
