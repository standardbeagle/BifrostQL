import { useState } from 'react';
import type { Column, RowData } from '@tanstack/react-table';
import type { DataTableFeatures } from '@/lib/table-features';
import { X } from 'lucide-react';
import { Input } from '@/components/ui/input';
import { Button } from '@/components/ui/button';
import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
    SelectValue,
} from '@/components/ui/select';
import type { ColumnFilterValue } from '@/hooks/useDataTable';
import { NUMBER_OPERATOR_LABELS, isNullCheckOperator, nullCheckFilter, pickerOperatorOf, pickerOperators } from '@/lib/filter-operators';
import { useDebouncedCommit } from '../../hooks/useDebouncedCommit';
import { isExactScalar, isIntegerScalar, parseScalarNumber } from '@/lib/scalar-types';

// One home with the filter chips' operator words (lib/filter-operators).
const operatorLabels = NUMBER_OPERATOR_LABELS;

const DEBOUNCE_MS = 300;

interface NumberFilterProps<TData extends RowData, TValue> {
    column: Column<DataTableFeatures, TData, TValue>;
}

function paramTypeOf<TData extends RowData, TValue>(column: Column<DataTableFeatures, TData, TValue>): string {
    return (column.columnDef.meta as { paramType?: string })?.paramType ?? '';
}

/**
 * Validates the typed text and returns the value to filter by: the digits
 * unchanged for a bigint/decimal column (a JS number would round them), otherwise
 * a number. Null means the text is not (yet) a complete numeric literal, which the
 * caller reads as "no filter". Thin wrapper over the shared classifier so the
 * filter, the edit form and the write path all agree on what a column accepts.
 */
export function parseNumeric(raw: string, paramType: string): number | string | null {
    return parseScalarNumber(raw, paramType);
}

