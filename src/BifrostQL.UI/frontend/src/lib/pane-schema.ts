import { columnLabel, formatCellForDisplay, humanizeTableName, tableLabels, tableTitle } from '@bifrostql/react';
import { fetchForeignLabels as fetchEditorForeignLabels, unmatchedKeyText, type ForeignLabelMap, type GraphQLFetcher } from '@standardbeagle/edit-db';
import { tableFilterTypeName } from './visual-filter';

/**
 * The schema the secondary panes (reports, charts, pivot) read, with the
 * labels a reader sees. Each pane used to ask `_dbSchema` for bare GraphQL
 * names and print them: report headers said `customer_id` and `ordered_at`
 * where the grid says "Customer Id" and "Ordered At", and a foreign key showed
 * the id where the grid shows the linked row's label (R2-12). Labels come from
 * `@bifrostql/react`'s columnLabel (a column's `label` metadata, else its
 * humanized name), the same function edit-db's grid headers use.
 */
export const PANE_SCHEMA_QUERY = 'query PaneSchema { _maxQueryRows _dbSchema { schema dbName graphQlName labelColumn primaryKeys metadata { key value } columns { dbName graphQlName paramType dbType scale isPrimaryKey isUnique supportsDateGrain metadata { key value } } singleJoins { fieldName sourceColumnNames destinationTable destinationColumnNames } } }';

interface WireColumn { dbName?: string; graphQlName: string; paramType?: string | null; dbType?: string | null; scale?: number | null; isPrimaryKey?: boolean | null; isUnique?: boolean | null; supportsDateGrain?: boolean | null; metadata?: ReadonlyArray<{ key: string; value: string }> | null }
interface WireJoin { fieldName: string; sourceColumnNames: string[]; destinationTable: string; destinationColumnNames?: string[] | null }
interface WireTable { schema?: string; dbName?: string; graphQlName: string; metadata?: { key: string; value: string }[] | null; labelColumn?: string | null; primaryKeys?: string[] | null; columns: WireColumn[]; singleJoins?: WireJoin[] | null }

export interface PaneColumn { dbName: string; graphQlName: string; label: string; /** The GraphQL scalar its filter takes (`Int`, `String`, `DateTime`, ...). */ paramType?: string | null; dbType?: string | null; scale?: number | null; isPrimaryKey?: boolean; isUnique?: boolean; /** The server can bucket it by a date grain (`<table>Aggregate(groupByGrain:)`). */ supportsDateGrain?: boolean }
/**
 * How a foreign-key column shows its linked row: select `field { labelColumn }`
 * and print that. Only for a single-column key; a composite key keeps the raw
 * value. A target labelled by its key links through that key (`labelColumn`
 * is the key), so the key prints as itself and one no row has reads as matching nothing.
 */
export interface PaneForeignLabel {
  field: string;
  labelColumn: string;
  /** The GraphQL type of the foreign-key column: says whether a 0 no row has means "none". */
  keyType?: string;
  /**
   * The linked table and the column the key points at, for surfaces that hold
   * only the key (a pivot row key, a chart category): they look the labels up
   * by key through fetchForeignLabels. Absent when the schema did not say.
   */
  lookup?: { table: string; keyColumn: string; tableLabel?: string };
}
/**
 * A many-to-one link (`orders.customer` → customers), as `_dbSchema`'s
 * singleJoins names it: `field` is the table filter's field for filtering
 * through the link (`{ customer: { region: { _eq: "West" } } }`).
 */
export interface PaneLink { field: string; table: string }
export interface PaneTable { schema: string; dbName: string; graphQlName: string; label: string; columns: PaneColumn[]; foreignLabels: Record<string, PaneForeignLabel>; /** Its many-to-one links, for filtering through them. */ links?: PaneLink[]; /** The server's `max-query-rows`: the most rows one request returns. */ maxQueryRows?: number }

