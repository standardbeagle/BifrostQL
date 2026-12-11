import { describe, expect, it } from 'vitest';
import { KEYLESS_NOTICE, tableWriteAccess } from './table-access';

/**
 * G-05: a SELECT-only login was offered Add, Edit and Delete and learned on
 * Save. `_dbSchema.allowedActions` now carries the login's grants; this maps
 * them onto the editor's controls, one write at a time.
 */
describe('tableWriteAccess', () => {
    it('allows every write on a server or fixture without allowedActions', () => {
        const access = tableWriteAccess({ isEditable: true });
        expect([access.canCreate, access.canUpdate, access.canDelete]).toEqual([true, true, true]);
        expect(access.notice).toBeNull();
        expect(access.reason).toEqual({ create: null, update: null, delete: null });
    });

    it('marks a read-only login read-only, with a reason per write', () => {
        const access = tableWriteAccess({ isEditable: true, allowedActions: ['read'] });
        expect([access.canCreate, access.canUpdate, access.canDelete]).toEqual([false, false, false]);
        expect(access.readOnly).toBe(true);
        expect(access.notice).toBe("Read-only: your login can't change this table.");
        expect(access.reason.create).toBe("Your login can't add rows to this table.");
        expect(access.reason.update).toBe("Your login can't edit rows in this table.");
        expect(access.reason.delete).toBe("Your login can't delete rows from this table.");
    });

    it('lets an insert-only login add and nothing else', () => {
        const access = tableWriteAccess({ isEditable: true, allowedActions: ['read', 'create'] });
        expect([access.canCreate, access.canUpdate, access.canDelete]).toEqual([true, false, false]);
        expect(access.readOnly).toBe(false);
        expect(access.notice).toBe("Limited: your login can't edit or delete rows in this table.");
        expect(access.reason.create).toBeNull();
    });

    it('lets an update-without-delete login edit but not delete or add', () => {
        const access = tableWriteAccess({ isEditable: true, allowedActions: ['read', 'update'] });
        expect([access.canCreate, access.canUpdate, access.canDelete]).toEqual([false, true, false]);
        expect(access.notice).toBe("Limited: your login can't add or delete rows in this table.");
    });

    it('names a single missing write on its own', () => {
        const access = tableWriteAccess({ isEditable: true, allowedActions: ['read', 'create', 'update'] });
        expect([access.canCreate, access.canUpdate, access.canDelete]).toEqual([true, true, false]);
        expect(access.notice).toBe("Limited: your login can't delete rows in this table.");
    });

    // H-32: dbo.ImportStaging (no PK) had no Add and nothing said why. An
    // insert needs no key; edit and delete do, and the notice says so.
    it('lets a keyless table take an insert, closes edit and delete, and says why', () => {
        const access = tableWriteAccess({ isEditable: false, allowedActions: ['read', 'create', 'update', 'delete'] });
        expect([access.canCreate, access.canUpdate, access.canDelete]).toEqual([true, false, false]);
        expect(access.readOnly).toBe(false);
        expect(access.notice).toBe(KEYLESS_NOTICE);
    });

    it('calls a keyless table read-only when the login cannot insert either', () => {
        const access = tableWriteAccess({ isEditable: false, allowedActions: ['read'] });
        expect([access.canCreate, access.canUpdate, access.canDelete]).toEqual([false, false, false]);
        expect(access.readOnly).toBe(true);
        expect(access.notice).toMatch(/^No primary key, and your login can't add rows/);
    });
});
