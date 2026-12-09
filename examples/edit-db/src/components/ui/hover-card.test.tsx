import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { HoverCard, HoverCardContent, HoverCardTrigger } from './hover-card';

// T-04, for every card on the shared wrapper (FK previews, child-count chips):
// a press on the trigger closes the card and keeps it shut until the pointer
// leaves and comes back. A card whose trigger only shows it opts out.
const card = () => document.querySelector('[data-slot="hover-card-content"]');
const wait = (ms: number) => act(() => { vi.advanceTimersByTime(ms); });
const enter = (el: Element) => {
    fireEvent.pointerEnter(el, { pointerType: 'mouse' });
    fireEvent.pointerMove(el, { pointerType: 'mouse' });
};
const press = (el: Element) => {
    fireEvent.pointerDown(el, { pointerType: 'mouse' });
    act(() => (el as HTMLElement).focus());
    fireEvent.pointerUp(el, { pointerType: 'mouse' });
    fireEvent.click(el);
};

function Card({ dismissOnPress }: { dismissOnPress?: boolean }) {
    return (
        <HoverCard openDelay={300} closeDelay={100} dismissOnPress={dismissOnPress}>
            <HoverCardTrigger asChild>
                <button type="button">Trigger</button>
            </HoverCardTrigger>
            <HoverCardContent>Preview</HoverCardContent>
        </HoverCard>
    );
}

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe('HoverCard press', () => {
    it('a press before the open delay keeps the card shut', () => {
        render(<Card />);
        const trigger = screen.getByRole('button', { name: 'Trigger' });
        enter(trigger);
        wait(100);
        press(trigger);
        wait(1000);
        expect(card()).toBeNull();
    });

    it('dismissOnPress={false} still opens after a press', () => {
        // Control: the same press, on a card that opted out.
        render(<Card dismissOnPress={false} />);
        const trigger = screen.getByRole('button', { name: 'Trigger' });
        enter(trigger);
        wait(100);
        press(trigger);
        wait(1000);
        expect(card()).not.toBeNull();
    });
});
