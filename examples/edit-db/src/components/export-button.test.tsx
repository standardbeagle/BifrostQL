import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import React from 'react';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { ExportButton } from './export-button';
import * as exportLib from '../lib/export';
import { ToastProvider } from '../hooks/useToast';
import { EditorConfigProvider } from '../hooks/useEditorConfig';
import type { ExportResult, RunExportOptions } from '../lib/export';

// Render the Radix dropdown inline (no portal/pointer-capture) so the CSV/JSON
// items are directly clickable under jsdom — the same approach the other
// component tests take for this menu.
vi.mock('./ui/dropdown-menu', () => ({
    DropdownMenu: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
    DropdownMenuTrigger: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
    DropdownMenuContent: ({ children }: { children: React.ReactNode }) => <div>{children}</div>,
    DropdownMenuItem: ({ children, onClick }: { children: React.ReactNode; onClick?: () => void }) => (
        <button type="button" onClick={onClick}>{children}</button>
    ),
}));

function renderButton(props: Parameters<typeof ExportButton>[0]) {
    return render(
        <ToastProvider>
            <ExportButton {...props} />
        </ToastProvider>,
    );
}

describe('ExportButton', () => {
    beforeEach(() => {
        // downloadTextFile touches the DOM/URL; stub it so we can assert on calls.
        vi.spyOn(exportLib, 'downloadTextFile').mockImplementation(() => {});
    });
    afterEach(() => {
        vi.restoreAllMocks();
    });

    it('runs the export and downloads a file when a format is chosen', async () => {
        const result: ExportResult = {
            content: 'a\r\n1',
            rowCount: 1,
            total: 1,
            truncated: false,
        };
        const exportRows = vi.fn(async () => result);
        renderButton({ exportRows, total: 1, tableName: 'users' });

        fireEvent.click(screen.getByRole('button', { name: /export/i }));
        fireEvent.click(await screen.findByText('CSV'));

        await waitFor(() =>
            expect(exportLib.downloadTextFile).toHaveBeenCalledWith(
                'a\r\n1',
                'users-export.csv',
                expect.stringContaining('text/csv'),
            ),
        );
        expect(exportRows).toHaveBeenCalledWith(
            expect.objectContaining({ format: 'csv' }),
        );
    });

    // UI-040: the above-cap confirmation was window.confirm. It is an in-app
    // dialog now, and the browser's confirm is never called.
    it('confirms above the row cap in an in-app dialog and aborts on decline', async () => {
        const exportRows = vi.fn(async () => null);
        const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(true);
        renderButton({ exportRows, total: 5, tableName: 'big', rowCap: 2 });

        fireEvent.click(screen.getByRole('button', { name: /export/i }));
        fireEvent.click(await screen.findByText('CSV'));

        const dialog = await screen.findByRole('dialog', { name: 'Export the first rows only?' });
        expect(dialog.textContent).toContain('This export has 5 rows, over the 2 row limit.');
        fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

        await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
        // Declining must not start the export or download anything.
        expect(exportRows).not.toHaveBeenCalled();
        expect(exportLib.downloadTextFile).not.toHaveBeenCalled();
        expect(confirmSpy).not.toHaveBeenCalled();
    });

    it('runs the capped export once the dialog is confirmed', async () => {
        const exportRows = vi.fn(async () => ({ content: 'a', rowCount: 2, total: 5, truncated: true }));
        renderButton({ exportRows, total: 5, tableName: 'big', rowCap: 2 });

        fireEvent.click(screen.getByRole('button', { name: /export/i }));
        fireEvent.click(await screen.findByText('JSON'));
        fireEvent.click(await screen.findByRole('button', { name: 'Export 2 rows' }));

        await waitFor(() => expect(exportRows).toHaveBeenCalledWith(expect.objectContaining({ format: 'json', rowCap: 2 })));
    });

    it('cancels a running export and downloads no file', async () => {
        // A runner that rejects with an AbortError once its signal fires — mirrors
        // exportAllRows' fail-safe cancel.
        const exportRows = vi.fn(
            (options: RunExportOptions) =>
                new Promise<ExportResult | null>((_resolve, reject) => {
                    options.signal?.addEventListener('abort', () =>
                        reject(new DOMException('Export cancelled', 'AbortError')),
                    );
                }),
        );
        renderButton({ exportRows, total: 10, tableName: 'users' });

        fireEvent.click(screen.getByRole('button', { name: /export/i }));
        fireEvent.click(await screen.findByText('JSON'));

        // While running, the control swaps to Cancel.
        const cancelBtn = await screen.findByRole('button', { name: /cancel/i });
        fireEvent.click(cancelBtn);

        // Cancelled: the control returns to the idle state (getByRole throws if
        // the Export trigger is absent) and no file was written.
        await waitFor(() =>
            expect(screen.getByRole('button', { name: /export/i })).toBeTruthy(),
        );
        expect(exportLib.downloadTextFile).not.toHaveBeenCalled();
    });
});

describe('ExportButton unmount', () => {
    beforeEach(() => {
        vi.spyOn(exportLib, 'downloadTextFile').mockImplementation(() => {});
    });
    afterEach(() => {
        vi.restoreAllMocks();
    });

    it('aborts an in-flight export when the component unmounts', async () => {
        // Only the user's Cancel click used to abort. Navigating away mid-export
        // left the paging loop running against a dead component, still fetching up
        // to rowCap rows and calling setState on an unmounted tree.
        let captured: AbortSignal | undefined;
        const exportRows = vi.fn(
            (options: RunExportOptions) =>
                new Promise<ExportResult | null>(() => {
                    captured = options.signal;
                }),
        );

        const { unmount } = renderButton({ exportRows, total: 10, tableName: 'docs' });
        fireEvent.click(screen.getByText('CSV'));
        await waitFor(() => expect(captured).toBeDefined());
        expect(captured!.aborted).toBe(false);

        unmount();
        expect(captured!.aborted).toBe(true);
    });
});

describe('host saveFile routing', () => {
    it('routes the finished export through the host saver instead of the DOM anchor', async () => {
        const saveFile = vi.fn(async (_file: { filename: string; content: string; mime: string }) => undefined);
        const exportRows = vi.fn(async () => ({ content: 'a,b\n1,2\n', rowCount: 1, total: 1, truncated: false }));
        const anchorClick = vi.spyOn(HTMLAnchorElement.prototype, 'click');

        render(
            <EditorConfigProvider config={{ showStats: false, saveFile }}>
                <ToastProvider>
                    <ExportButton exportRows={exportRows} total={1} tableName="users" />
                </ToastProvider>
            </EditorConfigProvider>,
        );
        fireEvent.click(screen.getByRole('button', { name: /Export/ }));
        fireEvent.click(screen.getByText('CSV'));

        await waitFor(() => expect(saveFile).toHaveBeenCalledTimes(1));
        expect(saveFile.mock.calls[0][0]).toMatchObject({
            filename: 'users-export.csv',
            mime: expect.stringContaining('text/csv'),
        });
        expect(anchorClick).not.toHaveBeenCalled();
        anchorClick.mockRestore();
    });
});