export function toPaneTables(wire: readonly WireTable[], maxQueryRows?: number | null): PaneTable[] {
  const byName = new Map(wire.map((table) => [table.graphQlName, table]));
  // One table name in two schemas (dbo.orders, sales.orders) humanizes to the
  // same "Orders": every pane's table picker then offered two identical
  // options. A shared label carries its schema: "Orders (sales)".
  const labels = tableLabels(wire.map((table) => ({ name: table.dbName ?? table.graphQlName, schema: table.schema, title: tableTitle(table) })));
  const labelByTable = new Map(wire.map((table, index) => [table, labels[index]]));
  const labelOf = (table: WireTable) => labelByTable.get(table) ?? humanizeTableName(table.dbName ?? table.graphQlName);
  return wire.map((table) => {
    const foreignLabels: Record<string, PaneForeignLabel> = {};
    for (const join of table.singleJoins ?? []) {
      if (join.sourceColumnNames.length !== 1) continue; // composite: no single label column to show
      const target = byName.get(join.destinationTable);
      if (!target) continue;
      const hasColumn = (name: string | null | undefined) => !!name && target.columns.some((item) => item.graphQlName === name);
      const [source] = join.sourceColumnNames; // the one column of a single-column FK (checked above)
      const column = table.columns.find((item) => item.graphQlName === source || item.dbName === source);
      const [keyColumn] = join.destinationColumnNames ?? []; // the paired target column of that one-column FK
      const ownLabel = target.labelColumn && !(target.primaryKeys ?? []).includes(target.labelColumn) && hasColumn(target.labelColumn) ? target.labelColumn : undefined;
      // A target labelled by its key prints the key, as the grid does, but is
      // still linked: a key no row has then reads marked (T-07), not bare.
      const linkedKey = keyColumn && hasColumn(keyColumn) ? keyColumn : undefined;
      const labelColumn = ownLabel ?? linkedKey;
      if (!labelColumn) continue;
      const lookup = linkedKey ? { table: target.graphQlName, keyColumn: linkedKey, tableLabel: labelOf(target) } : undefined;
      if (column && !foreignLabels[column.graphQlName]) foreignLabels[column.graphQlName] = { field: join.fieldName, labelColumn, ...(column.paramType ? { keyType: column.paramType } : {}), ...(lookup ? { lookup } : {}) };
    }
    return {
      ...(maxQueryRows ? { maxQueryRows } : {}),
      schema: table.schema ?? '',
      dbName: table.dbName ?? table.graphQlName,
      graphQlName: table.graphQlName,
      label: labelOf(table),
      columns: table.columns.map((column) => {
        const dbName = column.dbName ?? column.graphQlName;
        return { dbName, graphQlName: column.graphQlName, ...(column.paramType ? { paramType: column.paramType } : {}), label: columnLabel({ dbName, metadata: column.metadata }), dbType: column.dbType, scale: column.scale, isPrimaryKey: column.isPrimaryKey === true, isUnique: column.isUnique === true, supportsDateGrain: column.supportsDateGrain === true };
      }),
      foreignLabels,
      links: (table.singleJoins ?? []).filter((join) => byName.has(join.destinationTable) && GRAPHQL_NAME.test(join.fieldName)).map((join) => ({ field: join.fieldName, table: join.destinationTable })),
    };
  });
}

/** A column's label in `table`, or the humanized name when the table does not know it. */
export function paneColumnLabel(table: Pick<PaneTable, 'columns'> | undefined, column: string): string {
  return table?.columns.find((item) => item.graphQlName === column)?.label ?? columnLabel({ dbName: column });
}

/** The GraphQL scalars the server's `_sum`/`_avg`/`_min`/`_max` take (AggregateSurface.IsNumeric). */
const NUMERIC_SCALARS = new Set(['Int', 'Short', 'Byte', 'BigInt', 'Decimal', 'Float']);

/**
 * Whether a column can be summed or averaged: its filter scalar is one the
 * server's aggregates count as numeric. A chart offered Sum of a text column
 * and showed the server's "Cannot query field 'status' on type
 * '…_aggregateFields'" (H-43). Unknown type: not numeric.
 */
export function isNumericColumn(column: Pick<PaneColumn, 'paramType'> | undefined): boolean {
  return NUMERIC_SCALARS.has((column?.paramType ?? '').replace('!', '').trim());
}

const BINARY_TYPE = /binary|blob|bytea|image/i;
/** Whether a column holds bytes (varbinary, image, blob, bytea): read as base64 text, which nobody reads. */
export function isBinaryColumn(column: Pick<PaneColumn, 'dbType'> | undefined): boolean {
  return BINARY_TYPE.test(column?.dbType ?? '');
}

/**
 * A binary cell as text: its size, `(binary, 2,048 bytes)`, never the base64
 * the server sends it as (a report printed 140 KB of it for one PNG, H-49).
 * NULL is empty, as any NULL cell is.
 */
export function binaryCellText(value: unknown): string {
  if (value === null || value === undefined) return '';
  if (typeof value !== 'string') return '(binary)';
  const base64 = value.replace(/\s/g, '');
  const padding = base64.endsWith('==') ? 2 : base64.endsWith('=') ? 1 : 0;
  const bytes = Math.max(0, Math.floor((base64.length * 3) / 4) - padding);
  return `(binary, ${bytes.toLocaleString('en-US')} byte${bytes === 1 ? '' : 's'})`;
}

/** A column map for labelling (GraphQL name to label), for data that outlives the table it came from. */
export function columnLabelsOf(table: Pick<PaneTable, 'columns'> | undefined): Record<string, string> {
  return Object.fromEntries((table?.columns ?? []).map((column) => [column.graphQlName, column.label]));
}

const GRAPHQL_NAME = /^[_A-Za-z][_0-9A-Za-z]*$/;
type ForeignLabels = Readonly<Record<string, PaneForeignLabel>>;

