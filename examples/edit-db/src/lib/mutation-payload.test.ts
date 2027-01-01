import { describe, it, expect } from 'vitest';
import { buildBulkUpdatePayloads, buildStagedUpdatePayloads, coerceDetail, coerceNumericValue, isFieldRequired, offersExplicitNull, restoreBlankNulls } from './mutation-payload';
import type { Column } from '../types/schema';

function col(name: string, paramType: string, opts: Partial<Column> = {}): Column {
    return {
        dbName: name,
        graphQlName: name,
        name,
        label: name,
        paramType,
        dbType: '',
        isPrimaryKey: false,
        isIdentity: false,
        isNullable: false,
        isReadOnly: false,
        metadata: {},
        ...opts,
    } as Column;
}

// Parsing the text back sent a JSON string "123" as the number 123, and refused "abc".
describe('coerceDetail on a JSON column', () => {
    const doc = col('doc', 'JSON', { dbType: 'jsonb', isNullable: true });

    it.each(['"123"', '"abc"', 'null', '{"id": 9007199254740993}'])('sends the edited text %s as it is', (text) => {
        expect(coerceDetail({ doc: text }, [{ column: doc }], [], null, false)).toEqual({ doc: text });
    });
});

describe('buildBulkUpdatePayloads', () => {
    const orderId = col('order_id', 'BigInt!', { isPrimaryKey: true });
    const lineNo = col('line_no', 'Int!', { isPrimaryKey: true });
    const status = col('status', 'String!');
    const qty = col('qty', 'Int!');
    const table = { primaryKeys: ['order_id', 'line_no'] };

    // H-34's sibling: the snapshot echo wrote back what the read could not
    // carry exactly (a jsonb 'null' read as NULL went back as SQL NULL).
    it('sends only the change set, keyed from each row', () => {
        const payloads = buildBulkUpdatePayloads(
            table,
            [status, qty],
            [orderId, lineNo],
            [
                // BigInt PK above 2^53 arrives as a string and must stay one.
                { order_id: '9007199254740993', line_no: 1, status: 'new', qty: 5 },
                { order_id: '9007199254740993', line_no: 2, status: 'old', qty: 9 },
            ],
            { status: 'archived' },
        );

        expect(payloads).toEqual([
            { order_id: '9007199254740993', line_no: 1, status: 'archived' },
            { order_id: '9007199254740993', line_no: 2, status: 'archived' },
        ]);
        // Precision proof: the key survived as a string, not a rounded number.
        expect(typeof payloads[0].order_id).toBe('string');
    });

    it('throws when a snapshot cannot resolve its primary key — never a partial stage', () => {
        expect(() => buildBulkUpdatePayloads(
            table, [status], [orderId, lineNo],
            [{ order_id: '1', line_no: 1, status: 'a' }, { order_id: '2', status: 'b' }],
            { status: 'x' },
        )).toThrow(/primary key/);
    });

    it('coerces changed values by column type (numeric change arrives as text)', () => {
        const payloads = buildBulkUpdatePayloads(
            table, [status, qty], [orderId, lineNo],
            [{ order_id: '1', line_no: 1, status: 'a', qty: 2 }],
            { qty: '42' },
        );
        expect(payloads[0].qty).toBe(42);
    });
});

describe('buildStagedUpdatePayloads', () => {
    const orderId = col('order_id', 'BigInt!', { isPrimaryKey: true });
    const lineNo = col('line_no', 'Int!', { isPrimaryKey: true });
    const status = col('status', 'String!');
    const note = col('note', 'String', { isNullable: true });
    const table = { primaryKeys: ['order_id', 'line_no'] };

    it('applies each row its OWN change map with a per-row write set', () => {
        const changesByKey: Record<string, Record<string, unknown>> = {
            '1|1': { status: 'a2' },
            '1|2': { note: 'touched' },
        };
        const payloads = buildStagedUpdatePayloads(
            table, [status, note], [orderId, lineNo],
            [
                { order_id: '1', line_no: 1, status: 'a', note: null },
                { order_id: '1', line_no: 2, status: 'b', note: null },
            ],
            (row) => changesByKey[`${row.order_id}|${row.line_no}`],
        );

        // Each row sends its own change and its key, nothing else: no column
        // is echoed from the snapshot.
        expect(payloads[0]).toEqual({ order_id: '1', line_no: 1, status: 'a2' });
        expect(payloads[1]).toEqual({ order_id: '1', line_no: 2, note: 'touched' });
    });

    it('throws when a fetched row has no staged changes — never a silent no-op payload', () => {
        expect(() => buildStagedUpdatePayloads(
            table, [status], [orderId, lineNo],
            [{ order_id: '1', line_no: 1, status: 'a' }],
            () => undefined,
        )).toThrow(/no staged changes/);
    });
});

