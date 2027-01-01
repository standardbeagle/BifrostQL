import { describe, it, expect, afterEach } from 'vitest';
import { render, waitFor } from '@testing-library/react';
import { HashPathProvider } from './hash-path-provider';

describe('HashPathProvider', () => {
  afterEach(() => {
    window.history.replaceState(null, '', '/');
  });

  it("keeps the address's table query on load and drops it on a screen change", async () => {
    // Tables write their sort, page and filter into the query; one screen's
    // filter names columns the next screen's table does not have.
    window.history.replaceState(null, '', '/?table_filter=open#/reports/unpaid-dues');
    render(<HashPathProvider>screen</HashPathProvider>);
    expect(window.location.search).toBe('?table_filter=open');

    window.location.hash = '#/plans';

    await waitFor(() => expect(window.location.search).toBe(''));
    expect(window.location.hash).toBe('#/plans');
  });
});