/**
 * The linked-row label selections (`field { labelColumn }`) for the shown
 * columns that are foreign keys with a label: one per link, schema-derived
 * names only, re-checked before they enter query text.
 */
export function foreignLinkSelections(columns: readonly string[], foreign: ForeignLabels | undefined): PaneForeignLabel[] {
  const seen = new Set<string>();
  return columns.flatMap((column) => {
    const link = foreign?.[column];
    if (!link || seen.has(link.field) || !GRAPHQL_NAME.test(link.field) || !GRAPHQL_NAME.test(link.labelColumn)) return [];
    seen.add(link.field);
    return [link];
  });
}

/** The GraphQL selection text for {@link foreignLinkSelections}' links. */
export function foreignLinkFields(links: readonly PaneForeignLabel[]): string[] {
  return links.map((link) => `${link.field} { ${link.labelColumn} }`);
}

/**
 * What a pane cell prints for a row read with its link selections: a foreign
 * key's linked-row label when the row carries one, else the value through the
 * shared cell formatter (a missing linked row keeps its key, never blank).
 */
export function paneCellText(row: Record<string, unknown>, column: string, foreign?: ForeignLabels): string {
  return formatCellForDisplay(paneCellValue(row, column, foreign));
}

/**
 * {@link paneCellText}'s value before formatting, for an export: the linked
 * row's label, else the cell's own value. A key whose link came back empty
 * names no row (an orphan, T-07): it reads as the key marked as matching
 * nothing (edit-db's unmatchedKeyText), never as a bare key.
 */
export function paneCellValue(row: Record<string, unknown>, column: string, foreign?: ForeignLabels): unknown {
  const link = foreign?.[column];
  const linkedRow = link ? row[link.field] as Record<string, unknown> | null | undefined : undefined;
  const value = row[column];
  if (link && linkedRow === null && value !== null && value !== undefined && value !== '') {
    return unmatchedKeyText(value, link.lookup?.tableLabel ?? humanizeTableName(link.lookup?.table ?? link.field), link.keyType);
  }
  const linked = link ? linkedRow?.[link.labelColumn] : undefined;
  return linked === null || linked === undefined || linked === '' ? value : linked;
}

/** {@link ForeignLabelMap}s per column GraphQL name. */
export type ForeignLabelMaps = Readonly<Record<string, ForeignLabelMap>>;

/**
 * The labels of the rows `link` points at for `keys`: edit-db's
 * fetchForeignLabels (the grouped grid's lookup), over the pane schema's link.
 * For surfaces that hold only the key: pivot row keys and column headers,
 * chart categories and sankey nodes. Two keys with one label each get their
 * key appended; a key without a label is left out (the caller shows the key).
 */
export async function fetchForeignLabels(fetcher: GraphQLFetcher, link: PaneForeignLabel, keys: readonly unknown[], signal?: AbortSignal): Promise<Map<string, string>> {
  const lookup = link.lookup;
  if (!lookup || !GRAPHQL_NAME.test(lookup.table)) return new Map();
  return fetchEditorForeignLabels(fetcher, { field: lookup.table, filterType: tableFilterTypeName(lookup.table), keyColumn: lookup.keyColumn, labelColumn: link.labelColumn, tableLabel: lookup.tableLabel, keyType: link.keyType }, keys, signal);
}

/**
 * {@link fetchForeignLabels} for each of `columns` of `table` that is a
 * foreign key with a label, over the keys `values` gives for it. A lookup that
 * fails (the linked table hidden from this user, the server down) leaves that
 * column's keys showing: labels are presentation, never a reason to fail the
 * surface. An abort still rejects.
 */
export async function resolveForeignLabels(fetcher: GraphQLFetcher, table: Pick<PaneTable, 'foreignLabels'> | undefined, columns: readonly string[], values: (column: string) => readonly unknown[], signal?: AbortSignal): Promise<ForeignLabelMaps> {
  const maps: Record<string, ForeignLabelMap> = {};
  await Promise.all([...new Set(columns)].map(async (column) => {
    const link = table?.foreignLabels[column];
    if (!link?.lookup) return;
    try { maps[column] = await fetchForeignLabels(fetcher, link, values(column), signal); }
    catch (reason) { if (signal?.aborted) throw reason; }
  }));
  return maps;
}

/** The label `maps` holds for `value` in `column`, or undefined (show the value). */
export function foreignLabelOf(maps: ForeignLabelMaps | undefined, column: string, value: unknown): string | undefined {
  return value === null || value === undefined ? undefined : maps?.[column]?.get(String(value));
}

/** The tooltip that keeps a labelled key reachable: `#7`. Undefined for an unlabelled value. */
export function foreignKeyTitle(maps: ForeignLabelMaps | undefined, column: string, value: unknown): string | undefined {
  return foreignLabelOf(maps, column, value) === undefined ? undefined : `#${String(value)}`;
}
