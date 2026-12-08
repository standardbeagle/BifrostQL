import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { NumberFilter } from './number-filter';

// R2-09 sibling: the column's number filter dropped a term that is not a
// number without a word, the box still showing it as if it filtered.
function fakeColumn(paramType: string, initial?: unknown) {
    let value = initial;
    return {
        id: 'price',
        columnDef: { meta: { paramType, filterOperators: ['_eq', '_gt', '_lt'] } },
        getFilterValue: () => value,
        setFilterValue: vi.fn((v: unknown) => { value = v; }),
    };
}

describe('NumberFilter text that is not a number', () => {
    it('says no filter is applied, and removes the old one', () => {
        const column = fakeColumn('Decimal', { operator: '_eq', value: '5.42' });
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        render(<NumberFilter column={column as any} />);
        const box = screen.getByRole('textbox', { name: 'Filter value' });
        fireEvent.change(box, { target: { value: '>100' } });

        expect(column.setFilterValue).toHaveBeenLastCalledWith(undefined);
        expect(screen.getByRole('status')).toHaveTextContent('Not a number, so no filter is applied.');
        expect(box).toHaveAttribute('aria-invalid', 'true');
        expect(box).toHaveAccessibleDescription('Not a number, so no filter is applied.');
    });

    it('says nothing for a number', () => {
        // Control: the hint is for refused text only.
        const column = fakeColumn('Decimal');
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        render(<NumberFilter column={column as any} />);
        const box = screen.getByRole('textbox', { name: 'Filter value' });
        fireEvent.change(box, { target: { value: '100' } });
        expect(screen.queryByRole('status')).toBeNull();
        expect(box).not.toHaveAttribute('aria-invalid');
    });
});
