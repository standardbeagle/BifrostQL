import { describe, expect, it, vi } from 'vitest';
import { render } from '@testing-library/react';
import { isNoLinkKey, unmatchedKeyText } from './row-label';
import { fetchForeignLabels, gridForeignLabelLookup } from './foreign-labels';
import { storedRefText } from '../hooks/useTableRef';
import { UnmatchedKey } from '../components/empty-value';
import type { GraphQLFetcher } from '../common/fetcher';
import type { Table } from '../types/schema';

// A numeric 0 often stands for "no link"; the text '0' in a varchar column is a
// real key that names no row.
describe('a key of 0', () => {
    it.each(['Int', 'Int!', 'Short', 'Byte', 'Decimal', 'Float'])('is no link in a %s column', (type) => {
        expect(isNoLinkKey(0, type)).toBe(true);
    });

    it('is no link in a BigInt column, whose values arrive as text', () => {
        expect(isNoLinkKey('0', 'BigInt')).toBe(true);
    });

    it('is an orphan in a text column', () => {
        expect(isNoLinkKey('0', 'String')).toBe(false);
        expect(isNoLinkKey('0', undefined)).toBe(false);
        expect(unmatchedKeyText('0', 'Codes', 'String')).toBe('0 (no matching Codes row)');
        expect(storedRefText('0', { value: null, unmatched: true }, 'Codes', 'String')).toBe('0 (no matching Codes row)');
    });

    it('keeps its mark in a cell of a text column', () => {
        const { container } = render(<UnmatchedKey value="0" paramType="String" tableLabel="Codes">0</UnmatchedKey>);
        expect(container.querySelector('[data-unmatched-key]')).not.toBeNull();
        expect(container.querySelector('[data-no-link]')).toBeNull();
    });

    it('is looked up by the type of the column that holds it', async () => {
        const codes = { name: 'codes', graphQlName: 'codes', label: 'Codes', labelColumn: 'title', primaryKeys: ['code'], columns: [] } as unknown as Table;
        const holder = (paramType: string) => ({
            columns: [{ name: 'code', paramType }],
            singleJoins: [{ name: 'codes', sourceColumnNames: ['code'], destinationTable: 'codes', destinationColumnNames: ['code'] }],
        }) as unknown as Table;
        const fetcher = { query: vi.fn(async () => ({ codes: { data: [] } })) } as unknown as GraphQLFetcher;
        const labelOf = async (paramType: string) => {
            const lookup = gridForeignLabelLookup(holder(paramType), { findTable: () => codes }, 'code')!;
            return (await fetchForeignLabels(fetcher, lookup, ['0'])).get('0');
        };
        expect(await labelOf('String')).toBe('0 (no matching Codes row)');
        expect(await labelOf('BigInt')).toBe('0 (none)');
    });
});
