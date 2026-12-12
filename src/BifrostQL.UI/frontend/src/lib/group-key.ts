import type { ChartDrillFilter } from "../charts/chart-model";

/**
 * A group's key in the analysis panes (a chart category or series, a pivot row
 * or column, a report band, a slicer option): SQL NULL is `null`, every other
 * value is its text. The empty string is a value like any other, and a value
 * whose text reads like a marker ("NULL", "(null)", "(blank)") is still that
 * text. Every pane names, identifies and drills a group through this one
 * module, so NULL, "" and the marker-like strings stay four different groups
 * from the aggregate result to the grid the drill opens (A-09, A-10, A-11).
 */
export type GroupKey = string | null;

/** What a NULL group reads as: the label, never a value it could be confused with. */
export const NULL_GROUP_LABEL = "(null)";
/** What an empty-string group reads as. */
export const EMPTY_GROUP_LABEL = "(empty)";

/**
 * Text that reads as one of the markers (NULL, "(null)", "(empty)", "(blank)")
 * or as nothing (spaces only): shown quoted, so it never passes for the NULL or
 * empty group, nor for a blank. The quote is the data tools' rule
 * (DbaValueText's `'NULL'`).
 */
const READS_AS_MARKER = /^(null|\((null|empty|blank)\))$/i;
const needsQuotes = (text: string) => READS_AS_MARKER.test(text) || (text !== "" && text.trim() === "");

/** A row value as a group key: SQL NULL (or a missing value) is null, anything else its text. */
export function groupKeyOf(value: unknown): GroupKey {
  return value === null || value === undefined ? null : String(value);
}

/**
 * A group key as a Map key: NULL and every text apart. `String(value ?? "")`
 * made the NULL group and the "" group one, and the "(null)" label made the
 * NULL group and the text "(null)" one.
 */
export function groupKeyId(value: unknown): string {
  const key = groupKeyOf(value);
  return key === null ? "n" : `s${key}`;
}

/**
 * What a group's heading, axis tick or legend entry shows. NULL reads "(null)",
 * the empty string "(empty)", and a text that reads like either (or like
 * "NULL", "(blank)" or a blank) is quoted: `'NULL'`. `format` turns any other
 * value into text (a number or date as the grid shows it).
 */
export function groupKeyLabel(value: unknown, format: (value: unknown) => string = String): string {
  if (value === null || value === undefined) return NULL_GROUP_LABEL;
  if (value === "") return EMPTY_GROUP_LABEL;
  if (typeof value === "string" && needsQuotes(value)) return `'${value}'`;
  return format(value);
}

/**
 * A group key in an accessible name ("Show rows for …"): a screen reader says
 * "(null)" and "NULL" alike and reads "" as nothing, so the markers are words
 * here: "no value (NULL)", "empty string", and `the text 'NULL'` for a text
 * that reads like a marker.
 */
export function groupKeySpoken(value: unknown, format: (value: unknown) => string = String): string {
  if (value === null || value === undefined) return "no value (NULL)";
  if (value === "") return "empty string";
  if (typeof value === "string" && needsQuotes(value)) return `the text '${value}'`;
  return format(value);
}

/**
 * The grid filter for one group: NULL is `_null` (no `_eq` matches NULL), any
 * other value, the empty string included, is `_eq` that value. `convert` puts
 * the text in the column's scalar (lib/filter-value's filterValueFor).
 */
export function groupKeyFilter(column: string, value: GroupKey, convert: (text: string) => unknown = (text) => text): ChartDrillFilter {
  return value === null ? { column, operator: "_null", value: true } : { column, operator: "_eq", value: convert(value) };
}
