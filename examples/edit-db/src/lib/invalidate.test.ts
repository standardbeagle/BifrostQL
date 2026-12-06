import { describe, it, expect } from 'vitest';
import { QueryClient, type QueryKey } from '@tanstack/react-query';
import { invalidateAfterTableWrite } from './invalidate';
import { editorQueryKey, type EditorQueryFamily } from './query-keys';
import { GET_DB_SCHEMA } from '../common/schema-queries';

const SCOPE = 'edit-db';

function seed(client: QueryClient, keys: readonly QueryKey[]) {
    for (const key of keys) client.setQueryData(key, {});
}

function isInvalidated(client: QueryClient, key: QueryKey): boolean {
    return client.getQueryState(key)?.isInvalidated ?? false;
}

// Every family the editor caches rows under. The last seven were missed by the
// old per-family list (a write left them stale).
const ROW_FAMILIES: EditorQueryFamily[] = [
    'tableData',
    'editRecord',
    'tableRowCounts',
    'm2mRows',
    'fkPreview',
    'tableRef',
    'tableRefValue',
    'compositeTableRef',
    'm2mTargets',
    'formSubform',
    'tableGrouping',
    'groupMembers',
    'contentPanelValue',
    'compositeTableRefValue',
    'fkLookup',
    'fkTupleLookup',
    'formRunner',
];

describe('invalidateAfterTableWrite', () => {
    it('invalidates every row family in the scope, whichever table its query reads', () => {
        const client = new QueryClient();
        const keys = ROW_FAMILIES.map((family) =>
            editorQueryKey(SCOPE, family, `query { orders { data { id } } }`, { family }),
        );
        seed(client, keys);

        invalidateAfterTableWrite(client, SCOPE, 'users');

        for (const key of keys) expect(isInvalidated(client, key), JSON.stringify(key)).toBe(true);
    });

    it("refetches a grid of A that shows B's label through an aliased FK field after a write to B", () => {
        // The grid selects `billing_address { id: id label: street }`: the text never
        // names `addresses`, so a word match on the table name would miss it.
        const client = new QueryClient();
        const grid = editorQueryKey(
            SCOPE,
            'tableData',
            'query Q($limit: Int) { customers(limit: $limit) { data { id billing_address { id: id label: street } } } }',
            { limit: 50 },
        );
        seed(client, [grid]);

        invalidateAfterTableWrite(client, SCOPE, 'addresses');

        expect(isInvalidated(client, grid)).toBe(true);
    });

    it('keeps the schema read and other scopes', () => {
        const client = new QueryClient();
        const schema = editorQueryKey(SCOPE, 'dbSchema', GET_DB_SCHEMA);
        const otherScope = editorQueryKey('/other', 'tableData', '{ users { data { id } } }');
        const rows = editorQueryKey(SCOPE, 'tableData', '{ users { data { id } } }');
        seed(client, [schema, otherScope, rows]);

        invalidateAfterTableWrite(client, SCOPE, 'users');

        expect(isInvalidated(client, rows)).toBe(true);
        expect(isInvalidated(client, schema)).toBe(false);
        expect(isInvalidated(client, otherScope)).toBe(false);
    });

    it('leaves keys outside the bifrost key space untouched', () => {
        const client = new QueryClient();
        seed(client, [['tableData', 'users', 'q', {}], ['somethingElse', 'users']]);

        invalidateAfterTableWrite(client, SCOPE, 'users');

        expect(isInvalidated(client, ['tableData', 'users', 'q', {}])).toBe(false);
        expect(isInvalidated(client, ['somethingElse', 'users'])).toBe(false);
    });
});
