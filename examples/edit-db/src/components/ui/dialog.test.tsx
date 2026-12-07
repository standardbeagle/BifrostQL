// @vitest-environment jsdom
/**
 * UI-055: closing a dialog must put focus back where the user was. Radix
 * returns focus to the element focused at open, but when that element is gone
 * (a hover Edit button that unmounted, a deleted row) focus fell to <body>.
 */
import { useState } from 'react';
import { describe, it, expect } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { Dialog, DialogContent, DialogTitle, DialogDescription } from './dialog';

function Harness({ dropOpener }: { dropOpener: boolean }) {
    const [open, setOpen] = useState(false);
    const [openerShown, setOpenerShown] = useState(true);
    return (
        <main tabIndex={-1} data-dialog-focus-fallback>
            {openerShown && (
                <button
                    type="button"
                    onClick={() => {
                        setOpen(true);
                        if (dropOpener) setOpenerShown(false);
                    }}
                >
                    Open
                </button>
            )}
            <Dialog open={open} onOpenChange={setOpen}>
                <DialogContent>
                    <DialogTitle>Edit row</DialogTitle>
                    <DialogDescription>Change the values.</DialogDescription>
                </DialogContent>
            </Dialog>
        </main>
    );
}

async function openThenEscape() {
    const opener = screen.getByRole('button', { name: 'Open' });
    opener.focus();
    fireEvent.click(opener);
    const dialog = await screen.findByRole('dialog');
    await act(async () => {
        fireEvent.keyDown(dialog, { key: 'Escape' });
    });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
}

function TwoRegions() {
    const [open, setOpen] = useState(true);
    return (
        <>
            <div hidden>
                <main tabIndex={-1} data-dialog-focus-fallback aria-label="Hidden pane" />
            </div>
            <main tabIndex={-1} data-dialog-focus-fallback aria-label="Shown pane">
                <Dialog open={open} onOpenChange={setOpen}>
                    <DialogContent>
                        <DialogTitle>Delete report?</DialogTitle>
                        <DialogDescription>This cannot be undone.</DialogDescription>
                    </DialogContent>
                </Dialog>
            </main>
        </>
    );
}

describe('DialogContent focus return', () => {
    it('skips a fallback region inside a hidden pane', async () => {
        // The desktop shell keeps panes mounted but hidden; the first fallback
        // in the document can be a hidden pane's, which cannot hold focus.
        render(<TwoRegions />);
        const dialog = await screen.findByRole('dialog');
        await act(async () => {
            fireEvent.keyDown(dialog, { key: 'Escape' });
        });
        await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
        await waitFor(() => expect(document.activeElement?.getAttribute('aria-label')).toBe('Shown pane'));
    });

    it('returns focus to the opener when it is still there', async () => {
        render(<Harness dropOpener={false} />);
        await openThenEscape();
        await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Open' })));
    });

    it('falls back to the focus-fallback region, not <body>, when the opener is gone', async () => {
        render(<Harness dropOpener />);
        await openThenEscape();
        await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('main')));
    });
});
