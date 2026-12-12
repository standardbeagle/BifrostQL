/**
 * The app's one count label: "1 row", "2 rows", "1 outlier". A count is never
 * written "row(s)" or with a fixed plural ("1 outliers", H-21 / A-12). Import
 * this; do not write another.
 *
 * `many` is for an irregular plural ("index", "indexes"). The number is shown
 * with the locale's digit grouping.
 */
export function plural(n: number, one: string, many = `${one}s`): string {
  return `${n.toLocaleString()} ${n === 1 ? one : many}`;
}

/** "1 row", "2 rows", "0 rows": the SQL console's and the query builder's result counts (A-24). */
export function rowCount(n: number): string {
  return plural(n, 'row');
}
