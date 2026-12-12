import { describe, it, expect } from 'vitest';
import {
    getFilterOperators,
    parseTableFilterString,
    getRowPkValue,
    getGraphQlType,
    buildColumnFilters,
    gridFilterInput,
    buildQueryRequest,
    collectFilterErrors,
    serializeColumnFilters,
    deserializeColumnFilters,
    getPkType,
    getPkTypes,
    buildPkEqVariables,
    buildQuery,
    exportableColumns,
    buildSingleRowQuery,
    resolveDrillDown,
    unwrapDrillDownPage,
    canFlatFilterDrill,
    pickIndexedSortColumn,
    dayBoundary,
    type ColumnFilterValue,
    FK_TUPLE_OPERATOR,
    fkTupleFilterObject,
} from './query-builder';
import { buildPkEqFilter, encodeRouteParts } from './row-id';
import type { Table, SchemaContextValue, Column, Join, TableIndex } from '../types/schema';

// ── Test Fixtures ──────────────────────────────────────────────

function makeColumn(overrides: Partial<Column> = {}): Column {
    return {
        dbName: 'col',
        graphQlName: 'col',
        name: 'col',
        label: 'Col',
        paramType: 'String',
        dbType: 'nvarchar',
        isPrimaryKey: false,
        isIdentity: false,
        isNullable: true,
        isReadOnly: false,
        metadata: {},
        ...overrides,
    };
}

function makeTable(overrides: Partial<Table> = {}): Table {
    return {
        dbName: 'dbo.test',
        graphQlName: 'test',
        name: 'test',
        label: 'Test',
        labelColumn: 'name',
        primaryKeys: ['id'],
        isEditable: true,
        metadata: {},
        columns: [
            makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true, isIdentity: true }),
            makeColumn({ name: 'name', paramType: 'String!' }),
        ],
        multiJoins: [],
        singleJoins: [],
        ...overrides,
    };
}

function makeSchema(tables: Table[]): SchemaContextValue {
    return {
        loading: false,
        error: null,
        data: tables,
        findTable: (name: string) => tables.find(t => t.name === name || t.graphQlName === name),
    };
}

// ── getFilterOperators ─────────────────────────────────────────

describe('getFilterOperators', () => {
    it('returns String operators for String type', () => {
        const ops = getFilterOperators('String');
        expect(ops).toContain('_contains');
        expect(ops).toContain('_starts_with');
        expect(ops).not.toContain('_gt');
    });

    it('returns Int operators for Int type', () => {
        const ops = getFilterOperators('Int');
        expect(ops).toContain('_gt');
        expect(ops).toContain('_between');
        expect(ops).not.toContain('_contains');
    });

    it('strips ! from non-null types', () => {
        expect(getFilterOperators('Int!')).toEqual(getFilterOperators('Int'));
        expect(getFilterOperators('String!')).toEqual(getFilterOperators('String'));
    });

    it('returns Boolean operators (only _eq and _null)', () => {
        const ops = getFilterOperators('Boolean');
        expect(ops).toEqual(['_eq', '_null']);
    });

    it('returns DateTime operators', () => {
        const ops = getFilterOperators('DateTime');
        expect(ops).toContain('_between');
        expect(ops).not.toContain('_contains');
    });

    it('falls back to String for unknown types', () => {
        expect(getFilterOperators('Unknown')).toEqual(getFilterOperators('String'));
        expect(getFilterOperators('')).toEqual(getFilterOperators('String'));
    });

    it('returns numeric operators (no _contains) for BigInt and Decimal', () => {
        // Regression: these used to fall through to the String set, which offered
        // _contains and coerced values under a String var declaration.
        for (const t of ['BigInt', 'BigInt!', 'Decimal', 'Decimal!']) {
            const ops = getFilterOperators(t);
            expect(ops).toContain('_gt');
            expect(ops).toContain('_between');
            expect(ops).not.toContain('_contains');
            expect(ops).toEqual(getFilterOperators('Int'));
        }
    });
});

// ── parseTableFilterString ───────────────────────────────────────────────

describe('parseTableFilterString', () => {
    // "no filter requested" and "the requested filter could not be built" must be
    // distinguishable: the first may run unfiltered, the second must not run at all.
    it('returns empty result with no error for empty string', () => {
        const result = parseTableFilterString('');
        expect(result).toEqual({ clause: null, error: null });
    });

    it('returns empty result with no error for null-like input', () => {
        const result = parseTableFilterString(undefined as unknown as string);
        expect(result).toEqual({ clause: null, error: null });
    });

    it('parses valid filter JSON', () => {
        const input = JSON.stringify(['name', '_eq', 'test', 'String']);
        const result = parseTableFilterString(input);
        expect(result.clause).toEqual({ name: { _eq: 'test' } });
        expect(result.error).toBeNull();
    });

    it('reports invalid JSON instead of silently dropping the predicate', () => {
        const result = parseTableFilterString('not json');
        expect(result.clause).toBeNull();
        expect(result.error).toMatch(/not valid JSON/);
    });

    it('reports a malformed tuple instead of silently dropping the predicate', () => {
        const result = parseTableFilterString(JSON.stringify([1]));
        expect(result.clause).toBeNull();
        expect(result.error).toMatch(/malformed/);
    });

    it('reports unsafe GraphQL identifiers instead of silently dropping the predicate', () => {
        const result = parseTableFilterString(JSON.stringify(['name) { injected', '_eq', 'test', 'String']));
        expect(result.clause).toBeNull();
        expect(result.error).toMatch(/not a valid column name/);
    });

    it('reports unsupported filter operators instead of silently dropping the predicate', () => {
        const result = parseTableFilterString(JSON.stringify(['name', '_contains_something', 'test', 'String']));
        expect(result.clause).toBeNull();
        expect(result.error).toMatch(/not supported/);
    });
});

// ── getRowPkValue ──────────────────────────────────────────────

describe('getRowPkValue', () => {
    const table = makeTable();

    it('returns the pk column value', () => {
        expect(getRowPkValue({ id: 42, name: 'test' }, table)).toBe('42');
    });

    it('returns string pk values', () => {
        expect(getRowPkValue({ id: 'abc-123', name: 'test' }, table)).toBe('abc-123');
    });

    it('uses the shared row-${index} placeholder when no primary key is defined', () => {
        // Consistent with rowIdOf so links built by either side round-trip (finding 13).
        const noPkTable = makeTable({ primaryKeys: [] });
        expect(getRowPkValue({ id: 99 }, noPkTable)).toBe('row-0');
        expect(getRowPkValue({ id: 99 }, noPkTable, 4)).toBe('row-4');
    });

    it('returns empty string when pk column is missing from row', () => {
        // getRowPkValue uses ?? which treats undefined as empty
        expect(getRowPkValue({ name: 'test' }, table)).toBe('');
    });

    it('handles null/undefined row values', () => {
        // null/undefined coalesce to "" via ??
        expect(getRowPkValue({ id: null }, table)).toBe('');
        expect(getRowPkValue({ id: undefined }, table)).toBe('');
    });

    it('handles zero as pk', () => {
        expect(getRowPkValue({ id: 0 }, table)).toBe('0');
    });
});

// ── getGraphQlType ─────────────────────────────────────────────

describe('getGraphQlType', () => {
    it('maps Int correctly', () => expect(getGraphQlType('Int')).toBe('Int'));
    it('maps Int! correctly', () => expect(getGraphQlType('Int!')).toBe('Int'));
    it('maps Float correctly', () => expect(getGraphQlType('Float')).toBe('Float'));
    it('maps Boolean correctly', () => expect(getGraphQlType('Boolean')).toBe('Boolean'));
    it('maps String to String', () => expect(getGraphQlType('String')).toBe('String'));
    it('maps unknown types to String', () => expect(getGraphQlType('Foo')).toBe('String'));
    // A variable declared as anything but the column's own scalar is rejected in a
    // FilterType<T>Input position — "Variable of type 'String' used in position
    // expecting type 'DateTime'" fails the WHOLE document, so the grid empties.
    // These four were the types with no entry at all, and so no header filter.
    it('maps every timestamp and small-integer scalar to itself', () => {
        expect(getGraphQlType('DateTime')).toBe('DateTime');
        expect(getGraphQlType('DateTime!')).toBe('DateTime');
        expect(getGraphQlType('DateTimeOffset')).toBe('DateTimeOffset');
        expect(getGraphQlType('Short')).toBe('Short');
        expect(getGraphQlType('Byte')).toBe('Byte');
    });
    it('maps BigInt and Decimal to their own scalar (not String)', () => {
        expect(getGraphQlType('BigInt')).toBe('BigInt');
        expect(getGraphQlType('BigInt!')).toBe('BigInt');
        expect(getGraphQlType('Decimal')).toBe('Decimal');
        expect(getGraphQlType('Decimal!')).toBe('Decimal');
    });
    it('strips ! from all types', () => {
        expect(getGraphQlType('Float!')).toBe('Float');
        expect(getGraphQlType('Boolean!')).toBe('Boolean');
    });
});

// ── dayBoundary ────────────────────────────────────────────────

describe('dayBoundary', () => {
    it('carries no offset for a DateTime column', () => {
        expect(dayBoundary('2024-02-01', 'start', 'DateTime')).toBe('2024-02-01T00:00:00.000');
        expect(dayBoundary('2024-02-01', 'end', 'DateTime')).toBe('2024-02-01T23:59:59.999');
    });

    // A DateTimeOffset bound without an offset is not a valid value for that
    // scalar, and the day the user picked is their LOCAL day — getTimezoneOffset
    // reports minutes BEHIND UTC, so +13:00 arrives as -780.
    it('stamps the local offset for a DateTimeOffset column', () => {
        expect(dayBoundary('2024-02-01', 'start', 'DateTimeOffset', -780)).toBe('2024-02-01T00:00:00.000+13:00');
        expect(dayBoundary('2024-02-01', 'end', 'DateTimeOffset', 330)).toBe('2024-02-01T23:59:59.999-05:30');
        expect(dayBoundary('2024-02-01', 'start', 'DateTimeOffset', 0)).toBe('2024-02-01T00:00:00.000+00:00');
    });

    it('stamps each edge with the offset in force at that edge on a DST-change day', () => {
        const savedTz = process.env.TZ;
        process.env.TZ = 'America/New_York';
        try {
            // Clocks spring forward at 02:00 on 2024-03-10: midnight is EST
            // (-05:00), the end of the day is EDT (-04:00).
            expect(dayBoundary('2024-03-10', 'start', 'DateTimeOffset')).toBe('2024-03-10T00:00:00.000-05:00');
            expect(dayBoundary('2024-03-10', 'end', 'DateTimeOffset')).toBe('2024-03-10T23:59:59.999-04:00');
        } finally {
            if (savedTz === undefined) delete process.env.TZ; else process.env.TZ = savedTz;
        }
    });
});

