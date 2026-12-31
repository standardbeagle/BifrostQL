import { describe, it, expect } from 'vitest';
import type { Table } from '../types/schema';
import { filterAllowedTables, hideUnlistedChildren } from './useSchema';

const table = (graphQlName: string, dbName = graphQlName): Table =>
    ({ graphQlName, dbName, name: graphQlName } as Table);

describe('filterAllowedTables', () => {
    const all = [table('workshops', 'workshop'), table('coaches', 'coach'), table('firewallRules', 'firewall_rules')];

    it('keeps only the allow-listed tables', () => {
        expect(filterAllowedTables(all, ['workshops', 'coaches']).map((t) => t.graphQlName))
            .toEqual(['workshops', 'coaches']);
    });

    it('matches the db name as well as the GraphQL name, ignoring case', () => {
        expect(filterAllowedTables(all, ['WORKSHOP']).map((t) => t.graphQlName)).toEqual(['workshops']);
    });

    it('keeps everything when no list is given', () => {
        expect(filterAllowedTables(all, undefined)).toBe(all);
        expect(filterAllowedTables(all, [])).toBe(all);
    });
});

describe('hideUnlistedChildren', () => {
    const bridge = (junctionTable: string, targetTable: string) => ({ junctionTable, targetTable });
    const link = (destinationTable: string) => ({ destinationTable });

    it('keeps a bridge only when both its tables are listed, and every parent link', () => {
        const students = {
            ...table('students'),
            singleJoins: [link('schools')],
            multiJoins: [link('enrollments'), link('notes')],
            manyToManyJoins: [bridge('enrollments', 'courses'), bridge('memberships', 'clubs'), bridge('notes', 'authors')],
        } as unknown as Table;
        const shown = [students, table('enrollments'), table('courses'), table('clubs'), table('notes')]
            .map((t) => ({ ...t, multiJoins: t.multiJoins ?? [], singleJoins: t.singleJoins ?? [] }));

        const [cut] = hideUnlistedChildren(shown);

        expect(cut.multiJoins.map((j) => j.destinationTable)).toEqual(['enrollments', 'notes']);
        expect(cut.manyToManyJoins?.map((m) => m.targetTable)).toEqual(['courses']);
        expect(cut.singleJoins.map((j) => j.destinationTable)).toEqual(['schools']);
        expect(cut.dependentJoins).toBe(students.multiJoins);
    });
});
