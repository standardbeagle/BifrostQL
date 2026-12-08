import { baseParamType, isNumericScalar, isStringScalar, parseScalarNumber } from './scalar-types';

/**
 * Which column the header quick-search starts on. The host's configured column
 * for the table wins when it is one of the searchable options; then the table's
 * label column, then its first text column, so a search for a name works out of
 * the box instead of failing on a numeric key (UI-012); then the first option.
 * Returns the option's `value` (the `name,paramType` pair the header keys its
 * picker by).
 */
export function pickDefaultSearchColumn(
    options: ReadonlyArray<{ key: string; value: string }> | undefined,
    configured: string | undefined,
    labelColumn?: string,
): string {
    if (!options || options.length === 0) return '';
    for (const wanted of [configured, labelColumn]) {
        if (!wanted) continue;
        const match = options.find((o) => o.key === wanted);
        if (match) return match.value;
    }
    const text = options.find((o) => isStringScalar(baseParamType(o.value.slice(o.value.indexOf(',') + 1))));
    return (text ?? options[0]).value;
}

/**
 * What the quick search says when it cannot run `term` on the column, so no
 * refusal is silent (R2-09): ">100" on Price, after a search for 5.42, left the
 * 5.42 filter in place and the URL unchanged. It names the column's kind of
 * value, says the last search still applies when there is one, and, for a
 * comparison typed into the box, points at the column's own filter, which has
 * greater than and less than. `label` null: no column the search can look in.
 */
export function quickSearchRefusal(label: string | null, paramType: string, term: string, hasPrevious: boolean): string {
    const kept = hasPrevious ? ' The rows shown are still from the last search.' : '';
    if (label === null) return `This table has no column the quick search can look in.${kept}`;
    const base = baseParamType(paramType);
    if (!isNumericScalar(base)) return `The quick search cannot look in ${label}.${kept}`;
    const comparison = /^\s*(?:[<>]=?|!=|<>|=)/.test(term)
        ? ` For greater than, less than or a range, use the ${label} column's filter.`
        : '';
    return `${label} takes a number; "${term}" is not one.${kept}${comparison}`;
}

/**
 * The URL the header quick search navigates to: the current query string with
 * only `filter` replaced. Column filters (`cf`) and grouping (`gb`/`gs`) stay,
 * and URLSearchParams encodes the term, so `&`, `+`, `#` or `%` in it reach the
 * filter intact. Null when the term is not a value of the column's scalar.
 */
export function quickSearchUrl(current: URLSearchParams, columnName: string, paramType: string, term: string): string | null {
    const base = baseParamType(paramType);
    let filter: string;
    if (isNumericScalar(base)) {
        // parseScalarNumber keeps a bigint/decimal term as its digits: through a
        // JS number it would round and search for a different value.
        const parsed = parseScalarNumber(term, base);
        if (parsed === null) return null;
        filter = JSON.stringify([columnName, '_eq', parsed, paramType]);
    } else if (isStringScalar(base)) {
        filter = JSON.stringify([columnName, '_contains', term, paramType]);
    } else {
        return null;
    }
    const params = new URLSearchParams(current.toString());
    params.set('filter', filter);
    return `?${params.toString()}`;
}