// ── buildColumnFilters / gridFilterInput ───────────────────────

describe('buildColumnFilters', () => {
    const table = makeTable({
        columns: [
            makeColumn({ name: 'name', paramType: 'String' }),
            makeColumn({ name: 'age', paramType: 'Int' }),
            makeColumn({ name: 'active', paramType: 'Boolean' }),
            makeColumn({ name: 'score', paramType: 'Float' }),
        ],
    });

    it('returns empty for no filters', () => {
        const result = buildColumnFilters([], table);
        expect(result).toEqual({ clauses: [], errors: [] });
    });

    it('builds simple equality filter', () => {
        const filters = [{ id: 'name', value: { operator: '_eq', value: 'test' } as ColumnFilterValue }];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([{ name: { _eq: 'test' } }]);
    });

    it('keeps two filters on the same column as two clauses', () => {
        const filters = [
            { id: 'age', value: { operator: '_gte', value: 10 } as ColumnFilterValue },
            { id: 'age', value: { operator: '_lte', value: 20 } as ColumnFilterValue },
        ];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([{ age: { _gte: 10 } }, { age: { _lte: 20 } }]);
    });

    it('coerces a wire-string filter value to the column type (drill-down)', () => {
        // chart-model emits drill filters as `String(row[dimension])`; with an
        // Int/Boolean dimension the value would otherwise reach the column's
        // Int/Boolean filter field as "5", and the server rejects it.
        const filters = [
            { id: 'age', value: { operator: '_eq', value: '5' } as ColumnFilterValue },
            { id: 'active', value: { operator: '_eq', value: 'true' } as ColumnFilterValue },
        ];
        const result = buildColumnFilters(filters, table);
        expect(result.errors).toEqual([]);
        expect(result.clauses).toEqual([{ age: { _eq: 5 } }, { active: { _eq: true } }]);
    });

    it('refuses a Boolean filter value outside true/false/0/1 instead of widening it', () => {
        // A hand-edited cf param can carry any JSON. Boolean('no') is true, so
        // the truthiness cast filtered on active = true behind a 'no' the user typed.
        const filters = [
            { id: 'active', value: { operator: '_eq', value: 'no' } as ColumnFilterValue },
            { id: 'age', value: { operator: '_eq', value: 5 } as ColumnFilterValue },
        ];
        const result = buildColumnFilters(filters, table);
        expect(result.errors).toHaveLength(1);
        expect(result.errors[0]).toMatch(/column 'active'.*not a Boolean/);
        expect(result.clauses).toEqual([{ age: { _eq: 5 } }]);
    });

    it('builds _null filters as booleans', () => {
        const isNull = buildColumnFilters([{ id: 'name', value: { operator: '_null', value: true } as ColumnFilterValue }], table);
        expect(isNull.clauses).toEqual([{ name: { _null: true } }]);
        const notNull = buildColumnFilters([{ id: 'name', value: { operator: '_null', value: false } as ColumnFilterValue }], table);
        expect(notNull.clauses).toEqual([{ name: { _null: false } }]);
    });

    it('builds _between with both bounds as the column scalar', () => {
        const filters = [{ id: 'age', value: { operator: '_between', value: ['10', 20] } as ColumnFilterValue }];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([{ age: { _between: [10, 20] } }]);
    });

    // A header filter on a type with no operator entry used to fall through to the
    // String set: _contains on a smallint, sent as a string, rejected by the
    // server. Each of these must carry its OWN scalar.
    it('coerces each numeric scalar as itself, not String', () => {
        const typed = makeTable({
            columns: [
                makeColumn({ name: 'small', paramType: 'Short' }),
                makeColumn({ name: 'tiny', paramType: 'Byte' }),
                makeColumn({ name: 'big', paramType: 'BigInt' }),
                makeColumn({ name: 'money', paramType: 'Decimal' }),
            ],
        });
        const result = buildColumnFilters([
            { id: 'small', value: { operator: '_eq', value: '6' } as ColumnFilterValue },
            { id: 'tiny', value: { operator: '_eq', value: 1 } as ColumnFilterValue },
            { id: 'big', value: { operator: '_eq', value: '9007199254740993' } as ColumnFilterValue },
            { id: 'money', value: { operator: '_gt', value: '19.99' } as ColumnFilterValue },
        ], typed);
        expect(result.errors).toEqual([]);
        // BigInt/Decimal bounds travel as decimal STRINGS. Through a JSON number
        // (a double) 9007199254740993 becomes ...992, filtering for a row the user
        // never asked for; the server's scalars accept the text form for this reason.
        expect(result.clauses).toEqual([
            { small: { _eq: 6 } },
            { tiny: { _eq: 1 } },
            { big: { _eq: '9007199254740993' } },
            { money: { _gt: '19.99' } },
        ]);
    });

    describe('date-only bounds on a timestamp column', () => {
        const dated = makeTable({
            columns: [makeColumn({ name: 'created_at', paramType: 'DateTime' })],
        });

        const build = (operator: string, value: unknown) =>
            buildColumnFilters([{ id: 'created_at', value: { operator, value } as ColumnFilterValue }], dated);
        const ops = (operator: string, value: unknown) =>
            (build(operator, value).clauses[0] as Record<string, Record<string, unknown>>).created_at;

        // The control is <input type="date">, so its value has no time part — which
        // is not ISO-8601-complete and the DateTime scalar rejects it outright.
        it('widens "on" to the whole local day', () => {
            const result = build('_eq', '2024-02-01');
            expect(result.errors).toEqual([]);
            expect(result.clauses).toEqual([
                { created_at: { _between: ['2024-02-01T00:00:00.000', '2024-02-01T23:59:59.999'] } },
            ]);
        });

        it('widens "not on" to a negated day range', () => {
            expect(ops('_neq', '2024-02-01')).toEqual({ _nbetween: ['2024-02-01T00:00:00.000', '2024-02-01T23:59:59.999'] });
        });

        // "On or before 1 Feb" must include rows recorded DURING 1 Feb; midnight
        // would exclude every one of them.
        it('takes the day-end edge for the operators that include the day', () => {
            expect(ops('_lte', '2024-02-01')).toEqual({ _lte: '2024-02-01T23:59:59.999' });
            expect(ops('_gt', '2024-02-01')).toEqual({ _gt: '2024-02-01T23:59:59.999' });
        });

        it('takes the day-start edge for the operators that exclude the day', () => {
            expect(ops('_gte', '2024-02-01')).toEqual({ _gte: '2024-02-01T00:00:00.000' });
            expect(ops('_lt', '2024-02-01')).toEqual({ _lt: '2024-02-01T00:00:00.000' });
        });

        it('spans a range from the start of the first day to the end of the last', () => {
            expect(ops('_between', ['2024-02-01', '2024-02-29']))
                .toEqual({ _between: ['2024-02-01T00:00:00.000', '2024-02-29T23:59:59.999'] });
        });

        it('leaves a bound that already carries a time untouched', () => {
            expect(ops('_gte', '2024-02-01T08:30:00')).toEqual({ _gte: '2024-02-01T08:30:00' });
        });
    });

    // An unset bound is not a failure — the filter row exists but asserts nothing.
    it('skips filters with empty value without reporting an error', () => {
        const filters = [
            { id: 'name', value: { operator: '_contains', value: '' } as ColumnFilterValue },
            { id: 'age', value: { operator: '_eq', value: '' } as ColumnFilterValue },
        ];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([]);
        expect(result.errors).toEqual([]);
    });

    // A-10: a chart or pivot drill on the "(empty)" group sends `_eq ""`. On a
    // text column that is the empty string, a value a row holds, not an unset
    // bound: skipping it opened the grid on every row.
    it('keeps equality with the empty string on a text column', () => {
        const filters = [
            { id: 'name', value: { operator: '_eq', value: '' } as ColumnFilterValue },
            { id: 'name', value: { operator: '_neq', value: '' } as ColumnFilterValue },
        ];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([{ name: { _eq: '' } }, { name: { _neq: '' } }]);
        expect(result.errors).toEqual([]);
    });

    it('carries an empty-string drill through the cf param into the grid filter', () => {
        const cf = deserializeColumnFilters(serializeColumnFilters([{ id: 'name', value: { operator: '_eq', value: '' } }]));
        expect(buildColumnFilters(cf, table).clauses).toEqual([{ name: { _eq: '' } }]);
    });

    it('skips filters with null value without reporting an error', () => {
        const filters = [{ id: 'name', value: { operator: '_eq', value: null } as ColumnFilterValue }];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([]);
        expect(result.errors).toEqual([]);
    });

    // Everything below is a filter the UI shows as ACTIVE that cannot be built.
    // Dropping it silently returns rows the user believes are excluded.
    it('reports filters for nonexistent columns', () => {
        const filters = [{ id: 'nonexistent', value: { operator: '_eq', value: 'x' } as ColumnFilterValue }];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([]);
        expect(result.errors).toEqual(["Column 'nonexistent' is not on this table."]);
    });

    it('reports filters with unsafe column identifiers', () => {
        const unsafeTable = makeTable({
            columns: [makeColumn({ name: 'name) { injected', paramType: 'String' })],
        });
        const filters = [{ id: 'name) { injected', value: { operator: '_eq', value: 'x' } as ColumnFilterValue }];
        const result = buildColumnFilters(filters, unsafeTable);
        expect(result.clauses).toEqual([]);
        expect(result.errors).toHaveLength(1);
        expect(result.errors[0]).toMatch(/not a valid column name/);
    });

    it('reports unsupported operators for the column type', () => {
        const filters = [{ id: 'active', value: { operator: '_contains', value: true } as ColumnFilterValue }];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([]);
        expect(result.errors).toHaveLength(1);
        expect(result.errors[0]).toMatch(/not supported/);
    });

    it('reports a range filter that does not carry exactly two bounds', () => {
        for (const value of [[10], 'not-array']) {
            const filters = [{ id: 'age', value: { operator: '_between', value } as ColumnFilterValue }];
            const result = buildColumnFilters(filters, table);
            expect(result.clauses).toEqual([]);
            expect(result.errors).toHaveLength(1);
            expect(result.errors[0]).toMatch(/exactly two bounds/);
        }
    });

    it('handles multiple filters combined', () => {
        const filters = [
            { id: 'name', value: { operator: '_contains', value: 'test' } as ColumnFilterValue },
            { id: 'score', value: { operator: '_gt', value: 3.14 } as ColumnFilterValue },
        ];
        const result = buildColumnFilters(filters, table);
        expect(result.clauses).toEqual([{ name: { _contains: 'test' } }, { score: { _gt: 3.14 } }]);
    });
});

