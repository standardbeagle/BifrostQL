import type { Column, RowData } from '@tanstack/react-table';
import type { DataTableFeatures } from '@/lib/table-features';
import { isNumericScalar, isTimestampScalar } from '@/lib/scalar-types';
import { columnDateKind } from '@/lib/format-value';
import type { Column as SchemaColumn } from '@/types/schema';
import { TextFilter } from './text-filter';
import { NumberFilter } from './number-filter';
import { DateFilter } from './date-filter';
import { BooleanFilter } from './boolean-filter';
import { FkFilter, FkTupleFilter } from './fk-filter';

/** The FK facts a grid column carries in its `meta` (see useDataTable's buildJoinColumn). */
export interface FkMeta {
    joinTable: string;
    joinLabelColumn: string;
    /**
     * The join's destination column for THIS column. Null when the pairing could
     * not be resolved (a composite-FK member whose positional partner is absent).
     * Null must disable the FK filter, never fall back to a guessed column — the
     * FK lookup projects `id: ${joinFkColumn}`, so a guess filters the wrong
     * column while looking entirely correct (see FkFilterProps.joinFkColumn).
     */
    joinFkColumn: string | null;
    isSelfReference: boolean;
    /**
     * Set on a composite FK's ANCHOR column only: every source/destination column
     * pair, so the header offers a tuple filter (pick one parent row, filter the
     * child on all FK columns). Member columns keep their type-based filter.
     */
    tuple: { sourceColumns: string[]; destinationColumns: string[] } | null;
}

export function getFkMeta<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): FkMeta | null {
    const meta = column.columnDef.meta as {
        joinTable?: string;
        joinLabelColumn?: string;
        joinFkColumn?: string;
        isSelfReference?: boolean;
        fkSourceColumns?: string[];
        fkDestinationColumns?: string[];
    } | undefined;
    if (meta?.joinTable) return {
        joinTable: meta.joinTable,
        joinLabelColumn: meta.joinLabelColumn ?? 'id',
        joinFkColumn: meta.joinFkColumn ?? null,
        isSelfReference: meta.isSelfReference === true,
        tuple: meta.fkSourceColumns && meta.fkDestinationColumns
            ? { sourceColumns: meta.fkSourceColumns, destinationColumns: meta.fkDestinationColumns }
            : null,
    };
    return null;
}

export type ColumnFilterKind = 'text' | 'number' | 'date' | 'boolean' | 'fk' | 'fk-tuple';

/**
 * Which filter editor a grid column gets, or null for none. Every scalar a type
 * mapper can produce must be claimed here, or its column shows NO filter at all —
 * the failure is silent, because the header still renders and the sort commands
 * still work. The scalar classification lives in lib/scalar-types.ts, shared with
 * the forms, the write path and quick search.
 *
 * An FK column with a resolved destination column gets the parent-row picker; a
 * composite FK's anchor gets the tuple picker. An FK without a resolved
 * destination falls back to its type-based filter: a working filter on the right
 * column beats an FK dropdown silently pointed at the wrong one.
 */
export function columnFilterKind<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): ColumnFilterKind | null {
    const fk = getFkMeta(column);
    if (fk?.joinFkColumn) return 'fk';
    if (fk?.tuple) return 'fk-tuple';
    const meta = column.columnDef.meta as { paramType?: string; column?: Pick<SchemaColumn, 'paramType' | 'dbType'> } | undefined;
    const paramType = (meta?.paramType ?? '').replace('!', '');
    // By type, before the scalar: a `date` column travels as String.
    if (meta?.column && columnDateKind(meta.column)) return 'date';
    if (paramType === 'String') return 'text';
    if (isNumericScalar(paramType)) return 'number';
    if (isTimestampScalar(paramType)) return 'date';
    if (paramType === 'Boolean') return 'boolean';
    return null;
}

/**
 * The filter editor for one grid column: the same control the column header's
 * Filter submenu shows and the filter chips open. Renders nothing for a column
 * with no filter.
 */
export function ColumnFilterEditor<TData extends RowData, TValue>({ column }: { column: Column<DataTableFeatures, TData, TValue> }) {
    const fk = getFkMeta(column);
    switch (columnFilterKind(column)) {
        case 'text': return <TextFilter column={column} />;
        case 'number': return <NumberFilter column={column} />;
        case 'date': return <DateFilter column={column} />;
        case 'boolean': return <BooleanFilter column={column} />;
        case 'fk': return <FkFilter column={column} joinTable={fk!.joinTable} joinLabelColumn={fk!.joinLabelColumn} joinFkColumn={fk!.joinFkColumn!} />;
        case 'fk-tuple': return <FkTupleFilter column={column} joinTable={fk!.joinTable} joinLabelColumn={fk!.joinLabelColumn} sourceColumns={fk!.tuple!.sourceColumns} destinationColumns={fk!.tuple!.destinationColumns} />;
        default: return null;
    }
}
