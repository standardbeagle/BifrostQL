import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor, within } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { DB_SCHEMA_QUERY } from '@bifrostql/react';
import { Editor } from './editor';
import type { GraphQLFetcher } from './common/fetcher';

/**
 * A grid kept showing rows another client had changed until the page was
 * reloaded: nothing pushes such changes, the editor caches rows for minutes,
 * and the grid had no way to re-read them. The Refresh control re-reads the
 * rows in place. The first assertion is the control that the change really is
 * invisible without it (a later mount or a refetch-on-focus would also pass the
 * last assertion otherwise).
 */
const schema = {
    _maxQueryRows: 5000,
    _dbSchema: [{
        schema: 'dbo', dbName: 'tblWarehouse', graphQlName: 'tblWarehouse', labelColumn: 'WhseName',
        primaryKeys: ['WhseCode'], isEditable: true, allowedActions: ['read', 'create', 'update', 'delete'], metadata: [],
        columns: [
            {
                dbName: 'WhseCode', graphQlName: 'WhseCode', paramType: 'String!', dbType: 'char',
                isPrimaryKey: true, isIdentity: false, isNullable: false, isReadOnly: false, isLargeValue: false,
                readable: true, writable: true, required: true, inputType: null, metadata: [],
            },
            {
                dbName: 'WhseName', graphQlName: 'WhseName', paramType: 'String!', dbType: 'nvarchar',
                isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, isLargeValue: false,
                readable: true, writable: true, required: true, inputType: null, metadata: [],
            },
        ],
        singleJoins: [], multiJoins: [], manyToManyJoins: [], indexes: [],
    }],
};

// jsdom has no ResizeObserver; the grid's fit-to-height sizing only needs one to exist.
class NoopResizeObserver {
    observe() {}
    unobserve() {}
    disconnect() {}
}

/** Resolves once `reads` has not grown for 300 ms. */
async function settle(reads: unknown[]): Promise<void> {
    let seen = -1;
    while (seen !== reads.length) {
        seen = reads.length;
        await new Promise((resolve) => setTimeout(resolve, 300));
    }
}

describe('grid Refresh control', () => {
    beforeEach(() => vi.stubGlobal('ResizeObserver', NoopResizeObserver));
    afterEach(() => vi.unstubAllGlobals());

    it('shows a change made by another client after Refresh, and not before', async () => {
        // The database, as another client leaves it.
        let whseName = 'Cleveland Main';
        const tableReads: string[] = [];
        const query = vi.fn(async (text: string) => {
            if (text === DB_SCHEMA_QUERY) return schema;
            if (text.includes('tblWarehouse')) {
                tableReads.push(text);
                return { tblWarehouse: { data: [{ WhseCode: 'CLE', WhseName: whseName }], total: 1 } };
            }
            return {};
        });

        render(<Editor fetcher={{ query } as unknown as GraphQLFetcher} uiPath="/tblWarehouse" />);
        const grid = await screen.findByRole('table');
        await within(grid).findByText('Cleveland Main');
        // The grid re-reads once it has measured its fit-to-height page size;
        // let the mount's reads settle before the other client writes.
        await settle(tableReads);
        const readsBefore = tableReads.length;

        whseName = 'Cleveland External';
        // Without Refresh the grid keeps the cached row and reads nothing.
        await settle(tableReads);
        expect(tableReads.length).toBe(readsBefore);
        expect(within(grid).queryByText('Cleveland External')).toBeNull();

        fireEvent.click(screen.getByRole('button', { name: 'Refresh rows' }));

        await waitFor(() => expect(within(screen.getByRole('table')).getByText('Cleveland External')).toBeInTheDocument());
        expect(tableReads.length).toBeGreaterThan(readsBefore);
    });
});
