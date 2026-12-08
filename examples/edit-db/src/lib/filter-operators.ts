/**
 * @module lib/filter-operators
 *
 * The words a filter operator reads as, by the kind of column it filters. One
 * home for both the header filter editors (their operator pickers) and the
 * filter chips above the grid, so a chip never names an operator differently
 * from the editor that set it.
 */

import { isBooleanScalar, isNumericScalar, isTimestampScalar } from './scalar-types';
import { FK_TUPLE_OPERATOR } from './query-builder';

export const TEXT_OPERATOR_LABELS: Readonly<Record<string, string>> = {
    _contains: 'Contains',
    _starts_with: 'Starts with',
    _ends_with: 'Ends with',
    _eq: 'Equals',
    _neq: 'Not equals',
    _null: 'Is null',
};

export const NUMBER_OPERATOR_LABELS: Readonly<Record<string, string>> = {
    _eq: 'Equals',
    _neq: 'Not equals',
    _gt: 'Greater than',
    _gte: 'Greater or equal',
    _lt: 'Less than',
    _lte: 'Less or equal',
    _between: 'Between',
    _null: 'Is null',
};

export const DATE_OPERATOR_LABELS: Readonly<Record<string, string>> = {
    _eq: 'On',
    _neq: 'Not on',
    _gt: 'After',
    _gte: 'On or after',
    _lt: 'Before',
    _lte: 'On or before',
    _between: 'Between',
    _null: 'Is null',
};

/**
 * The operator as words for a chip ("contains", "on or after", "is"), from the
 * column's GraphQL param type. `fk` marks a foreign-key column, whose filter
 * picks one parent row: it reads "is". `_null` reads "is null" or, with a
 * false value, "is not null". An operator no editor offers reads as itself
 * without its underscore rather than being hidden.
 */
export function operatorPhrase(operator: string, paramType: string, options: { fk?: boolean; value?: unknown } = {}): string {
    if (operator === '_null') return options.value === false ? 'is not null' : 'is null';
    if (operator === FK_TUPLE_OPERATOR || (options.fk && operator === '_eq')) return 'is';
    if (isBooleanScalar(paramType) && operator === '_eq') return 'is';
    const labels = isTimestampScalar(paramType)
        ? DATE_OPERATOR_LABELS
        : isNumericScalar(paramType) ? NUMBER_OPERATOR_LABELS : TEXT_OPERATOR_LABELS;
    const label = labels[operator] ?? NUMBER_OPERATOR_LABELS[operator] ?? TEXT_OPERATOR_LABELS[operator];
    return (label ?? operator.replace(/^_+/, '').replace(/_/g, ' ')).toLowerCase();
}
