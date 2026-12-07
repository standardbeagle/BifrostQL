import { describe, it, expect, vi } from 'vitest';
import { render } from '@testing-library/react';
import { UnsavedEditsProvider, useReportUnsavedEdits } from './useUnsavedEdits';

function Grid({ dirty }: { dirty: boolean }) {
    useReportUnsavedEdits(dirty);
    return null;
}

function Tree({ onChange, a, b }: { onChange: (dirty: boolean) => void; a: boolean | null; b: boolean }) {
    return (
        <UnsavedEditsProvider onChange={onChange}>
            {a !== null && <Grid dirty={a} />}
            <Grid dirty={b} />
        </UnsavedEditsProvider>
    );
}

describe('UnsavedEditsProvider', () => {
    it('combines every grid (a table and its detail panel) into one flag, reported on change only', () => {
        const onChange = vi.fn();
        const { rerender } = render(<Tree onChange={onChange} a={false} b={false} />);
        expect(onChange).not.toHaveBeenCalled();
        rerender(<Tree onChange={onChange} a b={false} />);
        rerender(<Tree onChange={onChange} a b />);
        expect(onChange.mock.calls).toEqual([[true]]);
        rerender(<Tree onChange={onChange} a={false} b />);
        expect(onChange.mock.calls).toEqual([[true]]);
        rerender(<Tree onChange={onChange} a={false} b={false} />);
        expect(onChange.mock.calls).toEqual([[true], [false]]);
    });

    it('a dirty grid that unmounts withdraws its report', () => {
        const onChange = vi.fn();
        const { rerender } = render(<Tree onChange={onChange} a b={false} />);
        rerender(<Tree onChange={onChange} a={null} b={false} />);
        expect(onChange.mock.calls).toEqual([[true], [false]]);
    });

    it('is a no-op without a provider', () => {
        expect(() => render(<Grid dirty />)).not.toThrow();
    });
});
