// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { useRef } from 'react';
import { useToastClearance } from '@standardbeagle/edit-db';
import { ShellNotice } from './ShellNotice';

afterEach(cleanup);

// R2-18 sibling: the shell notice (Copy DDL, native saves) was fixed at
// bottom 16 px, over the data grid's pager, like the editor's toasts were.
function Pager({ top }: { top: number }) {
  const ref = useRef<HTMLDivElement>(null);
  useToastClearance(ref);
  return <div ref={ref} data-top={top} />;
}

describe('ShellNotice', () => {
  it('sits above a mounted grid pager in another tree, and in the corner without one', () => {
    const rect = vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
      const top = Number(this.dataset.top ?? 0);
      return { top, bottom: top + 40, left: 0, right: 100, width: 100, height: 40, x: 0, y: top, toJSON: () => ({}) } as DOMRect;
    });
    try {
      // The pager is inside the editor, apart from the shell's notice.
      const pager = render(<Pager top={window.innerHeight - 40} />);
      render(<ShellNotice message="CREATE TABLE for orders copied to the clipboard" />);
      expect(screen.getByTestId('shell-notice').style.bottom).toBe('48px');
      pager.unmount();
      expect(screen.getByTestId('shell-notice').style.bottom).toBe('16px');
    } finally {
      rect.mockRestore();
    }
  });
});