describe('gridFilterInput', () => {
    const table = makeTable({
        graphQlName: 'ledger',
        name: 'ledger',
        columns: [
            makeColumn({ name: 'name', paramType: 'String' }),
            makeColumn({ name: 'age', paramType: 'Int' }),
            makeColumn({ name: 'entry_id', paramType: 'BigInt' }),
        ],
    });

    it('is undefined when no filter applies', () => {
        expect(gridFilterInput(table, '', [])).toEqual({ filter: undefined, errors: [] });
    });

    it("is one server filter value: header and column filters and-ed, through react's buildFilterInput", () => {
        const header = JSON.stringify(['name', '_contains', 'al', 'String']);
        const result = gridFilterInput(table, header, [
            { id: 'age', value: { operator: '_between', value: [10, 20] } as ColumnFilterValue },
        ]);
        expect(result.errors).toEqual([]);
        // buildFilterInput writes the server's `and` and sends `_between` as `_gte` + `_lte`.
        expect(result.filter).toEqual({ and: [{ name: { _contains: 'al' } }, { age: { _gte: 10, _lte: 20 } }] });
    });

    it('carries a BigInt bound past 2^53 as its exact decimal text', () => {
        const exact = '9007199254740993';
        const result = gridFilterInput(table, '', [{ id: 'entry_id', value: { operator: '_eq', value: exact } as ColumnFilterValue }]);
        expect(result.filter).toEqual({ entry_id: { _eq: exact } });
        // Survives the JSON request body unchanged (a JSON number would round to ...992).
        expect(JSON.parse(JSON.stringify(result.filter))).toEqual({ entry_id: { _eq: '9007199254740993' } });
    });

    // A-19's sibling: 99999 on a smallint (`Short`) column went out in `$filter`,
    // and the server's conversion error failed the whole grid query.
    it('refuses a whole number past its column scalar, instead of sending it', () => {
        const terms = makeTable({ columns: [makeColumn({ name: 'term', paramType: 'Short!' }), makeColumn({ name: 'level', paramType: 'Byte' })] });
        const result = gridFilterInput(terms, '', [
            { id: 'term', value: { operator: '_eq', value: '99999' } as ColumnFilterValue },
            { id: 'level', value: { operator: '_between', value: [0, 256] } as ColumnFilterValue },
        ]);
        expect(result.errors).toEqual([
            "The filter on column 'term' can't be applied: 99999 is outside the column's range (-32768 to 32767).",
            "The filter on column 'level' can't be applied: 256 is outside the column's range (0 to 255).",
        ]);
        expect(gridFilterInput(terms, '', [{ id: 'term', value: { operator: '_eq', value: '2025' } as ColumnFilterValue }]))
            .toEqual({ filter: { term: { _eq: 2025 } }, errors: [] });
    });

    it('reports every filter it could not apply, header first', () => {
        const result = gridFilterInput(table, 'not json', [{ id: 'ghost', value: { operator: '_eq', value: 1 } as ColumnFilterValue }]);
        expect(result.errors).toEqual(['The filter in the URL is not valid JSON.', "Column 'ghost' is not on this table."]);
    });
});

// ── serializeColumnFilters / deserializeColumnFilters ──────────

describe('serializeColumnFilters', () => {
    it('returns empty string for empty filters', () => {
        expect(serializeColumnFilters([])).toBe('');
    });

    it('serializes filters as compact JSON', () => {
        const filters = [{ id: 'name', value: { operator: '_eq', value: 'test' } as ColumnFilterValue }];
        const result = serializeColumnFilters(filters);
        expect(JSON.parse(result)).toEqual([['name', '_eq', 'test']]);
    });

    it('round-trips through deserialize', () => {
        const original = [
            { id: 'name', value: { operator: '_contains', value: 'foo' } as ColumnFilterValue },
            { id: 'age', value: { operator: '_between', value: [1, 10] } as ColumnFilterValue },
        ];
        const serialized = serializeColumnFilters(original);
        const deserialized = deserializeColumnFilters(serialized);
        expect(deserialized.length).toBe(2);
        expect((deserialized[0].value as ColumnFilterValue).operator).toBe('_contains');
        expect((deserialized[1].value as ColumnFilterValue).value).toEqual([1, 10]);
    });

    // Composite-PK compliance (task 5.2): a BigInt primary key filtered through the
    // grid must survive the `cf` URL param round-trip with its EXACT value. The value
    // is carried as a decimal string precisely because a JS number cannot hold it:
    // 9007199254740993 > Number.MAX_SAFE_INTEGER, so Number-coercion silently rounds
    // the trailing 3 to a 2. This pins the string-carriage contract so a future change
    // that parses cf values through Number() (or JSON numbers) fails loudly here.
    it('round-trips a BigInt PK filter through the cf param without precision loss', () => {
        const bigIntPk = 9007199254740993n; // one past Number.MAX_SAFE_INTEGER (…991)
        const exact = bigIntPk.toString();

        // Sanity: this value genuinely cannot survive a Number coercion — the
        // trailing 3 rounds to a 2 the instant it passes through a JS number.
        expect(String(Number(exact))).toBe('9007199254740992');

        const filters = [
            { id: 'id', value: { operator: '_eq', value: exact } as ColumnFilterValue },
        ];

        // serialize -> (URLSearchParams cf=…) -> deserialize, exactly the useDataTable path.
        const cfParam = serializeColumnFilters(filters);
        const roundTripped = new URLSearchParams(new URLSearchParams({ cf: cfParam }).toString()).get('cf')!;
        const restored = deserializeColumnFilters(roundTripped);

        const restoredValue = (restored[0].value as ColumnFilterValue).value;
        expect(restoredValue).toBe(exact); // exact string, never Number-coerced
        expect(BigInt(restoredValue as string)).toBe(bigIntPk); // survives as the same BigInt
    });
});

describe('deserializeColumnFilters', () => {
    it('returns empty array for empty string', () => {
        expect(deserializeColumnFilters('')).toEqual([]);
    });

    it('returns empty array for null-like', () => {
        expect(deserializeColumnFilters(null as unknown as string)).toEqual([]);
        expect(deserializeColumnFilters(undefined as unknown as string)).toEqual([]);
    });

    it('returns empty array for invalid JSON', () => {
        expect(deserializeColumnFilters('not json')).toEqual([]);
    });

    it('parses valid serialized filters', () => {
        const input = JSON.stringify([['name', '_eq', 'test']]);
        const result = deserializeColumnFilters(input);
        expect(result).toEqual([{ id: 'name', value: { operator: '_eq', value: 'test' } }]);
    });

    it('keeps valid entries when other serialized filters are malformed', () => {
        const input = JSON.stringify([
            ['name', '_eq', 'test'],
            { id: 'age', operator: '_gt', value: 18 },
            ['age', '_gt', 18, 'extra'],
            ['score', '_gte', 10],
        ]);

        expect(deserializeColumnFilters(input)).toEqual([
            { id: 'name', value: { operator: '_eq', value: 'test' } },
            { id: 'score', value: { operator: '_gte', value: 10 } },
        ]);
    });

    it('drops invalid GraphQL field names and unknown operators', () => {
        const input = JSON.stringify([
            ['name', '_contains', 'a'],
            ['name) { hacked } #', '_eq', 'bad'],
            ['123invalid', '_eq', 'bad'],
            ['age', '_raw', 'bad'],
        ]);

        expect(deserializeColumnFilters(input)).toEqual([
            { id: 'name', value: { operator: '_contains', value: 'a' } },
        ]);
    });
});

// ── getPkType ──────────────────────────────────────────────────

describe('getPkType', () => {
    it('returns Int for Int pk column', () => {
        expect(getPkType(makeTable())).toBe('Int');
    });

    it('strips ! from type', () => {
        const table = makeTable({
            columns: [makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true })],
        });
        expect(getPkType(table)).toBe('Int');
    });

    it('returns String for String pk column', () => {
        const table = makeTable({
            primaryKeys: ['uuid'],
            columns: [makeColumn({ name: 'uuid', paramType: 'String!', isPrimaryKey: true })],
        });
        expect(getPkType(table)).toBe('String');
    });

    it('defaults to String when PK column is declared but not in the columns list', () => {
        // getPkType used to default to Int for this edge case; the unified implementation
        // now prefers String so an unknown PK is handled as opaque text rather than silently
        // coerced to a number. Real schemas always have the PK column present.
        const table = makeTable({ primaryKeys: ['missing'] });
        expect(getPkType(table)).toBe('String');
    });

    it('defaults to Int when no pk defined', () => {
        const table = makeTable({ primaryKeys: [] });
        expect(getPkType(table)).toBe('Int');
    });
});

// ── canFlatFilterDrill ─────────────────────────────────────────

describe('canFlatFilterDrill', () => {
    const join = (overrides: Partial<Join> = {}): Join => ({
        name: 'j',
        sourceColumnNames: ['id'],
        destinationTable: 'child',
        destinationColumnNames: ['parent_id'],
        ...overrides,
    });
    const parent = (primaryKeys: string[] = ['id']) => makeTable({ name: 'parent', primaryKeys });
    const drill = (childJoin: Join = join(), parentTable = parent()) => ({ parentTable, childJoin });

    it('allows a simple single-column FK to the parent key', () => {
        expect(canFlatFilterDrill(drill())).toBe(true);
    });

    it('rejects a polymorphic link', () => {
        expect(canFlatFilterDrill(drill(join({ isPolymorphic: true })))).toBe(false);
    });

    it('rejects a composite FK', () => {
        expect(canFlatFilterDrill(drill(join({
            sourceColumnNames: ['tenant_id', 'order_id'],
            destinationColumnNames: ['tenant_id', 'order_id'],
        })))).toBe(false);
    });

    it('rejects when the destination has no single filter column', () => {
        expect(canFlatFilterDrill(drill(join({ destinationColumnNames: [] })))).toBe(false);
    });

    it('rejects a single-column join from a composite-key parent, which binds no $id', () => {
        expect(canFlatFilterDrill(drill(join({ sourceColumnNames: ['code'] }), parent(['tenant_id', 'code'])))).toBe(false);
    });

    it('rejects a join that references a non-key unique column of the parent', () => {
        expect(canFlatFilterDrill(drill(join({ sourceColumnNames: ['email'] })))).toBe(false);
    });
});

