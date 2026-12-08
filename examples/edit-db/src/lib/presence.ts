/**
 * Whether a schema or row value is there to show. `_dbSchema` sends an unset
 * bound or length as `null`, not as a missing field, so a `!== undefined`
 * test let null through and rendered a labelled row with nothing in it ("Max
 * Length", "Min", "Max" on a REAL column's info card, R2-16). Every "show this
 * line only when the value exists" check goes through here.
 */
export function isPresent<T>(value: T | null | undefined): value is T {
    return value !== null && value !== undefined;
}
