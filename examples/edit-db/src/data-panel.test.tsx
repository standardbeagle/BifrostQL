import { describe, it, expect } from 'vitest';
import { detailRegionFlex } from './data-panel';

// 427667dd's sibling: collapsing the detail panel unmounted its body but the
// region kept its fixed split height, so the grid never got the space back.
// jsdom has no layout; this pins the basis the region is given.
describe('detailRegionFlex', () => {
    it('sizes a collapsed detail panel to its header', () => {
        expect(detailRegionFlex(true, 300)).toBe('0 0 auto');
    });

    it('keeps the split height while expanded', () => {
        expect(detailRegionFlex(false, 300)).toBe('0 0 300px');
    });
});