// ── buildQuery ─────────────────────────────────────────────────

// ── collectFilterErrors ────────────────────────────────────────

describe('collectFilterErrors', () => {
    const table = makeTable({
        columns: [
            makeColumn({ name: 'name', paramType: 'String' }),
            makeColumn({ name: 'age', paramType: 'Int' }),
        ],
    });

    it('is empty when every requested filter can be applied', () => {
        const filters = [{ id: 'name', value: { operator: '_eq', value: 'x' } as ColumnFilterValue }];
        expect(collectFilterErrors(table, JSON.stringify(['name', '_eq', 'y', 'String']), filters)).toEqual([]);
    });

    it('is empty when nothing is filtered at all', () => {
        expect(collectFilterErrors(table, '', [])).toEqual([]);
    });

    it('reports the header filter first, then each column filter', () => {
        const filters = [{ id: 'ghost', value: { operator: '_eq', value: 'x' } as ColumnFilterValue }];
        const errors = collectFilterErrors(table, 'not json', filters);
        expect(errors).toHaveLength(2);
        expect(errors[0]).toMatch(/not valid JSON/);
        expect(errors[1]).toMatch(/not on this table/);
    });
});

describe('buildQuery', () => {
    const table = makeTable({
        name: 'courses',
        graphQlName: 'courses',
        columns: [
            makeColumn({ name: 'course_id', paramType: 'Int!', isPrimaryKey: true }),
            makeColumn({ name: 'name', paramType: 'String!' }),
            makeColumn({ name: 'credits', paramType: 'Int' }),
        ],
        primaryKeys: ['course_id'],
        multiJoins: [],
        singleJoins: [],
    });
    const schema = makeSchema([table]);

    it('returns null for null table', () => {
        expect(buildQuery(null as unknown as Table, schema, '', [])).toBeNull();
    });

    it('returns null when schema has no data', () => {
        const emptySchema = { ...schema, data: null as unknown as Table[] };
        expect(buildQuery(table, emptySchema, '', [])).toBeNull();
    });

    it('returns null when table not found in schema', () => {
        const otherSchema = makeSchema([makeTable({ name: 'other', graphQlName: 'other' })]);
        expect(buildQuery(table, otherSchema, '', [])).toBeNull();
    });

    // Refusal, not degradation: emitting the unfiltered list query here returns
    // rows the filter UI claims are excluded, and select-all + Delete over that
    // view destroys rows the user never saw as in scope.
    it('refuses to build a list query when the header filter cannot be applied', () => {
        expect(buildQuery(table, schema, 'not json', [])).toBeNull();
    });

    it('refuses to build a list query when a column filter cannot be applied', () => {
        const filters = [{ id: 'no_such_column', value: { operator: '_eq', value: 'x' } as ColumnFilterValue }];
        expect(buildQuery(table, schema, '', filters)).toBeNull();
    });

    it('still builds when a column filter merely has no value yet', () => {
        const filters = [{ id: 'name', value: { operator: '_eq', value: '' } as ColumnFilterValue }];
        expect(buildQuery(table, schema, '', filters)).not.toBeNull();
    });

    it('generates basic query with all columns', () => {
        const q = buildQuery(table, schema, '', [])!;
        expect(q).toContain('query Getcourses');
        expect(q).toContain('course_id');
        expect(q).toContain('name');
        expect(q).toContain('credits');
        expect(q).toContain('$sort: [coursesSortEnum!]');
        expect(q).toContain('$limit: Int');
        expect(q).toContain('$offset: Int');
        expect(q).toContain('total offset limit data');
    });

    it('includes filter text from filter string', () => {
        const filter = JSON.stringify(['name', '_eq', 'test', 'String']);
        const request = buildQueryRequest(table, schema, filter, [])!;
        // The value travels in the one `$filter` variable, typed by the table's
        // filter input, never as GraphQL text.
        expect(request.query).toContain(', $filter: TableFiltercoursesInput)');
        expect(request.query).toContain('courses(sort: $sort limit: $limit offset: $offset filter: $filter)');
        expect(request.query).not.toContain('test');
        expect(request.variables).toEqual({ filter: { name: { _eq: 'test' } } });
    });

    it('sends column filters in $filter, coerced to the column scalar', () => {
        const cf = [{ id: 'credits', value: { operator: '_gt', value: '3' } as ColumnFilterValue }];
        const request = buildQueryRequest(table, schema, '', cf)!;
        expect(request.query).toContain('filter: $filter');
        expect(request.variables).toEqual({ filter: { credits: { _gt: 3 } } });
    });

    it('combines filter string and column filters with and inside $filter', () => {
        const filter = JSON.stringify(['name', '_eq', 'test', 'String']);
        const cf = [{ id: 'credits', value: { operator: '_gt', value: 3 } as ColumnFilterValue }];
        const request = buildQueryRequest(table, schema, filter, cf)!;
        expect(request.variables).toEqual({ filter: { and: [{ name: { _eq: 'test' } }, { credits: { _gt: 3 } }] } });
    });

    it('declares no $filter when no filter applies (an unused variable is a GraphQL error)', () => {
        const request = buildQueryRequest(table, schema, '', [])!;
        expect(request.query).not.toContain('$filter');
        expect(request.variables).toEqual({});
    });

    it('returns the same document text for every filter value', () => {
        const at = (v: number) => buildQueryRequest(table, schema, '', [{ id: 'credits', value: { operator: '_gt', value: v } as ColumnFilterValue }])!;
        expect(at(3).query).toBe(at(4).query);
        expect(at(3).variables).not.toEqual(at(4).variables);
    });

    it('generates id filter for single record lookup', () => {
        const request = buildQueryRequest(table, schema, '', [], '42')!;
        expect(request.query).toContain('$id: Int');
        expect(request.query).toContain('{ course_id: { _eq: $id}}');
        expect(request.variables).toEqual({ id: 42 });
    });

    it("narrows a by-id lookup with the grid's own filters as {and: [<key>, $filter]}", () => {
        const cf = [{ id: 'credits', value: { operator: '_gt', value: 3 } as ColumnFilterValue }];
        const request = buildQueryRequest(table, schema, '', cf, '42')!;
        expect(request.query).toContain('$id: Int, $filter: TableFiltercoursesInput');
        expect(request.query).toContain('filter: {and: [{ course_id: { _eq: $id}}, $filter]}');
        expect(request.variables).toEqual({ id: 42, filter: { credits: { _gt: 3 } } });
    });

    it('drills a simple single-column FK child with a flat root filter (not MODEL B)', () => {
        const childTable = makeTable({
            name: 'assignments',
            graphQlName: 'assignments',
            labelColumn: 'title',
            columns: [
                makeColumn({ name: 'assignment_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'course_id', paramType: 'Int' }),
                makeColumn({ name: 'title', paramType: 'String' }),
            ],
            primaryKeys: ['assignment_id'],
            singleJoins: [{ name: 'courses', sourceColumnNames: ['course_id'], destinationTable: 'courses', destinationColumnNames: ['course_id'] }],
        });
        const parent = makeTable({
            ...table,
            multiJoins: [{ name: 'assignments', sourceColumnNames: ['course_id'], destinationTable: 'assignments', destinationColumnNames: ['course_id'] }],
        });
        const childSchema = makeSchema([parent, childTable]);
        const q = buildQuery(childTable, childSchema, '', [], '5', 'courses')!;

        // Flat: the child table is the query root, filtered by its FK column —
        // a "parent grid with a filter applied", no nested parent traversal.
        expect(q).toContain('assignments(sort: $sort limit: $limit offset: $offset filter: { course_id: { _eq: $id } })');
        expect(q).toContain('$id: Int');
        expect(q).not.toContain('courses(filter:');
    });

    it('emits the discriminator-free parent-traversal query for a polymorphic child', () => {
        // Arrange: parent (companies) owns a polymorphic multi-join to the shared notes table.
        const companies = makeTable({
            name: 'companies',
            graphQlName: 'companies',
            primaryKeys: ['company_id'],
            columns: [makeColumn({ name: 'company_id', paramType: 'Int!', isPrimaryKey: true })],
            multiJoins: [{
                name: 'notes',
                sourceColumnNames: ['company_id'],
                destinationTable: 'notes',
                destinationColumnNames: ['entity_id'],
                // Polymorphic link — server carries the discriminator predicate, so
                // this drill must keep MODEL B (a flat entity_id filter would leak
                // notes belonging to other entity types).
                isPolymorphic: true,
                polymorphicTypeColumn: 'entity_type',
                polymorphicTypeValue: 'company',
            }],
        });
        const notes = makeTable({
            name: 'notes',
            graphQlName: 'notes',
            primaryKeys: ['note_id'],
            columns: [
                makeColumn({ name: 'note_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'entity_type', paramType: 'String' }),
                makeColumn({ name: 'content', paramType: 'String' }),
            ],
        });
        const polySchema = makeSchema([companies, notes]);

        // Act: drill into companies.notes from company company_id=5 via the entity_id column.
        const q = buildQuery(notes, polySchema, '', [], '5', 'companies', 'entity_id')!;

        // Assert: parent-traversal query — server scopes the discriminator, client sends none.
        expect(q).toContain('companies(filter: { company_id: { _eq: $id}})');
        expect(q).toMatch(/notes\(limit: \$limit offset: \$offset sort: \$sort\) \{ total offset limit data \{/);
        expect(q).not.toContain('entity_type: {_eq:');
        expect(q).not.toContain('entity_id: { _eq:');
    });

    it('uses the parent multi-join fieldName for the nested child field (MODEL B)', () => {
        const child = makeTable({
            name: 'categories',
            graphQlName: 'categories',
            labelColumn: 'name',
            primaryKeys: ['id'],
            columns: [
                makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'parent_id', paramType: 'Int' }),
                makeColumn({ name: 'name', paramType: 'String' }),
            ],
            // Marked polymorphic so the drill stays on MODEL B — the nested-field
            // fieldName aliasing under test only exists on the parent-traversal path.
            multiJoins: [{
                name: 'categories',
                fieldName: 'categories_children',
                sourceColumnNames: ['id'],
                destinationTable: 'categories',
                destinationColumnNames: ['parent_id'],
                isPolymorphic: true,
            }],
        });
        const schema = makeSchema([child]);
        const q = buildQuery(child, schema, '', [], '3', 'categories', 'parent_id')!;
        expect(q).toContain('categories(filter: { id: { _eq: $id}})');
        expect(q).toContain('categories_children(limit: $limit offset: $offset sort: $sort)');
    });

    it('drills a simple self-referential FK with a flat root filter', () => {
        const child = makeTable({
            name: 'categories',
            graphQlName: 'categories',
            labelColumn: 'name',
            primaryKeys: ['id'],
            columns: [
                makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'parent_id', paramType: 'Int' }),
                makeColumn({ name: 'name', paramType: 'String' }),
            ],
            multiJoins: [{
                name: 'categories',
                fieldName: 'categories_children',
                sourceColumnNames: ['id'],
                destinationTable: 'categories',
                destinationColumnNames: ['parent_id'],
            }],
        });
        const schema = makeSchema([child]);
        const q = buildQuery(child, schema, '', [], '3', 'categories', 'parent_id')!;
        // Flat filter on the table's own FK column — no nested categories_children.
        expect(q).toContain('categories(sort: $sort limit: $limit offset: $offset filter: { parent_id: { _eq: $id } })');
        expect(q).not.toContain('categories_children(');
    });

    it("applies the drill grid's own column filters inside the parent scope", () => {
        const child = makeTable({
            name: 'assignments',
            graphQlName: 'assignments',
            labelColumn: 'title',
            primaryKeys: ['assignment_id'],
            columns: [
                makeColumn({ name: 'assignment_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'title', paramType: 'String' }),
                makeColumn({ name: 'credits', paramType: 'Int' }),
            ],
        });
        const parent = makeTable({
            ...table,
            multiJoins: [{ name: 'assignments', sourceColumnNames: ['course_id'], destinationTable: 'assignments', destinationColumnNames: ['course_id'] }],
        });
        const schema = makeSchema([parent, child]);
        const cf = [{ id: 'credits', value: { operator: '_gt', value: 3 } as ColumnFilterValue }];
        const request = buildQueryRequest(child, schema, '', cf, '5', 'courses')!;
        // A drill grid's column filters are its own local state (useDataTable
        // never hands it the main grid's URL filters), so they narrow the child
        // rows on top of the FK scope.
        expect(request.query).toContain('$id: Int, $filter: TableFilterassignmentsInput');
        expect(request.query).toContain('assignments(sort: $sort limit: $limit offset: $offset filter: {and: [{ course_id: { _eq: $id } }, $filter]})');
        expect(request.variables).toEqual({ id: 5, filter: { credits: { _gt: 3 } } });
        // A filter the drill grid cannot apply refuses the query, as on the main grid.
        expect(buildQuery(child, schema, '', [{ id: 'nope', value: { operator: '_eq', value: 1 } as ColumnFilterValue }], '5', 'courses')).toBeNull();
    });

    it('returns null (does NOT emit an unfiltered query) when a drill cannot resolve', () => {
        // Parent has no multi-join to the child — MODEL B cannot apply. A drill was
        // explicitly requested (id + filterTable), so falling through to the standard
        // UNFILTERED full-table query would show every row of the child in a
        // "children of parent X" panel and let select-all + delete hit unrelated rows.
        // Refuse: return null so the caller renders an empty "relationship unavailable"
        // grid instead of leaking the whole table.
        const child = makeTable({
            name: 'orders',
            graphQlName: 'orders',
            primaryKeys: ['order_id'],
            columns: [makeColumn({ name: 'order_id', paramType: 'Int!', isPrimaryKey: true })],
        });
        const parent = makeTable({ name: 'customers', graphQlName: 'customers', primaryKeys: ['customer_id'], columns: [makeColumn({ name: 'customer_id', paramType: 'Int!', isPrimaryKey: true })] });
        const schema = makeSchema([parent, child]);
        expect(buildQuery(child, schema, '', [], '7', 'customers', 'customer_id')).toBeNull();
    });

    it('includes multi-join child fields', () => {
        const assignments = makeTable({
            name: 'assignments',
            graphQlName: 'assignments',
            labelColumn: 'title',
            primaryKeys: ['assignment_id'],
            columns: [
                makeColumn({ name: 'assignment_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'title', paramType: 'String' }),
            ],
        });
        const tableWithJoins = makeTable({
            ...table,
            multiJoins: [{ name: 'assignments', sourceColumnNames: ['course_id'], destinationTable: 'assignments', destinationColumnNames: ['course_id'] }],
        });
        const joinSchema = makeSchema([tableWithJoins, assignments]);
        const q = buildQuery(tableWithJoins, joinSchema, '', [])!;
        expect(q).toContain('assignments(limit: 11) { total data { assignment_id title } }');
    });

    it('handles multi-join when label column equals pk', () => {
        const simple = makeTable({
            name: 'tags',
            graphQlName: 'tags',
            labelColumn: 'id',
            primaryKeys: ['id'],
            columns: [makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true })],
        });
        const tableWithJoins = makeTable({
            ...table,
            multiJoins: [{ name: 'tags', sourceColumnNames: ['id'], destinationTable: 'tags', destinationColumnNames: ['id'] }],
        });
        const joinSchema = makeSchema([tableWithJoins, simple]);
        const q = buildQuery(tableWithJoins, joinSchema, '', [])!;
        // Should not duplicate id column
        expect(q).toContain('tags(limit: 11) { total data { id } }');
    });

    // UI-006: IoT Sensors' sensors table links to the PK-less view
    // sensor_reading_stats. A guessed `id` key failed the whole grid query with
    // "Cannot query field 'id' on type 'sensor_reading_stats'".
    it('selects a PK-less multi-join destination by its relationship columns, never a guessed id', () => {
        const stats = makeTable({
            name: 'sensor_reading_stats',
            graphQlName: 'sensor_reading_stats',
            labelColumn: 'sensor_label',
            primaryKeys: [],
            columns: [
                makeColumn({ name: 'sensor_id', paramType: 'Int' }),
                makeColumn({ name: 'sensor_label', paramType: 'String' }),
            ],
        });
        const sensors = makeTable({
            ...table,
            name: 'sensors',
            graphQlName: 'sensors',
            multiJoins: [{ name: 'sensor_reading_stats', sourceColumnNames: ['sensor_id'], destinationTable: 'sensor_reading_stats', destinationColumnNames: ['sensor_id'] }],
        });
        const q = buildQuery(sensors, makeSchema([sensors, stats]), '', [])!;
        expect(q).toContain('sensor_reading_stats(limit: 11) { total data { sensor_id sensor_label } }');
        expect(q).not.toMatch(/sensor_reading_stats\([^)]*\) \{[^}]*\bid\b/);
    });

    it('selects a PK-less single-join destination by its relationship columns', () => {
        const stats = makeTable({
            name: 'device_stats',
            graphQlName: 'device_stats',
            labelColumn: 'device_label',
            primaryKeys: [],
            columns: [
                makeColumn({ name: 'device_code', paramType: 'String' }),
                makeColumn({ name: 'device_label', paramType: 'String' }),
            ],
        });
        const readings = makeTable({
            name: 'readings',
            graphQlName: 'readings',
            primaryKeys: ['reading_id'],
            columns: [
                makeColumn({ name: 'reading_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'device_code', paramType: 'String' }),
            ],
            singleJoins: [{ name: 'device_stats', sourceColumnNames: ['device_code'], destinationTable: 'device_stats', destinationColumnNames: ['device_code'] }],
        });
        const q = buildQuery(readings, makeSchema([readings, stats]), '', [])!;
        expect(q).toContain('device_code device_stats { id: device_code label: device_label }');
    });

    it('labels a join to a table the schema does not list by its key, not a guessed id', () => {
        const orders = makeTable({
            name: 'orders',
            graphQlName: 'orders',
            primaryKeys: ['order_id'],
            columns: [makeColumn({ name: 'order_id', paramType: 'Int!', isPrimaryKey: true })],
            multiJoins: [{ name: 'hidden_lines', sourceColumnNames: ['order_id'], destinationTable: 'hidden_lines', destinationColumnNames: ['order_ref'] }],
        });
        const q = buildQuery(orders, makeSchema([orders]), '', [])!;
        expect(q).toContain('hidden_lines(limit: 11) { total data { order_ref } }');
    });

    it('handles table with no columns', () => {
        const emptyTable = makeTable({ columns: [] });
        const q = buildQuery(emptyTable, makeSchema([emptyTable]), '', []);
        expect(q).toBeTruthy();
    });

    it('excludes large binary columns from the grid SELECT and keeps large text (R1-01)', () => {
        // A binary payload only ever shows as a size badge, so it is fetched on demand.
        // Large text is selected: deferring it showed the same "content" badge on
        // every row, NULLs included (MySQL TEXT, SQL Server nvarchar(max)).
        const heavy = makeTable({
            name: 'docs',
            graphQlName: 'docs',
            primaryKeys: ['doc_id'],
            columns: [
                makeColumn({ name: 'doc_id', paramType: 'Int!', dbType: 'int', isPrimaryKey: true }),
                makeColumn({ name: 'title', paramType: 'String', dbType: 'nvarchar' }),
                makeColumn({ name: 'body', paramType: 'String', dbType: 'text', isLargeValue: true }),
                makeColumn({ name: 'notes', paramType: 'String', dbType: 'nvarchar(max)', isLargeValue: true }),
                makeColumn({ name: 'memo', paramType: 'String', dbType: 'longtext', isLargeValue: true }),
                makeColumn({ name: 'spec', paramType: 'String', dbType: 'xml', isLargeValue: true }),
                makeColumn({ name: 'blob', paramType: 'String', dbType: 'varbinary(max)', isLargeValue: true }),
                makeColumn({ name: 'photo', paramType: 'String', dbType: 'longblob', isLargeValue: true }),
            ],
        });
        const q = buildQuery(heavy, makeSchema([heavy]), '', [])!;
        expect(q).toContain('doc_id');
        expect(q).toContain('title');
        expect(q).toMatch(/\bbody\b/);
        expect(q).toMatch(/\bnotes\b/);
        expect(q).toMatch(/\bmemo\b/);
        expect(q).toMatch(/\bspec\b/);
        expect(q).not.toMatch(/\bblob\b/);
        expect(q).not.toMatch(/\bphoto\b/);
    });

    it('trusts the server isLargeValue flag over the dbType name (SQLite/Postgres text stays selected)', () => {
        // On SQLite every string column is declared TEXT and on Postgres `text` is
        // the ordinary string type — the server's dialect decides, not the name.
        const sqliteish = makeTable({
            name: 'comments',
            graphQlName: 'comments',
            primaryKeys: ['comment_id'],
            columns: [
                makeColumn({ name: 'comment_id', paramType: 'Int!', dbType: 'integer', isPrimaryKey: true }),
                makeColumn({ name: 'author_name', paramType: 'String', dbType: 'text', isLargeValue: false }),
                makeColumn({ name: 'attachment', paramType: 'String', dbType: 'varchar', isLargeValue: true }),
            ],
        });
        const q = buildQuery(sqliteish, makeSchema([sqliteish]), '', [])!;
        expect(q).toMatch(/\bauthor_name\b/);      // ordinary string despite dbType text
        expect(q).not.toMatch(/\battachment\b/);   // large despite innocuous dbType
    });

    it('export projection includes long-text columns, excludes binary, and emits no join blocks', () => {
        const other = makeTable({ name: 'tags', graphQlName: 'tags', primaryKeys: ['id'], columns: [makeColumn({ name: 'id', paramType: 'Int!', dbType: 'int', isPrimaryKey: true })] });
        const heavy = makeTable({
            name: 'docs',
            graphQlName: 'docs',
            primaryKeys: ['doc_id'],
            columns: [
                makeColumn({ name: 'doc_id', paramType: 'Int!', dbType: 'int', isPrimaryKey: true }),
                makeColumn({ name: 'title', paramType: 'String', dbType: 'nvarchar' }),
                makeColumn({ name: 'body', paramType: 'String', dbType: 'text' }),
                makeColumn({ name: 'payload', paramType: 'String', dbType: 'varbinary' }),
            ],
            multiJoins: [{ name: 'tags', fieldName: 'tags', sourceColumnNames: ['doc_id'], destinationTable: 'tags', destinationColumnNames: ['id'] }],
        });
        const q = buildQuery(heavy, makeSchema([heavy, other]), '', [], undefined, undefined, undefined, { fields: 'export' })!;
        expect(q).toMatch(/\bbody\b/);             // the point of export: full data
        expect(q).not.toMatch(/\bpayload\b/);      // binary has no CSV representation
        expect(q).not.toContain('tags(limit:');    // no multi-join preview blocks
    });

    it('exportableColumns keeps long text, drops non-PK binary, keeps binary PKs', () => {
        const t = makeTable({
            columns: [
                makeColumn({ name: 'k', paramType: 'String!', dbType: 'varbinary', isPrimaryKey: true }),
                makeColumn({ name: 'body', paramType: 'String', dbType: 'text' }),
                makeColumn({ name: 'raw', paramType: 'String', dbType: 'blob' }),
            ],
        });
        expect(exportableColumns(t).map((c) => c.name)).toEqual(['k', 'body']);
    });

    it('keeps a heavy column in the SELECT when it is a primary key (needed for identity)', () => {
        const t = makeTable({
            name: 'kv',
            graphQlName: 'kv',
            primaryKeys: ['k'],
            columns: [
                makeColumn({ name: 'k', paramType: 'String!', dbType: 'varbinary', isPrimaryKey: true }),
                makeColumn({ name: 'v', paramType: 'String', dbType: 'nvarchar' }),
            ],
        });
        const q = buildQuery(t, makeSchema([t]), '', [])!;
        expect(q).toMatch(/\bk\b/);
    });
});

// ── Composite primary key support ──────────────────────────────

describe('getPkTypes', () => {
    it('returns one entry per PK column in declaration order', () => {
        const table = makeTable({
            primaryKeys: ['student_id', 'course_id'],
            columns: [
                makeColumn({ name: 'student_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'course_id', paramType: 'String!', isPrimaryKey: true }),
                makeColumn({ name: 'grade', paramType: 'String' }),
            ],
        });
        expect(getPkTypes(table)).toEqual([
            { name: 'student_id', gqlType: 'Int' },
            { name: 'course_id', gqlType: 'String' },
        ]);
    });

    it('returns a single entry for a simple PK', () => {
        expect(getPkTypes(makeTable())).toEqual([{ name: 'id', gqlType: 'Int' }]);
    });

    it('returns an empty array when the table has no primary keys', () => {
        const table = makeTable({ primaryKeys: [] });
        expect(getPkTypes(table)).toEqual([]);
    });

    it('falls back to String when the PK column is missing from columns', () => {
        const table = makeTable({
            primaryKeys: ['missing'],
            columns: [makeColumn({ name: 'name', paramType: 'String' })],
        });
        expect(getPkTypes(table)).toEqual([{ name: 'missing', gqlType: 'String' }]);
    });
});

describe('buildPkEqVariables', () => {
    it('returns a single { id: coerced } entry for a single-PK table', () => {
        const table = makeTable({
            primaryKeys: ['id'],
            columns: [makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true })],
        });
        expect(buildPkEqVariables('42', table)).toEqual({ id: 42 });
    });

    it('coerces string PK values as string for String PKs', () => {
        const table = makeTable({
            primaryKeys: ['code'],
            columns: [makeColumn({ name: 'code', paramType: 'String!', isPrimaryKey: true })],
        });
        expect(buildPkEqVariables('CS-101', table)).toEqual({ id: 'CS-101' });
    });

    it('returns one pk_${name} variable per column for composite PKs', () => {
        const table = makeTable({
            primaryKeys: ['student_id', 'course_id'],
            columns: [
                makeColumn({ name: 'student_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'course_id', paramType: 'String!', isPrimaryKey: true }),
            ],
        });
        expect(buildPkEqVariables('1::cs-101', table)).toEqual({
            pk_student_id: 1,
            pk_course_id: 'cs-101',
        });
    });

    it('percent-decodes a single String-PK route before filtering (space)', () => {
        // getRowPkValue route-encodes "Acme Inc" to "Acme%20Inc"; the router keeps
        // the segment escaped, so buildPkEqVariables must decode or the _eq filter
        // is built from "Acme%20Inc" and matches nothing ("record not found").
        const table = makeTable({
            primaryKeys: ['name'],
            columns: [makeColumn({ name: 'name', paramType: 'String!', isPrimaryKey: true })],
        });
        expect(buildPkEqVariables('Acme%20Inc', table)).toEqual({ id: 'Acme Inc' });
    });

    it('percent-decodes reserved characters in a single String PK (%, /, ::)', () => {
        const table = makeTable({
            primaryKeys: ['code'],
            columns: [makeColumn({ name: 'code', paramType: 'String!', isPrimaryKey: true })],
        });
        expect(buildPkEqVariables('50%25', table)).toEqual({ id: '50%' });
        expect(buildPkEqVariables('a%2Fb', table)).toEqual({ id: 'a/b' });
        // '::' is the composite delimiter; a single-PK value that contains it is
        // encoded to "%3A%3A" by getRowPkValue and must round-trip back verbatim.
        expect(buildPkEqVariables('x%3A%3Ay', table)).toEqual({ id: 'x::y' });
    });

    it('round-trips a raw key that itself looks percent-encoded through the route producer', () => {
        // The `id`/`filterId` a drill frame carries is a ROUTE, decoded here. A raw
        // key such as "a%2Fb" must therefore be produced by encodeRouteParts first
        // (-> "a%252Fb"); handing the raw key to this consumer decodes it to "a/b"
        // and filters for a row that does not exist.
        const table = makeTable({
            primaryKeys: ['code'],
            columns: [makeColumn({ name: 'code', paramType: 'String!', isPrimaryKey: true })],
        });
        expect(buildPkEqVariables(encodeRouteParts(['a%2Fb']), table)).toEqual({ id: 'a%2Fb' });
        expect(buildPkEqVariables(encodeRouteParts(['US/CA']), table)).toEqual({ id: 'US/CA' });
    });

    it('leaves a numeric single PK untouched after decoding', () => {
        const table = makeTable({
            primaryKeys: ['id'],
            columns: [makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true })],
        });
        expect(buildPkEqVariables('42', table)).toEqual({ id: 42 });
    });
});

describe('buildQuery — composite primary keys', () => {
    const enrollment = makeTable({
        name: 'enrollment',
        graphQlName: 'enrollment',
        primaryKeys: ['student_id', 'course_id'],
        columns: [
            makeColumn({ name: 'student_id', paramType: 'Int!', isPrimaryKey: true }),
            makeColumn({ name: 'course_id', paramType: 'String!', isPrimaryKey: true }),
            makeColumn({ name: 'grade', paramType: 'String' }),
        ],
        singleJoins: [],
        multiJoins: [],
    });
    const schema = makeSchema([enrollment]);

    it('emits one $pk_${name} variable per PK column when querying by id', () => {
        const q = buildQuery(enrollment, schema, '', [], '1::cs-101')!;
        expect(q).toContain('$pk_student_id: Int');
        expect(q).toContain('$pk_course_id: String');
    });

    it('wraps the composite-PK filter in {and: [...]}', () => {
        const q = buildQuery(enrollment, schema, '', [], '1::cs-101')!;
        expect(q).toContain('{and: [{student_id: {_eq: $pk_student_id}}, {course_id: {_eq: $pk_course_id}}]}');
    });

    it('does not use the legacy single $id variable for composite PKs', () => {
        const q = buildQuery(enrollment, schema, '', [], '1::cs-101')!;
        expect(q).not.toContain('$id: Int');
        expect(q).not.toMatch(/\$id:\s/);
    });

    it('still generates the legacy $id form for single-PK tables', () => {
        const single = makeTable({
            primaryKeys: ['id'],
            columns: [makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true })],
        });
        const q = buildQuery(single, makeSchema([single]), '', [], '42')!;
        expect(q).toContain('$id: Int');
        expect(q).toContain('{ id: { _eq: $id}}');
    });

    it('emits all PK columns of a composite-PK destination in a multiJoin child query', () => {
        const composite = makeTable({
            name: 'enrollment',
            graphQlName: 'enrollment',
            labelColumn: 'grade',
            primaryKeys: ['student_id', 'course_id'],
            columns: [
                makeColumn({ name: 'student_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'course_id', paramType: 'String!', isPrimaryKey: true }),
                makeColumn({ name: 'grade', paramType: 'String' }),
            ],
        });
        const parent = makeTable({
            name: 'students',
            graphQlName: 'students',
            primaryKeys: ['student_id'],
            columns: [makeColumn({ name: 'student_id', paramType: 'Int!', isPrimaryKey: true })],
            multiJoins: [{
                name: 'enrollment',
                sourceColumnNames: ['student_id'],
                destinationTable: 'enrollment',
                destinationColumnNames: ['student_id'],
            }],
        });
        const parentSchema = makeSchema([parent, composite]);
        const q = buildQuery(parent, parentSchema, '', [])!;
        expect(q).toContain('enrollment(limit: 11) { total data { student_id course_id grade } }');
    });

    it('traverses a composite-PK parent for a child collection drill-down', () => {
        const parent = makeTable({
            name: 'enrollment',
            graphQlName: 'enrollment',
            primaryKeys: ['student_id', 'course_id'],
            columns: [
                makeColumn({ name: 'student_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'course_id', paramType: 'String!', isPrimaryKey: true }),
            ],
            multiJoins: [{
                name: 'grades',
                sourceColumnNames: ['student_id', 'course_id'],
                destinationTable: 'grades',
                destinationColumnNames: ['student_id', 'course_id'],
            }],
        });
        const child = makeTable({
            name: 'grades',
            graphQlName: 'grades',
            primaryKeys: ['grade_id'],
            columns: [makeColumn({ name: 'grade_id', paramType: 'Int!', isPrimaryKey: true })],
        });
        const parentSchema = makeSchema([parent, child]);
        // Composite multi-join routes through filterTable='enrollment' (no filterColumn).
        const q = buildQuery(child, parentSchema, '', [], '1::cs-101', 'enrollment')!;
        // One $pk_${col} per parent PK column.
        expect(q).toContain('$pk_student_id: Int');
        expect(q).toContain('$pk_course_id: String');
        // Parent traversal with a composite-PK match, then the child paged field.
        expect(q).toContain('enrollment(filter: {and: [{student_id: {_eq: $pk_student_id}}, {course_id: {_eq: $pk_course_id}}]})');
        expect(q).toContain('grades(limit: $limit offset: $offset sort: $sort)');
    });
});

// ── Composite foreign-key support ──────────────────────────────

describe('buildQuery — composite foreign keys', () => {
    // Parent has a composite PK (tenant_id, order_id). Child references that
    // composite PK via a composite FK (tenant_id, order_id).
    const orders = makeTable({
        name: 'orders',
        graphQlName: 'orders',
        labelColumn: 'description',
        primaryKeys: ['tenant_id', 'order_id'],
        columns: [
            makeColumn({ name: 'tenant_id', paramType: 'Int!', isPrimaryKey: true }),
            makeColumn({ name: 'order_id', paramType: 'String!', isPrimaryKey: true }),
            makeColumn({ name: 'description', paramType: 'String' }),
        ],
    });

    const lines = makeTable({
        name: 'order_lines',
        graphQlName: 'order_lines',
        primaryKeys: ['line_id'],
        columns: [
            makeColumn({ name: 'line_id', paramType: 'Int!', isPrimaryKey: true }),
            makeColumn({ name: 'tenant_id', paramType: 'Int' }),
            makeColumn({ name: 'order_id', paramType: 'String' }),
            makeColumn({ name: 'qty', paramType: 'Int' }),
        ],
        singleJoins: [{
            name: 'orders',
            sourceColumnNames: ['tenant_id', 'order_id'],
            destinationTable: 'orders',
            destinationColumnNames: ['tenant_id', 'order_id'],
        }],
    });

    const schema = makeSchema([orders, lines]);

    it('emits a single FK sub-query anchored on the first composite-FK source column', () => {
        const q = buildQuery(lines, schema, '', [])!;
        // The FK destination block should appear exactly once.
        const matches = q.match(/orders \{[^}]*\}/g) ?? [];
        expect(matches).toHaveLength(1);
    });

    it('emits every destination PK column inside the FK sub-query', () => {
        const q = buildQuery(lines, schema, '', [])!;
        expect(q).toContain('orders { tenant_id order_id label: description }');
    });

    it('does not alias destination columns as `id` for composite-PK destinations', () => {
        const q = buildQuery(lines, schema, '', [])!;
        expect(q).not.toMatch(/orders \{ id:/);
    });

    it('renders the second composite-FK member column as a plain scalar field', () => {
        const q = buildQuery(lines, schema, '', [])!;
        // First member anchors the FK block; second member should appear
        // outside the orders { ... } sub-query as a scalar.
        expect(q).toMatch(/tenant_id orders \{/);
        const outsideBlock = q.replace(/orders \{[^}]*\}/, '');
        expect(outsideBlock).toContain('order_id');
    });
});

describe('buildQuery — relationship field names', () => {
    it('uses a join fieldName for multi-join selections while keeping destinationTable as the target type', () => {
        const categories = makeTable({
            name: 'categories',
            graphQlName: 'categories',
            labelColumn: 'name',
            primaryKeys: ['id'],
            columns: [
                makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'parent_id', paramType: 'Int' }),
                makeColumn({ name: 'name', paramType: 'String' }),
            ],
            multiJoins: [{
                name: 'categories',
                fieldName: 'categories_children',
                sourceColumnNames: ['id'],
                destinationTable: 'categories',
                destinationColumnNames: ['parent_id'],
            }],
        });
        const schema = makeSchema([categories]);

        const q = buildQuery(categories, schema, '', [])!;

        expect(q).toContain('categories_children(limit: 11) { total data { id name } }');
    });
});

// ── MODEL B drill-down resolution + result unwrap ──────────────

describe('resolveDrillDown', () => {
    const notes = makeTable({
        name: 'notes',
        graphQlName: 'notes',
        primaryKeys: ['note_id'],
        columns: [makeColumn({ name: 'note_id', paramType: 'Int!', isPrimaryKey: true })],
    });
    const companies = makeTable({
        name: 'companies',
        graphQlName: 'companies',
        primaryKeys: ['company_id'],
        columns: [makeColumn({ name: 'company_id', paramType: 'Int!', isPrimaryKey: true })],
        multiJoins: [{
            name: 'notes',
            sourceColumnNames: ['company_id'],
            destinationTable: 'notes',
            destinationColumnNames: ['entity_id'],
        }],
    });
    const schema = makeSchema([companies, notes]);

    it('resolves the parent table and child field from filterTable', () => {
        const drill = resolveDrillDown(notes, schema, 'companies');
        expect(drill?.parentTable.name).toBe('companies');
        expect(drill?.childField).toBe('notes');
    });

    it('returns null when the parent has no multi-join to the child', () => {
        const orphan = makeSchema([
            makeTable({ name: 'companies', graphQlName: 'companies', primaryKeys: ['company_id'], columns: [makeColumn({ name: 'company_id', paramType: 'Int!' })] }),
            notes,
        ]);
        expect(resolveDrillDown(notes, orphan, 'companies')).toBeNull();
    });

    it('uses the multi-join fieldName as the child field when aliased', () => {
        const cats = makeTable({
            name: 'categories',
            graphQlName: 'categories',
            primaryKeys: ['id'],
            columns: [makeColumn({ name: 'id', paramType: 'Int!', isPrimaryKey: true })],
            multiJoins: [{
                name: 'categories',
                fieldName: 'categories_children',
                sourceColumnNames: ['id'],
                destinationTable: 'categories',
                destinationColumnNames: ['parent_id'],
            }],
        });
        const drill = resolveDrillDown(cats, makeSchema([cats]), 'categories', 'parent_id');
        expect(drill?.childField).toBe('categories_children');
    });
});

describe('unwrapDrillDownPage', () => {
    it('extracts the nested child page from parent.data[0].<childField>', () => {
        const response = {
            companies: {
                data: [
                    { notes: { total: 7, offset: 0, limit: 50, data: [{ note_id: 1 }, { note_id: 2 }] } },
                ],
            },
        };
        const page = unwrapDrillDownPage(response, 'companies', 'notes');
        expect(page.total).toBe(7);
        expect(page.data).toHaveLength(2);
    });

    it('returns an empty page when the parent row is missing', () => {
        expect(unwrapDrillDownPage({ companies: { data: [] } }, 'companies', 'notes')).toEqual({ data: [], total: 0, offset: 0, limit: 0 });
        expect(unwrapDrillDownPage({}, 'companies', 'notes')).toEqual({ data: [], total: 0, offset: 0, limit: 0 });
        expect(unwrapDrillDownPage(null, 'companies', 'notes')).toEqual({ data: [], total: 0, offset: 0, limit: 0 });
    });

    it('returns an empty page when the child field is absent', () => {
        expect(unwrapDrillDownPage({ companies: { data: [{}] } }, 'companies', 'notes')).toEqual({ data: [], total: 0, offset: 0, limit: 0 });
    });
});

describe('buildSingleRowQuery', () => {
    it('builds a single-row lookup with PK param, filter, and field list', () => {
        const table = makeTable();
        const pkEq = buildPkEqFilter({ id: 7 }, table)!;
        const query = buildSingleRowQuery(table, pkEq, ['id', 'name']);
        expect(query).toBe(
            'query GetSingleRow_test($pk_id: Int) { value: test(filter: {id: {_eq: $pk_id}}) { data { id name } } }',
        );
    });

    it('declares one variable per composite PK column', () => {
        const table = makeTable({
            primaryKeys: ['order_id', 'line_no'],
            columns: [
                makeColumn({ name: 'order_id', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'line_no', paramType: 'Int!', isPrimaryKey: true }),
                makeColumn({ name: 'qty', paramType: 'Int' }),
            ],
        });
        const pkEq = buildPkEqFilter({ order_id: 1, line_no: 2 }, table)!;
        const query = buildSingleRowQuery(table, pkEq, ['qty']);
        expect(query).toContain('($pk_order_id: Int, $pk_line_no: Int)');
        expect(query).toContain('filter: {and: [{order_id: {_eq: $pk_order_id}}, {line_no: {_eq: $pk_line_no}}]}');
        expect(query).toContain('data { qty }');
    });

    it('omits the variable-definition parens entirely when there are no params (empty "()" is invalid GraphQL)', () => {
        const query = buildSingleRowQuery(makeTable(), { filterText: '{id: {_eq: 1}}', params: [] }, ['name']);
        expect(query).not.toContain('()');
        expect(query.startsWith('query GetSingleRow_test {')).toBe(true);
    });

    it('rejects unsafe table and field names before building GraphQL', () => {
        expect(() =>
            buildSingleRowQuery({ name: 'test) { injected' }, { filterText: '{id: {_eq: 1}}', params: [] }, ['name']),
        ).toThrow(/Invalid GraphQL single-row table name/);

        expect(() =>
            buildSingleRowQuery(makeTable(), { filterText: '{id: {_eq: 1}}', params: [] }, ['name) { injected']),
        ).toThrow(/Invalid GraphQL single-row selection field/);
    });
});

describe('single-join label selection with aliased relationship fields', () => {
    // A table with two foreign keys to the same target has one relationship field
    // per key (billing_address / shipping_address) and NO field named for the
    // target table. Selecting by destination table name asks for a field the
    // schema does not have, and the whole grid query fails with
    // "Cannot query field 'addresses' on type 'orders'".
    const addresses = makeTable({
        name: 'addresses',
        graphQlName: 'addresses',
        labelColumn: 'street',
        primaryKeys: ['address_id'],
        columns: [
            makeColumn({ name: 'address_id', paramType: 'Int!', isPrimaryKey: true }),
            makeColumn({ name: 'street', paramType: 'String' }),
        ],
    });

    const orders = makeTable({
        name: 'orders',
        graphQlName: 'orders',
        primaryKeys: ['order_id'],
        columns: [
            makeColumn({ name: 'order_id', paramType: 'Int!', isPrimaryKey: true }),
            makeColumn({ name: 'billing_address_id', paramType: 'Int' }),
            makeColumn({ name: 'shipping_address_id', paramType: 'Int' }),
        ],
        singleJoins: [
            {
                name: 'addresses',
                fieldName: 'billing_address',
                sourceColumnNames: ['billing_address_id'],
                destinationTable: 'addresses',
                destinationColumnNames: ['address_id'],
            },
            {
                name: 'addresses',
                fieldName: 'shipping_address',
                sourceColumnNames: ['shipping_address_id'],
                destinationTable: 'addresses',
                destinationColumnNames: ['address_id'],
            },
        ],
    });

    it('selects each join by its relationship field name, not the destination table', () => {
        const q = buildQuery(orders, makeSchema([orders, addresses]), '', [], undefined)!;

        expect(q).toContain('billing_address_id billing_address {');
        expect(q).toContain('shipping_address_id shipping_address {');
    });

    it('does not ask for a field named after the destination table', () => {
        const q = buildQuery(orders, makeSchema([orders, addresses]), '', [], undefined)!;

        expect(q).not.toMatch(/\baddresses\s*{/);
    });

    it('still uses the destination table name when a join has no alias', () => {
        // The single-FK case, which is the overwhelming majority: no fieldName is
        // sent, and the field is named for the table.
        const plain = makeTable({
            ...orders,
            singleJoins: [{
                name: 'addresses',
                sourceColumnNames: ['billing_address_id'],
                destinationTable: 'addresses',
                destinationColumnNames: ['address_id'],
            }],
        });

        const q = buildQuery(plain, makeSchema([plain, addresses]), '', [], undefined)!;

        expect(q).toContain('billing_address_id addresses {');
    });
});

/**
 * Index-aware default sort. A keyless table's fabricated first-column sort
 * re-sorts the entire table per page (8.7s/page observed on 13M rows); the
 * leading column of any index pages in milliseconds. Preference order is
 * clustered (the physical row order) > unique > any, and an index leading on
 * an unsortable (LOB/JSON) column must be passed over, not partially used.
 */
describe('pickIndexedSortColumn', () => {
    const col = (name: string, dbType = 'varchar'): Column => ({
        dbName: name, graphQlName: name, name, label: name,
        paramType: 'String', dbType, isPrimaryKey: false, isIdentity: false,
        isNullable: true, isReadOnly: false, metadata: {},
    } as Column);

    const tableWith = (indexes: TableIndex[], columns: Column[]): Table => ({
        dbName: 'T', graphQlName: 't', name: 't', label: 'T', labelColumn: 'a',
        primaryKeys: [], isEditable: false, metadata: {}, columns,
        multiJoins: [], singleJoins: [], indexes,
    } as Table);

    const ix = (name: string, columns: string[], flags: Partial<TableIndex> = {}): TableIndex => ({
        name, isUnique: false, isClustered: false, isPrimaryKey: false, columns, ...flags,
    });

    it('prefers the clustered index leading column over unique and plain ones', () => {
        const table = tableWith(
            [ix('plain', ['c']), ix('uq', ['b'], { isUnique: true }), ix('cl', ['a'], { isClustered: true })],
            [col('a'), col('b'), col('c')],
        );
        expect(pickIndexedSortColumn(table)).toBe('a');
    });

    it('falls back to a unique index when nothing is clustered', () => {
        const table = tableWith(
            [ix('plain', ['c']), ix('uq', ['b'], { isUnique: true })],
            [col('b'), col('c')],
        );
        expect(pickIndexedSortColumn(table)).toBe('b');
    });

    it('uses only the LEADING key column of a composite index', () => {
        const table = tableWith(
            [ix('comp', ['lead', 'rest'], { isClustered: true })],
            [col('lead'), col('rest')],
        );
        expect(pickIndexedSortColumn(table)).toBe('lead');
    });

    it('passes over an index whose leading column is not sortable', () => {
        const table = tableWith(
            [ix('cl', ['blob'], { isClustered: true }), ix('plain', ['a'])],
            [col('blob'), col('a')],
        );
        expect(pickIndexedSortColumn(table, (c) => c.name !== 'blob')).toBe('a');
    });

    it('returns null when the table reports no indexes (older server)', () => {
        const table = tableWith([], [col('a')]);
        delete (table as { indexes?: TableIndex[] }).indexes;
        expect(pickIndexedSortColumn(table)).toBeNull();
    });

    it('returns null when no index leads on a known column', () => {
        const table = tableWith([ix('ghost', ['gone'])], [col('a')]);
        expect(pickIndexedSortColumn(table)).toBeNull();
    });
});

// ── composite-FK tuple filters and the cf codec ─────────────────────────────
describe('composite FK tuple filter', () => {
    const lines = makeTable({
        name: 'lines', graphQlName: 'lines',
        columns: [
            makeColumn({ name: 'id', graphQlName: 'id', paramType: 'Int!', isPrimaryKey: true }),
            makeColumn({ name: 'tenant_id', graphQlName: 'tenant_id', paramType: 'Int' }),
            makeColumn({ name: 'order_id', graphQlName: 'order_id', paramType: 'BigInt' }),
            makeColumn({ name: 'name', graphQlName: 'name', paramType: 'String' }),
        ],
    });
    const exact = '9007199254740993';
    const tuple = { id: 'tenant_id', value: { operator: FK_TUPLE_OPERATOR, value: [['tenant_id', '7'], ['order_id', exact]] } as ColumnFilterValue };

    it('filters on every FK column, each bound as its own scalar', () => {
        const result = buildColumnFilters([tuple], lines);
        expect(result.errors).toEqual([]);
        expect(result.clauses).toEqual([{ _and: [{ tenant_id: { _eq: 7 } }, { order_id: { _eq: exact } }] }]);
    });

    it('refuses the whole tuple when a pair names a column that is not on the table', () => {
        const bad = { id: 'tenant_id', value: { operator: FK_TUPLE_OPERATOR, value: [['tenant_id', '7'], ['nope', '1']] } as ColumnFilterValue };
        const result = buildColumnFilters([bad], lines);
        expect(result.errors).toHaveLength(1);
        expect(result.errors[0]).toMatch(/'nope'/);
        expect(result.clauses).toEqual([]);
    });

    it('refuses a malformed tuple value', () => {
        for (const value of [[], 'x', [['tenant_id']], [['tenant_id', '7'], ['tenant_id', '8']], [['bad name', '1']], [['tenant_id', null]], [['tenant_id', {}]]]) {
            const result = buildColumnFilters([{ id: 'tenant_id', value: { operator: FK_TUPLE_OPERATOR, value } }], lines);
            expect(result.errors).toEqual([expect.stringMatching(/malformed/)]);
        }
    });

    it('builds the same predicate as a filter object for variable-passing surfaces', () => {
        expect(fkTupleFilterObject(tuple.value.value, lines)).toEqual({ and: [{ tenant_id: { _eq: 7 } }, { order_id: { _eq: exact } }] });
        expect(fkTupleFilterObject([['nope', '1']], lines)).toBeNull();
    });

    it('round-trips a tuple filter through the cf param with the BigInt part exact', () => {
        const cfParam = serializeColumnFilters([tuple]);
        const roundTripped = new URLSearchParams(new URLSearchParams({ cf: cfParam }).toString()).get('cf')!;
        const restored = deserializeColumnFilters(roundTripped);
        expect(restored).toEqual([tuple]);
        const parts = (restored[0].value as ColumnFilterValue).value as [string, unknown][];
        expect(parts[1][1]).toBe(exact);
        expect(BigInt(parts[1][1] as string)).toBe(9007199254740993n);
        // A mixed cf of a single-column filter and a tuple filter survives whole.
        const mixed = [{ id: 'name', value: { operator: '_eq', value: 'x' } as ColumnFilterValue }, tuple];
        expect(deserializeColumnFilters(serializeColumnFilters(mixed))).toEqual(mixed);
    });

    it('still decodes cf links written before tuple filters existed', () => {
        // Literal strings in the pre-tuple format, as bookmarked links carry them.
        expect(deserializeColumnFilters('[["name","_eq","x"],["tenant_id","_between",[1,5]],["name","_null",true]]')).toEqual([
            { id: 'name', value: { operator: '_eq', value: 'x' } },
            { id: 'tenant_id', value: { operator: '_between', value: [1, 5] } },
            { id: 'name', value: { operator: '_null', value: true } },
        ]);
        expect(deserializeColumnFilters('[["order_id","_eq","9007199254740993"]]')[0].value).toEqual({ operator: '_eq', value: '9007199254740993' });
    });

    it('drops a tuple triple whose value is malformed instead of guessing a filter', () => {
        expect(deserializeColumnFilters(JSON.stringify([['tenant_id', FK_TUPLE_OPERATOR, [['tenant_id', '7'], ['tenant_id', '8']]], ['name', '_eq', 'x']])))
            .toEqual([{ id: 'name', value: { operator: '_eq', value: 'x' } }]);
        expect(deserializeColumnFilters(JSON.stringify([['tenant_id', FK_TUPLE_OPERATOR, '7']]))).toEqual([]);
    });
});
