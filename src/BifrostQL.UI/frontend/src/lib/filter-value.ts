import type { PaneColumn } from "./pane-schema";

const NUMBER_SCALARS = new Set(["Int", "Float", "Short", "Byte"]);

/**
 * A value a chart or slicer holds as text ("7", "true") in the form the
 * column's filter scalar takes as a GraphQL variable. `Int` refuses the
 * string "7", so a filter by a category key sent as text failed; BigInt and
 * Decimal take decimal strings (and need them to stay exact), so those stay
 * text, as does every other scalar.
 */
export function filterValueFor(column: Pick<PaneColumn, "paramType"> | undefined, value: unknown): unknown {
  if (typeof value !== "string") return value;
  const scalar = column?.paramType?.replace("!", "");
  if (scalar && NUMBER_SCALARS.has(scalar)) {
    const number = Number(value);
    return value.trim() !== "" && Number.isFinite(number) ? number : value;
  }
  if (scalar === "Boolean") return value === "true" || value === "1" ? true : value === "false" || value === "0" ? false : value;
  return value;
}

/** A column's filter takes dates: a date-range control can drive it. */
export function isTemporalColumn(column: Pick<PaneColumn, "paramType" | "dbType" | "supportsDateGrain"> | undefined): boolean {
  if (!column) return false;
  return column.supportsDateGrain === true || /^(DateTime|DateTimeOffset|Date|DateOnly)!?$/.test(column.paramType ?? "");
}

/** A column filtered by `_contains`: only a text scalar has it. */
export function isTextColumn(column: Pick<PaneColumn, "paramType"> | undefined): boolean {
  return (column?.paramType ?? "String").replace("!", "") === "String";
}
