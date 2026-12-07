// @vitest-environment jsdom
import { useState } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { PaneDeck, usePaneReturn } from './PaneDeck';

afterEach(cleanup);

/**
 * UI-033/034: the shell rendered only the active pane, so a pane switch
 * unmounted the SQL console and the query builder and their work went with
 * them. The deck keeps every shown pane mounted. The "typed" text below stands
 * in for any pane-local state (SQL text, a design): it lives in the pane's own
 * useState, exactly where the real panes keep theirs.
 */
function Draft({ name }: { name: string }) {
  const [text, setText] = useState('');
  return <input aria-label={`${name} draft`} value={text} onChange={(e) => setText(e.target.value)} />;
}

function Shell({ onReturn }: { onReturn?: () => void }) {
  const [active, setActive] = useState<'sql' | 'builder'>('sql');
  return <>
    <button type="button" onClick={() => setActive('sql')}>SQL</button>
    <button type="button" onClick={() => setActive('builder')}>Builder</button>
    <PaneDeck active={active} render={(pane) => pane === 'sql' ? <SqlLike onReturn={onReturn} /> : <Draft name="builder" />} />
  </>;
}

function SqlLike({ onReturn }: { onReturn?: () => void }) {
  usePaneReturn(() => onReturn?.());
  return <Draft name="sql" />;
}

describe('PaneDeck', () => {
  it('keeps a pane\'s state when another pane is shown and it comes back', () => {
    render(<Shell />);
    fireEvent.change(screen.getByLabelText('sql draft'), { target: { value: 'SELECT 1' } });

    fireEvent.click(screen.getByText('Builder'));
    fireEvent.change(screen.getByLabelText('builder draft'), { target: { value: 'orders' } });
    fireEvent.click(screen.getByText('SQL'));

    expect(screen.getByLabelText<HTMLInputElement>('sql draft').value).toBe('SELECT 1');
    fireEvent.click(screen.getByText('Builder'));
    expect(screen.getByLabelText<HTMLInputElement>('builder draft').value).toBe('orders');
  });

  it('hides the panes that are not in front and never mounts one not shown yet', () => {
    const { container } = render(<Shell />);
    expect(container.querySelectorAll('.bifrost-pane-slot')).toHaveLength(1);

    fireEvent.click(screen.getByText('Builder'));

    const slots = [...container.querySelectorAll<HTMLElement>('.bifrost-pane-slot')];
    expect(slots.map((slot) => [slot.dataset.pane, slot.hidden])).toEqual([['sql', true], ['builder', false]]);
  });

  it('tells a pane when it returns to the front, not when it first mounts', () => {
    const onReturn = vi.fn();
    render(<Shell onReturn={onReturn} />);
    expect(onReturn).not.toHaveBeenCalled();

    act(() => { fireEvent.click(screen.getByText('Builder')); });
    expect(onReturn).not.toHaveBeenCalled();
    act(() => { fireEvent.click(screen.getByText('SQL')); });
    expect(onReturn).toHaveBeenCalledTimes(1);
  });
});