export function NumberFilter<TData extends RowData, TValue>({ column }: NumberFilterProps<TData, TValue>) {
    const operators = (column.columnDef.meta as { filterOperators?: string[] })?.filterOperators ?? [];
    const numericOperators = pickerOperators(operators, operatorLabels);
    const paramType = paramTypeOf(column);
    const isInt = isIntegerScalar(paramType);
    const isExact = isExactScalar(paramType);

    const currentFilter = column.getFilterValue() as ColumnFilterValue | undefined;

    const initialOperator = pickerOperatorOf(currentFilter, '_eq');
    const [operator, setOperator] = useState(initialOperator);

    const [inputValue, setInputValue] = useState(() => {
        if (!currentFilter || currentFilter.operator === '_null' || currentFilter.operator === '_between') return '';
        return String(currentFilter.value ?? '');
    });
    const [minValue, setMinValue] = useState(() => {
        if (currentFilter?.operator === '_between' && Array.isArray(currentFilter.value)) return String(currentFilter.value[0] ?? '');
        return '';
    });
    const [maxValue, setMaxValue] = useState(() => {
        if (currentFilter?.operator === '_between' && Array.isArray(currentFilter.value)) return String(currentFilter.value[1] ?? '');
        return '';
    });

    // Debounced apply with unmount flush, so a value typed just before the
    // menu closes isn't dropped when Radix unmounts the dropdown content.
    const { schedule, cancel } = useDebouncedCommit(DEBOUNCE_MS);

    const applyFilter = (op: string, val: string) => {
        if (isNullCheckOperator(op)) {
            cancel();
            column.setFilterValue(nullCheckFilter(op) as ColumnFilterValue);
            return;
        }

        const parsed = parseNumeric(val, paramType);
        if (parsed === null) {
            cancel();
            column.setFilterValue(undefined);
            return;
        }

        schedule(() => column.setFilterValue({ operator: op, value: parsed } as ColumnFilterValue));
    };

    const applyBetweenFilter = (min: string, max: string) => {
        const parsedMin = parseNumeric(min, paramType);
        const parsedMax = parseNumeric(max, paramType);

        if (parsedMin === null || parsedMax === null) {
            cancel();
            column.setFilterValue(undefined);
            return;
        }

        schedule(() => column.setFilterValue({ operator: '_between', value: [parsedMin, parsedMax] } as ColumnFilterValue));
    };

    const handleOperatorChange = (newOp: string) => {
        setOperator(newOp);
        if (isNullCheckOperator(newOp)) {
            setInputValue('');
            setMinValue('');
            setMaxValue('');
            applyFilter(newOp, '');
        } else if (newOp === '_between') {
            setInputValue('');
            if (minValue && maxValue) {
                applyBetweenFilter(minValue, maxValue);
            } else {
                cancel();
                column.setFilterValue(undefined);
            }
        } else {
            setMinValue('');
            setMaxValue('');
            if (inputValue) {
                applyFilter(newOp, inputValue);
            } else {
                cancel();
                column.setFilterValue(undefined);
            }
        }
    };

    const handleInputChange = (val: string) => {
        setInputValue(val);
        applyFilter(operator, val);
    };

    const handleMinChange = (val: string) => {
        setMinValue(val);
        applyBetweenFilter(val, maxValue);
    };

    const handleMaxChange = (val: string) => {
        setMaxValue(val);
        applyBetweenFilter(minValue, val);
    };

    const handleClear = () => {
        cancel();
        setOperator('_eq');
        setInputValue('');
        setMinValue('');
        setMaxValue('');
        column.setFilterValue(undefined);
    };

    if (numericOperators.length === 0) return null;

    const isBetween = operator === '_between';
    const isNull = isNullCheckOperator(operator);
    // An exact column keeps a TEXT input: `type="number"` lets the browser
    // normalize the value through a double, which is the very rounding the
    // decimal-string path exists to avoid.
    const inputType = isExact ? 'text' : 'number';
    const inputMode = isExact ? (isInt ? 'numeric' : 'decimal') : undefined;
    // Text that is not a number removes the filter rather than keep the last
    // one; it says so, so the box never shows a term that filters nothing
    // without a word (R2-09's sibling: the quick search kept the old filter).
    const notANumber = (text: string) => text.trim() !== '' && parseNumeric(text, paramType) === null;
    const invalid = isBetween ? notANumber(minValue) || notANumber(maxValue) : !isNull && notANumber(inputValue);
    const hintId = `number-filter-hint-${column.id}`;

    return (
        <div className="flex flex-col gap-2 p-2 min-w-[220px]">
            <Select value={operator} onValueChange={handleOperatorChange}>
                <SelectTrigger size="sm" className="w-full text-xs" aria-label="Filter operator">
                    <SelectValue />
                </SelectTrigger>
                <SelectContent>
                    {numericOperators.map((op) => (
                        <SelectItem key={op} value={op}>
                            {operatorLabels[op]}
                        </SelectItem>
                    ))}
                </SelectContent>
            </Select>
            {!isNull && !isBetween && (
                <Input
                    type={inputType}
                    inputMode={inputMode}
                    aria-label="Filter value"
                    placeholder="Filter value..."
                    value={inputValue}
                    onChange={(e) => handleInputChange(e.target.value)}
                    className="h-8 text-xs"
                    aria-invalid={invalid || undefined}
                    aria-describedby={invalid ? hintId : undefined}
                    autoFocus
                />
            )}
            {isBetween && (
                <div className="flex gap-2">
                    <Input
                        type={inputType}
                        inputMode={inputMode}
                        aria-label="Minimum"
                        placeholder="Min"
                        value={minValue}
                        onChange={(e) => handleMinChange(e.target.value)}
                        className="h-8 text-xs"
                        aria-invalid={notANumber(minValue) || undefined}
                        aria-describedby={invalid ? hintId : undefined}
                        autoFocus
                    />
                    <Input
                        type={inputType}
                        inputMode={inputMode}
                        aria-label="Maximum"
                        placeholder="Max"
                        value={maxValue}
                        onChange={(e) => handleMaxChange(e.target.value)}
                        className="h-8 text-xs"
                        aria-invalid={notANumber(maxValue) || undefined}
                        aria-describedby={invalid ? hintId : undefined}
                    />
                </div>
            )}
            {invalid && (
                <p id={hintId} role="status" className="text-xs text-destructive">
                    Not a number, so no filter is applied.
                </p>
            )}
            {(currentFilter !== undefined) && (
                <Button
                    variant="ghost"
                    size="sm"
                    className="h-7 text-xs justify-start"
                    onClick={handleClear}
                >
                    <X className="size-3" />
                    Clear filter
                </Button>
            )}
        </div>
    );
}
