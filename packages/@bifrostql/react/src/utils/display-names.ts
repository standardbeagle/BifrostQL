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
  // Split on underscores, hyphens, spaces, camelCase / acronym boundaries and
  // letter -> digit boundaries (`Wide001` reads "Wide 001"). `IPv4` / `IPv6`
  // stay one word: the boundary rules alone would read them "I Pv 4".
  return stripSchemaPrefix(name)
    .replace(/ipv([46])/gi, '_Ipv$1_')
    .replace(/([a-z\d])([A-Z])/g, '$1 $2')
    .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
    .replace(/([A-Za-z])(\d)/g, '$1 $2')
    .split(/[_\-\s]+/)
    .filter(Boolean)
    .reduce<string[]>((words, word) => {
      const prev = words[words.length - 1];
      if (prev === 'Ipv' && (word === '4' || word === '6'))
        words[words.length - 1] = `${prev}${word}`;
      else words.push(word);
      return words;
    }, []);
}

/**
 * Initialisms a reader expects in capitals wherever a name carries them, in
 * any case (`customer_id`, `CustomerId`, `CUSTOMER_ID` all read "Customer
 * ID"). A plural keeps its lower-case `s`: `order_ids` reads "Order IDs".
 */
const ACRONYMS: ReadonlyMap<string, string> = new Map(
  [
    'ID',
    'GUID',
    'UUID',
    'URL',
    'URI',
    'IP',
    'IPv4',
    'IPv6',
    'API',
    'HTML',
    'XML',
    'JSON',
    'SQL',
    'HTTP',
    'HTTPS',
    'PDF',
    'CSV',
    'UTC',
    'ISBN',
    'SKU',
    'SSN',
    'VAT',
    'ISO',
    'UI',
    'PK',
    'FK',
    'SSL',
    'TLS',
    'DNS',
    'GPS',
    'MIME',
    'QR',
    'UPC',
    'EAN',
    'IBAN',
  ].map((a) => [a.toLowerCase(), a] as const),
);

function displayWord(word: string, keepCapitals: boolean): string {
  if (word.length === 0) return word;
  const lower = word.toLowerCase();
  const acronym = ACRONYMS.get(lower);
  if (acronym) return acronym;
  const singular =
    lower.length > 2 && lower.endsWith('s')
      ? ACRONYMS.get(lower.slice(0, -1))
      : undefined;
  if (singular) return `${singular}s`;
  // A run of capitals the name spells out among lower-case letters
  // (`HTTPStatus`, `EmployeeNPI`) is the author's own initialism: keep it. In
  // an all-capitals name (`ORDER_DATE`) capitals carry no such meaning.
  if (keepCapitals && word.length > 1 && /^[A-Z]+$/.test(word)) return word;
  return word.charAt(0).toUpperCase() + word.slice(1).toLowerCase();
}

/**
 * A column (or any database) name as a Title Case label: `customer_id`,
 * `customerId` and `dbo.customer_id` all read "Customer ID". Known initialisms
 * (ID, GUID, UUID, URL, IP, API, ...) read in capitals, a run of capitals the
 * name spells keeps them, and a number is its own word (`Wide001` reads
 * "Wide 001").
 */
export function humanizeName(name: string): string {
  if (!name) return name;
  const keepCapitals = /[a-z]/.test(stripSchemaPrefix(name));
  return splitWords(name)
    .map((word) => displayWord(word, keepCapitals))
    .join(' ');
}

/**
 * Legacy table and view prefixes that carry no meaning for a reader:
 * `tblStock`, `tbl_stock`, `TBL_STOCK`, `vOpenOrders`, `vw_orders`,
 * `v_open_orders`. Matched only before a word boundary (an upper-case letter
 * or an underscore; for a bare `v`, a capitalised word), so names like `tblx`,
 * `vendor` or `vATRate` keep their letters.
 */
const LEGACY_TABLE_PREFIX =
  /^(?:tbl(?=[A-Z_])|Tbl(?=[A-Z_])|TBL_|vw(?=[A-Z_])|VW_|v(?=[A-Z][a-z])|v(?=_))_?/;

/**
 * {@link humanizeName} for a table or view: also drops a legacy `tbl` / `vw` /
 * `v` prefix, so `dbo.tblOrderHdr` reads "Order Hdr" and `sales.vOpenOrders`
 * "Open Orders". A name that is nothing but the prefix keeps it.
 */
export function humanizeTableName(name: string): string {
  if (!name) return name;
  const bare = stripSchemaPrefix(name);
  const stripped = bare.replace(LEGACY_TABLE_PREFIX, '');
  return humanizeName(stripped.length > 0 ? stripped : bare);
}

/** A table as {@link tableLabels} needs it: its database name and schema. */
export interface TableNameRef {
  /** The table's database name (`Customer`, or qualified `sales.Customer`). */
  name: string;
  /** Its schema (`sales`); absent for an engine without schemas. */
  schema?: string | null;
  /** Its `title` metadata ({@link tableTitle}); absent when it has none. */
  title?: string | null;
}

/** What a table reads as on its own: its title, else its humanized name. */
function ownTableLabel(table: TableNameRef): string {
  return table.title?.trim() || humanizeTableName(table.name);
}

/** The `title` metadata pair a table may carry in `_dbSchema` (MetadataKeys.DataType.Title). */
const TITLE_KEY = 'title';

/** A table's `title` metadata from `_dbSchema`, or null when it has none. */
export function tableTitle(table: {
  metadata?: ReadonlyArray<{ key: string; value: string }> | null;
}): string | null {
  return (
    table.metadata?.find((m) => m.key === TITLE_KEY)?.value?.trim() || null
  );
}

/**
 * The display label of each table in a list, in the list's order: its title, or
 * without one its {@link humanizeTableName}, with the schema added only when another table in
 * the list reads the same ("Customer (sales)" beside "Customer (dbo)"). When
 * the schema does not tell two apart either (a table and a `v`-prefixed view
 * in one schema), the label carries the database name. Every surface that
 * lists tables (the editor's sidebar, pickers, metadata lists, the ERD) labels
 * them through this, so `dbo.Customer` and `sales.Customer` never read as two
 * identical rows.
 */
export function tableLabels(tables: readonly TableNameRef[]): string[] {
  const base = tables.map(ownTableLabel);
  const count = (items: readonly string[]) => {
    const map = new Map<string, number>();
    for (const item of items) map.set(item, (map.get(item) ?? 0) + 1);
    return map;
  };
  const uses = count(base);
  const withSchema = base.map((label, i) =>
    tables[i].schema ? `${label} (${tables[i].schema})` : label,
  );
  const schemaUses = count(withSchema);
  return base.map((label, i) => {
    if ((uses.get(label) ?? 0) < 2) return label;
    if (tables[i].schema && (schemaUses.get(withSchema[i]) ?? 0) < 2)
      return withSchema[i];
    const bare = stripSchemaPrefix(tables[i].name);
    return `${label} (${tables[i].schema ? `${tables[i].schema}.${bare}` : bare})`;
  });
}

/**
 * {@link tableLabels} for one table of a list: its label among `all`. Pass the
 * same object (or an equal name and schema) that `all` holds.
 */
export function tableLabel(
  table: TableNameRef,
  all: readonly TableNameRef[],
): string {
  const index = all.findIndex(
    (t) =>
      t === table ||
      (t.name === table.name && (t.schema ?? null) === (table.schema ?? null)),
  );
  if (index < 0) return ownTableLabel(table);
  return tableLabels(all)[index];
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
