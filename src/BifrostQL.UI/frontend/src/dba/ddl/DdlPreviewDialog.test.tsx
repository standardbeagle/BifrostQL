// @vitest-environment jsdom
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DbaDdlPreviewResponse } from '../types';

const apply = vi.fn();
vi.mock('../dba-bridge', () => ({ dbaDdlApply: (...args: unknown[]) => apply(...args) }));

const { DdlPreviewDialog } = await import('./DdlPreviewDialog');

const preview = (over: Partial<DbaDdlPreviewResponse> = {}): DbaDdlPreviewResponse => ({
  previewToken: 'tok_1',
  statements: ['CREATE INDEX "ix_orders_status" ON "orders" ("status")'],
  runsInTransaction: true,
  warnings: ['Building this index locks the table for writes.'],
  canApply: true,
  cannotApplyReason: null,
  estimate: { sizeBytes: 2048, buildClass: 'seconds' },
  ...over,
});

// Braces: a function returned from beforeEach is run as its teardown, and mockReset returns the mock.
beforeEach(() => { apply.mockReset(); });
afterEach(cleanup);

describe('DdlPreviewDialog', () => {
  it('shows the statements verbatim with the warnings, and names the action on the confirm button', () => {
    render(<DdlPreviewDialog preview={preview()} actionLabel="Create index" onClose={() => {}} />);
    const dialog = screen.getByRole('dialog');
    expect(screen.getByLabelText('Statements to run').textContent).toBe('CREATE INDEX "ix_orders_status" ON "orders" ("status");');
    expect(dialog.textContent).toContain('Building this index locks the table for writes.');
    expect(screen.getByRole('button', { name: 'Create index' })).toBeTruthy();
  });

  it('applies by token only, then closes and reports the result', async () => {
    apply.mockResolvedValue({ elapsedMs: 12, messages: [], leftInvalid: null });
    const onClose = vi.fn();
    const onApplied = vi.fn();
    render(<DdlPreviewDialog preview={preview()} actionLabel="Create index" onClose={onClose} onApplied={onApplied} />);
    fireEvent.click(screen.getByRole('button', { name: 'Create index' }));
    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(apply).toHaveBeenCalledWith({ previewToken: 'tok_1' });
    expect(onApplied).toHaveBeenCalledWith({ elapsedMs: 12, messages: [], leftInvalid: null });
  });

  it('keeps Apply focusable but aria-disabled, described by the reason, when the login cannot apply', () => {
    render(
      <DdlPreviewDialog
        preview={preview({ canApply: false, cannotApplyReason: 'This database is open read-only.' })}
        actionLabel="Rebuild 3 indexes"
        onClose={() => {}}
      />,
    );
    const confirm = screen.getByRole('button', { name: 'Rebuild 3 indexes' });
    expect(confirm.getAttribute('aria-disabled')).toBe('true');
    expect(confirm.hasAttribute('disabled')).toBe(false);
    const reasonId = confirm.getAttribute('aria-describedby');
    expect(reasonId && document.getElementById(reasonId)?.textContent).toBe('This database is open read-only.');
    fireEvent.click(confirm);
    expect(apply).not.toHaveBeenCalled();
    // The DDL stays readable for a read-only user.
    expect(screen.getByLabelText('Statements to run').textContent).toContain('CREATE INDEX');
  });

  it('traps focus inside the dialog', async () => {
    render(
      <>
        <button type="button">outside</button>
        <DdlPreviewDialog preview={preview()} actionLabel="Create index" onClose={() => {}} />
      </>,
    );
    const dialog = screen.getByRole('dialog');
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true));
    // Focus sent outside comes back, and the page behind is hidden from assistive technology.
    const outside = screen.getByText('outside', { selector: 'button' });
    outside.focus();
    expect(dialog.contains(document.activeElement)).toBe(true);
    expect(outside.closest('[aria-hidden="true"]')).not.toBeNull();
  });

  it('shows a failed apply as an error and stays open', async () => {
    apply.mockImplementation(() => Promise.reject(new Error('permission denied for table orders')));
    const onClose = vi.fn();
    render(<DdlPreviewDialog preview={preview()} actionLabel="Create index" onClose={onClose} />);
    fireEvent.click(screen.getByRole('button', { name: 'Create index' }));
    // Let the rejected apply settle inside act, so the error state renders before the query.
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 0)); });
    expect(screen.getByRole('alert').textContent).toContain('permission denied');
    expect(onClose).not.toHaveBeenCalled();
  });
});
