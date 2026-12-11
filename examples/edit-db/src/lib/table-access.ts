import type { Table } from '../types/schema';

/** The table writes the editor gates, in the order a sentence names them. */
export type TableWrite = 'create' | 'update' | 'delete';

/**
 * What the signed-in caller may write on one table, and the words that say why
 * a control is missing or disabled.
 *
 * The server publishes `_dbSchema.allowedActions` per caller: the table policy,
 * narrowed by the grants of the database login the server connects with (a
 * SELECT-only login gets `["read"]`). This is presentation only. The server
 * and the database still refuse a write the caller cannot make.
 */
export interface TableWriteAccess {
    canCreate: boolean;
    canUpdate: boolean;
    canDelete: boolean;
    /** No write at all. */
    readOnly: boolean;
    /**
     * The table-level notice ("Read-only: ...", "Limited: ..."), or null when
     * every write the table supports is allowed.
     */
    notice: string | null;
    /** Why a disabled control does nothing, per write; null when allowed. */
    reason: Record<TableWrite, string | null>;
}

const REASONS: Record<TableWrite, string> = {
    create: "Your login can't add rows to this table.",
    update: "Your login can't edit rows in this table.",
    delete: "Your login can't delete rows from this table.",
};

const VERBS: Record<TableWrite, string> = { create: 'add', update: 'edit', delete: 'delete' };

/** "add", "add or edit", "add, edit or delete". */
function joinVerbs(writes: TableWrite[]): string {
    const verbs = writes.map((w) => VERBS[w]);
    return verbs.length <= 1 ? verbs.join('') : `${verbs.slice(0, -1).join(', ')} or ${verbs[verbs.length - 1]}`;
}

/** The notice a table with no primary key carries: why its rows have no Edit or Delete. */
export const KEYLESS_NOTICE = 'No primary key: rows can be added here, but not edited or deleted, because nothing identifies one row.';
const KEYLESS_READ_ONLY_NOTICE = "No primary key, and your login can't add rows: this table is read-only here.";

/**
 * The caller's write access to `table`. A server that predates
 * `allowedActions` (or a hand-built table without it) allows every write.
 * A table with no key (`isEditable: false`) takes no edit or delete: nothing
 * addresses one row. It still takes an insert, which needs no key, and says
 * so: it was silently read-only, Add hidden too (H-32).
 */
export function tableWriteAccess(table: Pick<Table, 'isEditable'> & { allowedActions?: readonly string[] | null }): TableWriteAccess {
    const allowed = table.allowedActions;
    const granted = (write: TableWrite) => !allowed || allowed.includes(write);
    const keyed = table.isEditable !== false;
    const denied = (['create', 'update', 'delete'] as const).filter((w) => !granted(w));
    const reason = {
        create: granted('create') ? null : REASONS.create,
        update: granted('update') ? null : REASONS.update,
        delete: granted('delete') ? null : REASONS.delete,
    };
    const readOnly = denied.length === 3;
    const notice = !keyed
        ? (granted('create') ? KEYLESS_NOTICE : KEYLESS_READ_ONLY_NOTICE)
        : denied.length === 0
            ? null
            : readOnly
                ? "Read-only: your login can't change this table."
                : `Limited: your login can't ${joinVerbs(denied)} rows in this table.`;
    return {
        canCreate: granted('create'),
        canUpdate: keyed && granted('update'),
        canDelete: keyed && granted('delete'),
        readOnly: readOnly || (!keyed && !granted('create')),
        notice,
        reason,
    };
}