describe('restoreBlankNulls', () => {
    const notes = col('notes', 'String', { isNullable: true, dbType: 'nvarchar' });
    const title = col('title', 'String!', { isNullable: false, dbType: 'nvarchar' });
    const dueOn = col('dueOn', 'DateTime', { isNullable: true, dbType: 'date' });
    const columns = [notes, title, dueOn];

    const qty = col('qty', 'Int', { isNullable: true, dbType: 'int' });

    it('sends NULL back for a nullable field the form showed as blank', () => {
        // Editing only `title` used to write '' over the NULL qty and dueOn.
        // Nullable text (notes) is seeded as null, so it arrives as null.
        expect(restoreBlankNulls({ notes: null, title: 'renamed', dueOn: '', qty: '' }, { notes: null, title: 'old', dueOn: null, qty: null }, [...columns, qty]))
            .toEqual({ notes: null, title: 'renamed', dueOn: null, qty: null });
    });

    it('keeps the empty string a user typed into nullable text that was NULL', () => {
        // With an explicit Set NULL control, '' in nullable text is a value.
        expect(restoreBlankNulls({ notes: '' }, { notes: null }, columns)).toEqual({ notes: '' });
    });

    it('treats a cleared nullable date as NULL, never as an empty string', () => {
        expect(restoreBlankNulls({ dueOn: '' }, { dueOn: '2024-04-01' }, columns)).toEqual({ dueOn: null });
    });

    it('keeps a deliberate empty string where it is a real value', () => {
        // Nullable text that held text and was cleared, and NOT NULL text.
        expect(restoreBlankNulls({ notes: '', title: '' }, { notes: 'was here', title: 'old' }, columns))
            .toEqual({ notes: '', title: '' });
    });

    it('sends NULL for blank nullable fields on an insert', () => {
        // The insert form seeds nullable text as null; a blank date maps to null.
        expect(restoreBlankNulls({ notes: null, title: 'x', dueOn: '' }, {}, columns)).toEqual({ notes: null, title: 'x', dueOn: null });
    });
});

// UI-008: the Add dialog marked created_at / is_active required because they
// are NOT NULL, though the database fills them.
describe('isFieldRequired', () => {
    it('lets an insert leave a NOT NULL column with a DEFAULT blank, never an update', () => {
        const defaulted = col('created_at', 'String!', { required: false });
        expect(isFieldRequired(defaulted, true)).toBe(false);
        expect(isFieldRequired(defaulted, false)).toBe(true);
    });

    it('requires a NOT NULL column with no DEFAULT, and any column the required key names', () => {
        expect(isFieldRequired(col('name', 'String!', { required: true }), true)).toBe(true);
        expect(isFieldRequired(col('note', 'String', { isNullable: true, required: true }), true)).toBe(true);
        expect(isFieldRequired(col('note', 'String', { isNullable: true, required: false }), false)).toBe(false);
    });

    it('falls back to NOT NULL when the server does not publish required', () => {
        expect(isFieldRequired(col('name', 'String!'), true)).toBe(true);
    });
});

