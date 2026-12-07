/**
 * The one place a database table or column name becomes a display label.
 *
 * Every client surface (edit-db's schema labels, the desktop UI's ERD, query
 * builder, forms, charts and pivot) calls these, so a legacy `tblStock` reads
 * "Stock" everywhere instead of on whichever screen was fixed last. Guarded by
 * edit-db's `src/lib/display-names-hygiene.test.ts`, which fails on a second
 * name-splitting implementation in any of the three client packages.
 */

function stripSchemaPrefix(name: string): string {
  const dotIndex = name.lastIndexOf('.');
  return dotIndex >= 0 ? name.slice(dotIndex + 1) : name;
}

function splitWords(name: string): string[] {
  // Split on underscores, hyphens, spaces and camelCase / acronym boundaries.
  return stripSchemaPrefix(name)
    .replace(/([a-z\d])([A-Z])/g, '$1 $2')
    .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
    .split(/[_\-\s]+/)
    .filter(Boolean);
}

function titleCase(word: string): string {
  if (word.length === 0) return word;
  return word.charAt(0).toUpperCase() + word.slice(1).toLowerCase();
}

/**
 * A column (or any database) name as a Title Case label: `customer_id`,
 * `customerId` and `dbo.customer_id` all read "Customer Id".
 */
export function humanizeName(name: string): string {
  if (!name) return name;
  return splitWords(name).map(titleCase).join(' ');
}

/**
 * Legacy table-name prefixes that carry no meaning for a reader: `tblStock`,
 * `tbl_stock`, `TBL_STOCK`. Matched only before a word boundary (an upper-case
 * letter or an underscore), so a name like `tblx` keeps its letters.
 */
const LEGACY_TABLE_PREFIX = /^(?:tbl(?=[A-Z_])|Tbl(?=[A-Z_])|TBL_)_?/;

/**
 * {@link humanizeName} for a table: also drops a legacy `tbl` prefix, so
 * `dbo.tblOrderHdr` reads "Order Hdr" rather than "Tbl Order Hdr". A name that
 * is nothing but the prefix keeps it.
 */
export function humanizeTableName(name: string): string {
  if (!name) return name;
  const bare = stripSchemaPrefix(name);
  const stripped = bare.replace(LEGACY_TABLE_PREFIX, '');
  return humanizeName(stripped.length > 0 ? stripped : bare);
}

/** The `label` metadata pair a column may carry in `_dbSchema` (MetadataKeys.Ui.Label). */
const LABEL_KEY = 'label';

/**
 * A column's display label: its `label` metadata when it has one
 * (`dbo.orders.order_dt { label: Ordered }` reads "Ordered"), else
 * {@link humanizeName} of its database name. `_dbSchema` publishes a column's
 * `label` pair to every caller, so a header, form field or filter that shows
 * a column calls this, never `humanizeName` alone.
 */
export function columnLabel(column: {
  dbName: string;
  metadata?: ReadonlyArray<{ key: string; value: string }> | null;
}): string {
  const label = column.metadata
    ?.find((m) => m.key === LABEL_KEY)
    ?.value?.trim();
  return label ? label : humanizeName(column.dbName);
}
