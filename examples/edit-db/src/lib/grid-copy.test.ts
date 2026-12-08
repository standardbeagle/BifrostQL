import { describe, it, expect } from 'vitest';
import { rowCopyColumns, rowCopyText } from './grid-copy';
import type { Column, Table } from '../types/schema';

const col = (name: string, paramType: string, dbType: string, extra: Partial<Column> = {}): Column => ({
    dbName: name, graphQlName: name, name, label: name.replace(/_/g, ' '), paramType, dbType,
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, ...extra,
});

// A composite key with a BigInt half, a boolean, text and a blob.
const table: Table = {
    dbName: 'order_lines', graphQlName: 'order_lines', name: 'order_lines', label: 'Order Lines', labelColumn: 'note',
    schema: 'sales', primaryKeys: ['order_id', 'line_no'], isEditable: true, metadata: {},
    columns: [
        col('order_id', 'BigInt!', 'bigint', { isPrimaryKey: true }),
        col('line_no', 'Int!', 'int', { isPrimaryKey: true }),
        col('shipped', 'Boolean', 'bit'),
        col('note', 'String', 'nvarchar'),
        col('scan', 'String', 'varbinary(max)'),
    ],
    multiJoins: [], singleJoins: [],
};
const row = {
    order_id: '9007199254740993', line_no: 2, shipped: false, note: "Tom's", scan: 'AAEC',
    // An FK label block a grid row carries: not a column, never copied.
    order: { id: '9007199254740993', label: 'Order 1' },
};

describe('rowCopyColumns', () => {
    it('keeps table columns present in the row, leaves out binary columns and link blocks', () => {
        expect(rowCopyColumns(table, row).map((c) => c.name)).toEqual(['order_id', 'line_no', 'shipped', 'note']);
    });
});

describe('rowCopyText', () => {
    it('copies TSV with labels, every key column included', () => {
        expect(rowCopyText(table, row, 'tsv')).toBe("order id\tline no\tshipped\tnote\n9007199254740993\t2\tfalse\tTom's");
    });

    it('copies JSON with the BigInt key as an exact string and no binary', () => {
        expect(JSON.parse(rowCopyText(table, row, 'json'))).toEqual({
            order_id: '9007199254740993', line_no: 2, shipped: false, note: "Tom's",
        });
    });

    it('copies an INSERT quoted for the connected engine', () => {
        expect(rowCopyText(table, row, 'insert', 'sqlserver')).toBe(
            "INSERT INTO [sales].[order_lines] ([order_id], [line_no], [shipped], [note]) VALUES (9007199254740993, 2, 0, N'Tom''s');",
        );
        expect(rowCopyText(table, row, 'insert', 'postgres')).toBe(
            'INSERT INTO "sales"."order_lines" ("order_id", "line_no", "shipped", "note") VALUES (9007199254740993, 2, FALSE, \'Tom\'\'s\');',
        );
        expect(rowCopyText(table, row, 'insert', 'mysql')).toBe(
            "INSERT INTO `sales`.`order_lines` (`order_id`, `line_no`, `shipped`, `note`) VALUES (9007199254740993, 2, 0, 'Tom''s');",
        );
    });
});
