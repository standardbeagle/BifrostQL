import type { PkFilter } from './row-id';

/** Values long enough to be prose rather than a name are not identifying. */
const MAX_DESCRIPTOR_LENGTH = 40;

export interface DeleteSummary {
    /** One human-readable line per row, capped at `maxLabels`. */
    labels: string[];
    /** Rows beyond the cap, for an "and N more" line. */
    remaining: number;
}

const matchesPk = (row: Record<string, unknown>, pk: PkFilter) =>
    Object.entries(pk).every(([column, value]) => String(row[column]) === String(value));

/**
 * Picks the columns that say *which* record this is. A short non-empty string
 * that is not part of the key identifies a row to a person — a name, a number,
 * a location. Long values are prose (notes, descriptions) and identify nothing
 * at a glance, so they are skipped.
 */
const descriptorsOf = (row: Record<string, unknown>, pk: PkFilter, limit: number) =>
    Object.entries(row)
        .filter(([column, value]) =>
            !(column in pk) &&
            typeof value === 'string' &&
            value.trim().length > 0 &&
            value.trim().length <= MAX_DESCRIPTOR_LENGTH)
        .slice(0, limit)
        .map(([, value]) => (value as string).trim());

/**
 * Describes the rows a delete confirmation is about, so the dialog can name
 * them instead of asking the reader to trust that the right row was selected.
 *
 * Falls back to the key alone when the row is not on the current page — a
 * confirmation that names the key is still better than one that names nothing.
 */
export function describeDeleteRows(
    pks: readonly PkFilter[],
    rows: readonly Record<string, unknown>[],
    options: { maxLabels?: number; maxDescriptors?: number } = {},
): DeleteSummary {
    const { maxLabels = 5, maxDescriptors = 2 } = options;

    const labels = pks.slice(0, maxLabels).map((pk) => {
        const key = Object.values(pk).map(String).join(', ');
        const row = rows.find((candidate) => matchesPk(candidate, pk));
        if (!row) return key;
        const descriptors = descriptorsOf(row, pk, maxDescriptors);
        return descriptors.length > 0 ? `${key} — ${descriptors.join(' ')}` : key;
    });

    return { labels, remaining: Math.max(0, pks.length - labels.length) };
}

/**
 * The `_dbSchema` read of each child link's ON DELETE rule, sent when a delete
 * confirm opens. Its own request, so a server older than `onDelete` fails only
 * this read and the confirm keeps its counts with the neutral sentence.
 */
export const DELETE_RULES_QUERY =
    'query DeleteRules($table: String!) { _dbSchema(graphQlName: $table) { multiJoins { fieldName onDelete } } }';

/** What a delete does to the rows that link to the deleted row, by the foreign key's ON DELETE rule. */
export type DependentEffect = 'deleted' | 'unlinked' | 'reset' | 'refused' | 'unknown';

/**
 * The effect of a `_dbSchema` `onDelete` rule (CASCADE, SET NULL, SET DEFAULT,
 * RESTRICT, NO ACTION). Anything else, or no rule (an older server, a key
 * declared in metadata), is `unknown`: the confirm then says the database
 * decides, as it did before the rule was published.
 */
export function dependentEffect(rule: string | null | undefined): DependentEffect {
    switch (rule) {
        case 'CASCADE': return 'deleted';
        case 'SET NULL': return 'unlinked';
        case 'SET DEFAULT': return 'reset';
        case 'RESTRICT':
        case 'NO ACTION': return 'refused';
        default: return 'unknown';
    }
}

/** The words after "4 Orders" in the confirm's list; empty for `unknown`. */
export function dependentEffectText(effect: DependentEffect): string {
    switch (effect) {
        case 'deleted': return 'will be deleted too';
        case 'unlinked': return 'will be unlinked (their link set to empty)';
        case 'reset': return 'will be relinked to their default';
        case 'refused': return 'still link to it, so the database will refuse this delete';
        default: return '';
    }
}
