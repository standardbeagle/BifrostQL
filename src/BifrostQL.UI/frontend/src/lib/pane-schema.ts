import { columnLabel, humanizeTableName } from '@bifrostql/react';

/**
 * The schema the secondary panes (reports, charts, pivot) read, with the
 * labels a reader sees. Each pane used to ask `_dbSchema` for bare GraphQL
 * names and print them: report headers said `customer_id` and `ordered_at`
 * where the grid says "Customer Id" and "Ordered At", and a foreign key showed
 * the id where the grid shows the linked row's label (R2-12). Labels come from
 * `@bifrostql/react`'s columnLabel (a column's `label` metadata, else its
 * humanized name), the same function edit-db's grid headers use.
 */
export const PANE_SCHEMA_QUERY = 'query PaneSchema { _dbSchema { schema dbName graphQlName labelColumn primaryKeys columns { dbName graphQlName dbType scale isPrimaryKey isUnique metadata { key value } } singleJoins { fieldName sourceColumnNames destinationTable } } }';

interface WireColumn { dbName?: string; graphQlName: string; dbType?: string | null; scale?: number | null; isPrimaryKey?: boolean | null; isUnique?: boolean | null; metadata?: ReadonlyArray<{ key: string; value: string }> | null }
interface WireJoin { fieldName: string; sourceColumnNames: string[]; destinationTable: string }
interface WireTable { schema?: string; dbName?: string; graphQlName: string; labelColumn?: string | null; primaryKeys?: string[] | null; columns: WireColumn[]; singleJoins?: WireJoin[] | null }

export interface PaneColumn { dbName: string; graphQlName: string; label: string; dbType?: string | null; scale?: number | null; isPrimaryKey?: boolean; isUnique?: boolean }
/**
 * How a foreign-key column shows its linked row: select `field { labelColumn }`
 * and print that. Only for a single-column key whose target has a label of its
 * own; a composite key or a target labelled by its key keeps the raw value.
 */
export interface PaneForeignLabel { field: string; labelColumn: string }
export interface PaneTable { schema: string; dbName: string; graphQlName: string; label: string; columns: PaneColumn[]; foreignLabels: Record<string, PaneForeignLabel> }

export function toPaneTables(wire: readonly WireTable[]): PaneTable[] {
  const byName = new Map(wire.map((table) => [table.graphQlName, table]));
  // One table name in two schemas (dbo.orders, sales.orders) humanizes to the
  // same "Orders": every pane's table picker then offered two identical
  // options. A shared label carries its schema: "Orders (sales)".
  const baseLabel = (table: WireTable) => humanizeTableName(table.dbName ?? table.graphQlName);
  const uses = new Map<string, number>();
  for (const table of wire) uses.set(baseLabel(table), (uses.get(baseLabel(table)) ?? 0) + 1);
  const labelOf = (table: WireTable) => {
    const label = baseLabel(table);
    return (uses.get(label) ?? 0) > 1 && table.schema ? `${label} (${table.schema})` : label;
  };
  return wire.map((table) => {
    const foreignLabels: Record<string, PaneForeignLabel> = {};
    for (const join of table.singleJoins ?? []) {
      if (join.sourceColumnNames.length !== 1) continue; // composite: no single label column to show
      const target = byName.get(join.destinationTable);
      const labelColumn = target?.labelColumn;
      if (!target || !labelColumn || (target.primaryKeys ?? []).includes(labelColumn)) continue;
      if (!target.columns.some((column) => column.graphQlName === labelColumn)) continue;
      const [source] = join.sourceColumnNames; // the one column of a single-column FK (checked above)
      const column = table.columns.find((item) => item.graphQlName === source || item.dbName === source);
      if (column && !foreignLabels[column.graphQlName]) foreignLabels[column.graphQlName] = { field: join.fieldName, labelColumn };
    }
    return {
      schema: table.schema ?? '',
      dbName: table.dbName ?? table.graphQlName,
      graphQlName: table.graphQlName,
      label: labelOf(table),
      columns: table.columns.map((column) => {
        const dbName = column.dbName ?? column.graphQlName;
        return { dbName, graphQlName: column.graphQlName, label: columnLabel({ dbName, metadata: column.metadata }), dbType: column.dbType, scale: column.scale, isPrimaryKey: column.isPrimaryKey === true, isUnique: column.isUnique === true };
      }),
      foreignLabels,
    };
  });
}

/** A column's label in `table`, or the humanized name when the table does not know it. */
export function paneColumnLabel(table: Pick<PaneTable, 'columns'> | undefined, column: string): string {
  return table?.columns.find((item) => item.graphQlName === column)?.label ?? columnLabel({ dbName: column });
}
