// @vitest-environment jsdom
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { createUnsavedWorkStore, useReportUnsavedWork, UnsavedWorkProvider, type UnsavedWorkStore } from './unsaved-work';

function Reporter({ label, dirty }: { label: string; dirty: boolean }) {
  useReportUnsavedWork(label, dirty);
  return null;
}

function Tree({ store, a, b }: { store: UnsavedWorkStore; a: boolean | null; b: boolean }) {
  return (
    <UnsavedWorkProvider store={store}>
      {a !== null && <Reporter label="SQL console text" dirty={a} />}
      <Reporter label="query builder design" dirty={b} />
    </UnsavedWorkProvider>
  );
}

afterEach(cleanup);

describe('unsaved-work seam', () => {
  it('lists dirty reporters, drops clean ones, and withdraws a report on unmount', () => {
    const store = createUnsavedWorkStore();
    const { rerender } = render(<Tree store={store} a={true} b={false} />);
    expect(store.pending()).toEqual(['SQL console text']);

    rerender(<Tree store={store} a={true} b={true} />);
    expect(store.pending()).toEqual(['SQL console text', 'query builder design']);

    rerender(<Tree store={store} a={null} b={true} />);
    expect(store.pending()).toEqual(['query builder design']);

    rerender(<Tree store={store} a={null} b={false} />);
    expect(store.pending()).toEqual([]);
  });

  it('lists a label once when two reporters share it', () => {
    const store = createUnsavedWorkStore();
    render(
      <UnsavedWorkProvider store={store}>
        <Reporter label="staged grid edits" dirty />
        <Reporter label="staged grid edits" dirty />
      </UnsavedWorkProvider>,
    );
    expect(store.pending()).toEqual(['staged grid edits']);
  });

  it('is a no-op outside a provider', () => {
    expect(() => render(<Reporter label="x" dirty />)).not.toThrow();
  });
});
