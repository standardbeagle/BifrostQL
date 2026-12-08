import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { renderHook, act } from '@testing-library/react';
import { useGridCopy } from './useGridCopy';

const row = { id: 7, name: 'Ann' };

describe('useGridCopy row copy', () => {
    let writeText: ReturnType<typeof vi.fn>;
    beforeEach(() => {
        writeText = vi.fn().mockResolvedValue(undefined);
        Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    });
    afterEach(() => {
        Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true });
    });

    function setup(rowText: (r: Record<string, unknown>, f: string) => Promise<string>) {
        const announce = vi.fn();
        const { result } = renderHook(() => useGridCopy({
            rowOf: (id) => (id === '7' ? row : undefined),
            schemaColumnOf: () => undefined,
            announce,
            rowText,
        }));
        return { copyRow: result.current.copyRow, announce };
    }

    it('copies the text for the format and announces it', async () => {
        const rowText = vi.fn().mockResolvedValue('{"id":7}');
        const { copyRow, announce } = setup(rowText);
        await act(() => copyRow('7', 'json'));
        expect(rowText).toHaveBeenCalledWith(row, 'json');
        expect(writeText).toHaveBeenCalledWith('{"id":7}');
        expect(announce).toHaveBeenCalledWith('Copied row as JSON');
    });

    it('reports why the text could not be made, and writes nothing', async () => {
        const { copyRow, announce } = setup(() => Promise.reject(new Error('The row no longer exists.')));
        await act(() => copyRow('7', 'insert'));
        expect(writeText).not.toHaveBeenCalled();
        expect(announce).toHaveBeenCalledWith('Copy failed: The row no longer exists.');
    });

    it('reports a refused clipboard', async () => {
        writeText.mockRejectedValue(new Error('denied'));
        const exec = vi.fn().mockReturnValue(false);
        Object.defineProperty(document, 'execCommand', { value: exec, configurable: true });
        const { copyRow, announce } = setup(() => Promise.resolve('x'));
        await act(() => copyRow('7', 'tsv'));
        expect(announce).toHaveBeenCalledWith('Copy failed: the clipboard is not available.');
    });
});
