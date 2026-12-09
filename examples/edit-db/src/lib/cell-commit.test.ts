import { describe, expect, it } from 'vitest';
import { isInlineEditableColumn, isUnchangedCellValue } from './cell-commit';
import { isSortableColumn } from './grid-sort';
import { isDeferredGridColumn } from './content-detect';
import type { Column } from '../types/schema';

describe('isUnchangedCellValue', () => {
    it('treats the blank the editor seeded for a NULL cell as unchanged', () => {
        expect(isUnchangedCellValue(null, '')).toBe(true);
        expect(isUnchangedCellValue(undefined, '')).toBe(true);
        expect(isUnchangedCellValue(null, null)).toBe(true);
    });

    it('still stages a real value typed into a NULL cell', () => {
        expect(isUnchangedCellValue(null, 'x')).toBe(false);
        expect(isUnchangedCellValue(null, 0)).toBe(false);
    });

    it('stages clearing a cell that held a value, and compares values as text', () => {
        expect(isUnchangedCellValue('abc', '')).toBe(false);
        expect(isUnchangedCellValue('abc', null)).toBe(false);
        expect(isUnchangedCellValue(5, '5')).toBe(true);
        expect(isUnchangedCellValue('', '')).toBe(true);
    });
});

// SQL Server nvarchar(max) as _dbSchema sends it: dbType names the MAX, isLargeValue
// stays false. Many schemas declare ordinary short text that way; its grid column
// sorts and edits in place, as before varbinary(max) became a large value (T-06).
describe('a SQL Server text MAX column stays an ordinary grid column', () => {
    const column = (dbType: string, isLargeValue: boolean): Column => ({
        name: 'notes', dbName: 'notes', graphQlName: 'notes', label: 'Notes', paramType: 'String', dbType,
        isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, isLargeValue,
    });

    it.each(['nvarchar(max)', 'varchar(max)'])('%s is sortable, inline-editable and read with the page', (dbType) => {
        const notes = column(dbType, false);
        expect(isSortableColumn(notes)).toBe(true);
        expect(isInlineEditableColumn(notes)).toBe(true);
        expect(isDeferredGridColumn(notes)).toBe(false);
    });

    it('control: varbinary(max), a large value, is neither sorted nor edited in the cell', () => {
        const content = column('varbinary(max)', true);
        expect(isSortableColumn(content)).toBe(false);
        expect(isInlineEditableColumn(content)).toBe(false);
        expect(isDeferredGridColumn(content)).toBe(true);
    });
});
