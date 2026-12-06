import { describe, it, expect } from 'vitest';
import { detailRegionFlex, selectedRowIn } from './data-panel';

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

// #91's sibling: the selection kept only a row id. Clicking an order's
// customer cell selected order 500001 and then opened the customer table,
// whose detail panel looked up CUSTOMER 500001 ("No results").
describe('selectedRowIn', () => {
    it('is the selected row for the table it was made in', () => {
        expect(selectedRowIn({ table: 'tblOrderHdr', rowId: '500001' }, 'tblOrderHdr')).toBe('500001');
    });

    it('is nothing once the view moves to another table', () => {
        expect(selectedRowIn({ table: 'tblOrderHdr', rowId: '500001' }, 'tblCustomer')).toBeNull();
    });

    it('is nothing with no selection', () => {
        expect(selectedRowIn(null, 'tblCustomer')).toBeNull();
    });
});
