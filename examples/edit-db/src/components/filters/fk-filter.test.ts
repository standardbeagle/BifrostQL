import { describe, expect, it } from 'vitest';
import { canListParents, fkTupleFor } from './fk-filter';

const columns = [{ name: 'id' }, { name: 'name' }, { name: 'code' }];

describe('canListParents', () => {
    it('accepts names that are all on the parent table', () => {
        expect(canListParents('users', 'name', ['id'], columns)).toBe(true);
        expect(canListParents('users', 'name', ['id', 'code'], columns)).toBe(true);
    });

    it('refuses unsafe GraphQL names', () => {
        expect(canListParents('users) { injected', 'name', ['id'], columns)).toBe(false);
        expect(canListParents('users', 'name) { injected', ['id'], columns)).toBe(false);
        expect(canListParents('users', 'name', ['id', 'code) { x'], columns)).toBe(false);
    });

    it('refuses columns absent from the parent table, no key columns, or no table', () => {
        expect(canListParents('users', 'missing', ['id'], columns)).toBe(false);
        expect(canListParents('users', 'name', ['id', 'missing'], columns)).toBe(false);
        expect(canListParents('users', 'name', [], columns)).toBe(false);
        expect(canListParents('users', 'name', ['id'], undefined)).toBe(false);
    });
});

describe('fkTupleFor', () => {
    it('pairs each source column with the parent key part in FK order, values untouched', () => {
        expect(fkTupleFor({ label: 'A', k0: 7, k1: '9007199254740993' }, ['tenant_id', 'order_id']))
            .toEqual([['tenant_id', 7], ['order_id', '9007199254740993']]);
    });

    it('yields no tuple for a parent with a NULL or missing key part', () => {
        expect(fkTupleFor({ label: 'A', k0: 7, k1: null }, ['tenant_id', 'order_id'])).toBeNull();
        expect(fkTupleFor({ label: 'A', k0: 7 }, ['tenant_id', 'order_id'])).toBeNull();
    });
});
