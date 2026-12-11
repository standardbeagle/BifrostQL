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
import { DATE_OPERATOR_LABELS, isNullCheckOperator, nullCheckFilter, pickerOperatorOf, pickerOperators } from '@/lib/filter-operators';

// One home with the filter chips' operator words (lib/filter-operators).
const operatorLabels = DATE_OPERATOR_LABELS;

interface DateFilterProps<TData extends RowData, TValue> {
    column: Column<DataTableFeatures, TData, TValue>;
}

export function DateFilter<TData extends RowData, TValue>({ column }: DateFilterProps<TData, TValue>) {
    const operators = (column.columnDef.meta as { filterOperators?: string[] })?.filterOperators ?? [];
    const dateOperators = pickerOperators(operators, operatorLabels);

    const currentFilter = column.getFilterValue() as ColumnFilterValue | undefined;

    const initialOperator = pickerOperatorOf(currentFilter, '_eq');
    const [operator, setOperator] = useState(initialOperator);

    const [inputValue, setInputValue] = useState(() => {
        if (!currentFilter || currentFilter.operator === '_null' || currentFilter.operator === '_between') return '';
        return String(currentFilter.value ?? '');
    });
    const [fromValue, setFromValue] = useState(() => {
        if (currentFilter?.operator === '_between' && Array.isArray(currentFilter.value)) return String(currentFilter.value[0] ?? '');
        return '';
    });
    const [toValue, setToValue] = useState(() => {
        if (currentFilter?.operator === '_between' && Array.isArray(currentFilter.value)) return String(currentFilter.value[1] ?? '');
        return '';
    });

    const applyFilter = (op: string, val: string) => {
        if (isNullCheckOperator(op)) {
            column.setFilterValue(nullCheckFilter(op) as ColumnFilterValue);
            return;
        }
        if (!val) {
            column.setFilterValue(undefined);
            return;
        }
        column.setFilterValue({ operator: op, value: val } as ColumnFilterValue);
    };

    const applyBetweenFilter = (from: string, to: string) => {
        if (!from || !to) {
            column.setFilterValue(undefined);
            return;
        }
        column.setFilterValue({ operator: '_between', value: [from, to] } as ColumnFilterValue);
    };

    const handleOperatorChange = (newOp: string) => {
        setOperator(newOp);
        if (isNullCheckOperator(newOp)) {
            setInputValue('');
            setFromValue('');
            setToValue('');
            column.setFilterValue(nullCheckFilter(newOp) as ColumnFilterValue);
        } else if (newOp === '_between') {
            setInputValue('');
            if (fromValue && toValue) {
                applyBetweenFilter(fromValue, toValue);
            } else {
                column.setFilterValue(undefined);
            }
        } else {
            setFromValue('');
            setToValue('');
            if (inputValue) {
                applyFilter(newOp, inputValue);
            } else {
                column.setFilterValue(undefined);
            }
        }
    };

    const handleInputChange = (val: string) => {
        setInputValue(val);
        applyFilter(operator, val);
    };

    const handleFromChange = (val: string) => {
        setFromValue(val);
        applyBetweenFilter(val, toValue);
    };

    const handleToChange = (val: string) => {
        setToValue(val);
        applyBetweenFilter(fromValue, val);
    };

    const handleClear = () => {
        setOperator('_eq');
        setInputValue('');
        setFromValue('');
        setToValue('');
        column.setFilterValue(undefined);
    };

    if (dateOperators.length === 0) return null;

    const isBetween = operator === '_between';
    const isNull = isNullCheckOperator(operator);

    return (
        <div className="flex flex-col gap-2 p-2 min-w-[220px]">
            <Select value={operator} onValueChange={handleOperatorChange}>
                <SelectTrigger size="sm" className="w-full text-xs" aria-label="Filter operator">
                    <SelectValue />
                </SelectTrigger>
                <SelectContent>
                    {dateOperators.map((op) => (
                        <SelectItem key={op} value={op}>
                            {operatorLabels[op]}
                        </SelectItem>
                    ))}
                </SelectContent>
            </Select>
            {!isNull && !isBetween && (
                <Input
                    type="date"
                    aria-label="Filter date"
                    value={inputValue}
                    onChange={(e) => handleInputChange(e.target.value)}
                    className="h-8 text-xs"
                />
            )}
            {isBetween && (
                <div className="flex gap-2">
                    <Input
                        type="date"
                        aria-label="From date"
                        value={fromValue}
                        onChange={(e) => handleFromChange(e.target.value)}
                        className="h-8 text-xs"
                    />
                    <Input
                        type="date"
                        aria-label="To date"
                        value={toValue}
                        onChange={(e) => handleToChange(e.target.value)}
                        className="h-8 text-xs"
                    />
                </div>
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