describe('offersExplicitNull', () => {
    it('is true only for nullable plain text', () => {
        expect(offersExplicitNull(col('notes', 'String', { isNullable: true, dbType: 'nvarchar' }))).toBe(true);
        expect(offersExplicitNull(col('notes', 'String!', { isNullable: false, dbType: 'nvarchar' }))).toBe(false);
        expect(offersExplicitNull(col('dueOn', 'DateTime', { isNullable: true, dbType: 'date' }))).toBe(false);
        expect(offersExplicitNull(col('qty', 'Int', { isNullable: true, dbType: 'int' }))).toBe(false);
        expect(offersExplicitNull(col('doc', 'String', { isNullable: true, dbType: 'json' }))).toBe(false);
        expect(offersExplicitNull(col('blob', 'String', { isNullable: true, dbType: 'varbinary' }))).toBe(false);
        expect(offersExplicitNull(col('state', 'String', { isNullable: true, dbType: 'nvarchar', enumValues: ['a', 'b'] }))).toBe(false);
    });
});

describe('coerceDetail Boolean columns', () => {
    const active = col('active', 'Boolean!');
    const id = col('id', 'Int!', { isPrimaryKey: true });

    it('reads the string forms of a Boolean by value, not truthiness', () => {
        // `!!'false'` is true: a staged string 'false' used to write true.
        const out = coerceDetail({ active: 'false' }, [{ column: active }], [id], { id: 1 }, false);
        expect(out.active).toBe(false);
        expect(coerceDetail({ active: '1' }, [{ column: active }], [id], { id: 1 }, false).active).toBe(true);
    });

    it('keeps an untouched non-nullable Boolean with no DEFAULT as false', () => {
        expect(coerceDetail({}, [{ column: active }], [id], null, true).active).toBe(false);
        expect(coerceDetail({}, [{ column: col('flag', 'Boolean!', { required: true }) }], [id], null, true).flag).toBe(false);
    });

    // UI-002: an Add with is_active untouched wrote false over the column's
    // DEFAULT TRUE. A NOT NULL column the database fills (required: false)
    // is left out of the insert. On update an absent column stays absent: a
    // sparse update leaves the stored value alone (H-34).
    it('leaves an untouched NOT NULL Boolean with a DEFAULT out of an insert', () => {
        const defaulted = col('is_active', 'Boolean!', { required: false });
        const out = coerceDetail({}, [{ column: defaulted }], [id], null, true);
        expect(out).not.toHaveProperty('is_active', false);
        expect(out.is_active).toBeUndefined();
        expect(coerceDetail({ is_active: false }, [{ column: defaulted }], [id], null, true).is_active).toBe(false);
        expect(coerceDetail({}, [{ column: defaulted }], [id], { id: 1 }, false)).not.toHaveProperty('is_active');
        expect(coerceDetail({ is_active: 'false' }, [{ column: defaulted }], [id], { id: 1 }, false).is_active).toBe(false);
    });

    it('leaves a blank field over a column with a DEFAULT out of an insert', () => {
        const country = col('country', 'String!', { required: false });
        expect(coerceDetail({ country: '' }, [{ column: country }], [id], null, true).country).toBeUndefined();
        expect(coerceDetail({ country: '' }, [{ column: country }], [id], { id: 1 }, false).country).toBe('');
        expect(coerceDetail({ code: '' }, [{ column: col('code', 'String!', { required: true }) }], [id], null, true).code).toBe('');
    });

    it('refuses a Boolean value outside true/false/0/1', () => {
        expect(() => coerceDetail({ active: 'no' }, [{ column: active }], [id], { id: 1 }, false)).toThrow(/not a Boolean/);
    });
});

// CodeQL js/polynomial-redos: each input below backtracked quadratically
// through the old regex (seconds to minutes at this length); the fixed code
// is linear and answers in well under a millisecond. The budget is wide so
// only the quadratic shape can miss it.

describe('coerceNumericValue on a long digit run', () => {
    it('refuses digits ending in a letter in linear time', () => {
        const text = '1'.repeat(100_000) + 'x';
        const started = performance.now();
        expect(() => coerceNumericValue(text, 'Float', 'price')).toThrow("Invalid Float value for column 'price'.");
        expect(performance.now() - started).toBeLessThan(500);
    });

    it('still coerces the decimal literal forms', () => {
        expect(coerceNumericValue('12.', 'Float', 'price')).toBe(12);
        expect(coerceNumericValue('.5', 'Float', 'price')).toBe(0.5);
        expect(coerceNumericValue('-1.25e3', 'Float', 'price')).toBe(-1250);
    });
});
