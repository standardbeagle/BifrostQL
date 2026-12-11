import { describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { TextFilter } from './text-filter';
import { NumberFilter } from './number-filter';
import { DateFilter } from './date-filter';
import { BooleanFilter } from './boolean-filter';
import {
    DATE_OPERATOR_LABELS,
    NUMBER_OPERATOR_LABELS,
    TEXT_OPERATOR_LABELS,
    nullCheckFilter,
    operatorPhrase,
    pickerOperatorOf,
    pickerOperators,
} from '@/lib/filter-operators';

// The bughunt lead: the column filters offered "Is null" and no "Is not null",
// though `_null: false` was already sent, kept in the URL and read by the chips.
function fakeColumn(paramType: string, operators: string[], initial?: unknown) {
    let value = initial;
    return {
        id: 'due_on',
        columnDef: { meta: { paramType, filterOperators: operators } },
        getFilterValue: () => value,
        setFilterValue: vi.fn((v: unknown) => { value = v; }),
    };
}

describe('the "Is not null" picker operator', () => {
    it('follows "Is null" in every operator list that has it', () => {
        expect(pickerOperators(['_eq', '_neq', '_null'], TEXT_OPERATOR_LABELS)).toEqual(['_eq', '_neq', '_null', '_not_null']);
        expect(pickerOperators(['_eq', '_between', '_null'], NUMBER_OPERATOR_LABELS)).toEqual(['_eq', '_between', '_null', '_not_null']);
        expect(pickerOperators(['_eq', '_null'], DATE_OPERATOR_LABELS)).toEqual(['_eq', '_null', '_not_null']);
        // A column whose filter type has no _null gets neither.
        expect(pickerOperators(['_eq', '_gt'], NUMBER_OPERATOR_LABELS)).toEqual(['_eq', '_gt']);
    });

    it('is stored as _null: false, and read back from it', () => {
        expect(nullCheckFilter('_not_null')).toEqual({ operator: '_null', value: false });
        expect(nullCheckFilter('_null')).toEqual({ operator: '_null', value: true });
        expect(pickerOperatorOf({ operator: '_null', value: false }, '_eq')).toBe('_not_null');
        expect(pickerOperatorOf({ operator: '_null', value: true }, '_eq')).toBe('_null');
        expect(pickerOperatorOf(undefined, '_eq')).toBe('_eq');
        expect(operatorPhrase('_null', 'DateTime', { value: false })).toBe('is not null');
    });

    it.each([
        ['text', TextFilter, 'String', ['_contains', '_eq', '_null']],
        ['number', NumberFilter, 'Int', ['_eq', '_gt', '_null']],
        ['date', DateFilter, 'DateTime', ['_eq', '_gt', '_null']],
    ] as const)('the %s filter shows an "is not null" filter as such, with no value box', (_kind, Filter, paramType, operators) => {
        const column = fakeColumn(paramType, [...operators], { operator: '_null', value: false });
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        render(<Filter column={column as any} />);
        expect(screen.getByRole('combobox', { name: 'Filter operator' })).toHaveTextContent('Is not null');
        expect(screen.queryByRole('textbox', { name: 'Filter value' })).toBeNull();
    });

    it('the boolean filter shows an "is not null" filter as such', () => {
        const column = fakeColumn('Boolean', ['_eq', '_null'], { operator: '_null', value: false });
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        render(<BooleanFilter column={column as any} />);
        expect(screen.getByRole('combobox', { name: 'Filter value' })).toHaveTextContent('Is not null');
    });
});
