import { describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import type { ReactNode } from 'react';
import { getTableColumns } from './useDataTable';
import { PathProvider } from '../lib/router';
import type { Column, SchemaContextValue, Table } from '../types/schema';

// The preview reads through the editor's fetcher; only where the click goes matters here.
vi.mock('../components/fk-cell-popover', () => ({ FkCellPopover: ({ children }: { children: ReactNode }) => <>{children}<span data-testid="fk-preview">preview</span></> }));

const col = (name: string, over: Partial<Column> = {}) => ({
    name, dbName: name, graphQlName: name, label: name, paramType: 'Int', dbType: 'int',
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {}, ...over,
}) as Column;
const tbl = (name: string, columns: Column[], over: Partial<Table> = {}) => ({
    name, dbName: name, graphQlName: name, label: name, labelColumn: 'title', primaryKeys: ['id'],
    columns, singleJoins: [], multiJoins: [], metadata: {}, ...over,
}) as unknown as Table;

const users = tbl('users', [col('id'), col('title', { paramType: 'String' })]);
const comments = tbl('comments', [col('id'), col('title', { paramType: 'String' })]);
const posts = tbl('posts', [
    col('id'),
    col('author', {}),
    col('notes', { paramType: 'String', dbType: 'nvarchar(max)' }),
    col('guid', { paramType: 'String', dbType: 'varchar', metadata: { 'display-format': 'image' } }),
], {
    singleJoins: [{ name: 'users', sourceColumnNames: ['author'], destinationTable: 'users', destinationColumnNames: ['id'] }],
    multiJoins: [{ name: 'comments', sourceColumnNames: ['id'], destinationTable: 'comments', destinationColumnNames: ['post'] }],
});
const schema = {
    findTable: (name: string) => [users, comments, posts].find((t) => t.name === name),
} as unknown as SchemaContextValue;

const row = { id: 1, author: 7, users: { id: 7, label: 'Ada' }, guid: 'https://ridge.example/a.jpg', notes: '{"a": 1}', comments: { total: 2, data: [{ title: 'first' }] } };

function renderCell(columnId: string) {
    const onRowClick = vi.fn();
    const column = getTableColumns(posts, schema, vi.fn(), vi.fn()).find((c) => c.id === columnId)!;
    const Cell = column.cell as (context: unknown) => ReactNode;
    render(
        <PathProvider path="/">
            <div onClick={onRowClick}>{Cell({ row: { original: row, index: 0 } })}</div>
        </PathProvider>,
    );
    return onRowClick;
}

// The grid row selects on click and opens or closes the child panel, so a
// control inside a cell keeps its click to itself. A browser turns Enter and
// Space on a button or link into the same click event.
describe('a control in a grid cell', () => {
    it('opens a picture without selecting the row', () => {
        const onRowClick = renderCell('guid');
        fireEvent.click(screen.getByRole('button', { name: /^Show picture/ }));
        expect(onRowClick).not.toHaveBeenCalled();
    });

    it('follows a foreign-key link, and clicks in its preview, without selecting the row', () => {
        const onRowClick = renderCell('author');
        fireEvent.click(screen.getByRole('link', { name: 'Ada' }));
        fireEvent.click(screen.getByTestId('fk-preview'));
        expect(onRowClick).not.toHaveBeenCalled();
    });

    it('keeps a click in a content preview to itself', async () => {
        const onRowClick = renderCell('notes');
        const trigger = screen.getByRole('button', { name: /"a"/ });
        trigger.focus();
        fireEvent.focus(trigger);
        fireEvent.click(await screen.findByText('JSON'));
        expect(onRowClick).not.toHaveBeenCalled();
    });

    it('follows a child count without selecting the row', () => {
        const onRowClick = renderCell('join_comments');
        fireEvent.click(screen.getByRole('link', { name: '2' }));
        expect(onRowClick).not.toHaveBeenCalled();
    });
});
