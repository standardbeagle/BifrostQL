import type { ReactNode } from 'react';
import { exactNumericScale, formatNumberForDisplay } from '@bifrostql/react';
import { Check, X } from 'lucide-react';
import { EmptyValue } from '../components/empty-value';
import { binaryByteLength, binaryHex, formatBinaryPreview, isBinaryDbType, isRowVersionColumn } from './content-detect';
import type { Column } from '../types/schema';

/**
 * Per-column display formatting for grid/detail cells.
 *
 * Raw DB values — especially SQL Server datetimes like
 * `2026-05-11T22:17:47.7636626` — are unreadable. This formats values into
 * concise, locale-aware forms, driven by a `display-format` column metadata key
 * with a sensible default inferred from the column type when none is set.
 *
 * Supported `display-format` values:
 *   date      — locale date              (e.g. "May 11, 2026")
 *   datetime  — locale date + time       (e.g. "May 11, 2026, 10:17 PM")
 *   time      — locale time              (e.g. "10:17 PM")
 *   relative  — humanized relative time  (e.g. "4 hours ago"), hover shows exact
 *   number    — grouped locale number    (e.g. "1,234,567")
 *   percent   — locale percent           (0.42 -> "42%")
 *   image     — the address of a picture, shown when the cell is opened (see image-address.ts)
 *   raw       — no formatting (escape hatch)
 *
 * Any formatted cell keeps the exact value in a `title` so hovering reveals the
 * precise underlying data.
 */

export const DISPLAY_FORMAT_KEY = 'display-format';
/**
 * Secondary, context-specific format template (used by compact surfaces like FK
 * preview popovers). When a column doesn't set it, formatting falls back to the
 * main `display-format`, so the preview matches the grid by default.
 */
export const DISPLAY_FORMAT_PREVIEW_KEY = 'display-format-preview';

export type DisplayFormat = 'date' | 'datetime' | 'time' | 'relative' | 'number' | 'percent' | 'image' | 'raw';

const KNOWN: ReadonlySet<string> = new Set(['date', 'datetime', 'time', 'relative', 'number', 'percent', 'image', 'raw']);

/** Options for {@link formatColumnValue}. */
export interface FormatOptions {
    /**
     * Metadata key to read the format from before falling back to the main
     * `display-format`. Lets a context override the template while defaulting to
     * the main one when the column doesn't set the override key.
     */
    formatKey?: string;
}

/** Base GraphQL/db type, lower-cased, with the `!` non-null suffix stripped. */
function baseType(column: Column): { param: string; db: string } {
    return {
        param: (column.paramType ?? '').replace('!', '').toLowerCase(),
        db: (column.dbType ?? '').toLowerCase(),
    };
}

function isDateType({ param, db }: { param: string; db: string }): boolean {
    return param === 'date' || db === 'date';
}
/**
 * A date-time column on any engine. PostgreSQL sends `timestamp` and
 * `timestamptz` as GraphQL String and reports them as `timestamp without time
 * zone` / `timestamp with time zone`, so the dbType decides; missing those
 * spellings left the Postgres grid on raw `2025-01-01T07:00:00` while MySQL
 * read `Jan 1, 2025, 7:00 AM` (R1-05). SQL Server's `timestamp` is a rowversion
 * (binary, GraphQL String), never a date.
 */
function isDateTimeType({ param, db }: { param: string; db: string }): boolean {
    return param === 'datetime' || param === 'datetimeoffset'
        || db.includes('datetime') || db === 'smalldatetime' || db === 'timestamptz'
        || db.startsWith('timestamp with') || db.startsWith('timestamp without')
        || (db === 'timestamp' && param !== 'string');
}
/**
 * Whether a column holds a date or a date-time by its type alone, on any
 * engine: `DateTime`/`DateTimeOffset`, and the ones the server sends as
 * String (SQL Server and Postgres `date`, Postgres `timestamp[tz]`). Null for
 * any other column, display-format metadata notwithstanding.
 */
export function columnDateKind(column: Pick<Column, 'paramType' | 'dbType'>): 'date' | 'datetime' | null {
    const t = baseType(column as Column);
    if (isDateTimeType(t)) return 'datetime';
    if (isDateType(t)) return 'date';
    return null;
}

/**
 * Resolve the effective format: an explicit override key wins, then the main
 * `display-format` metadata, else inferred from the column type. Passing
 * `formatKey` lets a context default to the main template when its own is unset.
 */
export function resolveDisplayFormat(column: Column, formatKey?: string): DisplayFormat | null {
    const override = formatKey ? column.metadata?.[formatKey] : undefined;
    const meta = override ?? column.metadata?.[DISPLAY_FORMAT_KEY];
    if (typeof meta === 'string' && KNOWN.has(meta.toLowerCase())) {
        return meta.toLowerCase() as DisplayFormat;
    }
    const t = baseType(column);
    if (isDateTimeType(t)) return 'datetime';
    if (isDateType(t)) return 'date';
    return null; // no special formatting
}

const DATE_ONLY = /^(\d{4})-(\d{2})-(\d{2})$/;
/** A year, or a year and month: typed filter text, not a date yet. */
const PARTIAL_DATE = /^\d{4}(-\d{2})?$/;

/**
 * A calendar date (`2026-05-11`, what a `date` column sends) names a day, not
 * an instant. `new Date('2026-05-11')` reads it as UTC midnight, which local
 * formatting shows as May 10 anywhere west of UTC, so it is built as LOCAL
 * midnight instead. setFullYear keeps years below 100 literal (the Date
 * constructor maps 0-99 to 1900-1999).
 */
function toDate(value: unknown): Date | null {
    if (value instanceof Date) return isNaN(value.getTime()) ? null : value;
    if (typeof value === 'number') { const d = new Date(value); return isNaN(d.getTime()) ? null : d; }
    if (typeof value === 'string') {
        // `new Date('2026-12')` is UTC midnight too, and would name a day nobody typed.
        if (PARTIAL_DATE.test(value)) return null;
        const day = DATE_ONLY.exec(value);
        if (day) {
            const d = new Date(0);
            d.setFullYear(Number(day[1]), Number(day[2]) - 1, Number(day[3]));
            d.setHours(0, 0, 0, 0);
            return isNaN(d.getTime()) ? null : d;
        }
        const d = new Date(value);
        return isNaN(d.getTime()) ? null : d;
    }
    return null;
}

const dateFmt = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' });
const dateTimeFmt = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
const timeFmt = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' });
const exactFmt = new Intl.DateTimeFormat(undefined, { dateStyle: 'full', timeStyle: 'medium' });
const relFmt = new Intl.RelativeTimeFormat(undefined, { numeric: 'auto' });

const REL_UNITS: [Intl.RelativeTimeFormatUnit, number][] = [
    ['year', 31536000], ['month', 2592000], ['week', 604800],
    ['day', 86400], ['hour', 3600], ['minute', 60], ['second', 1],
];

/** "4 hours ago" / "in 3 days" via Intl.RelativeTimeFormat. */
export function formatRelative(date: Date, now: Date = new Date()): string {
    const diffSec = Math.round((date.getTime() - now.getTime()) / 1000);
    const abs = Math.abs(diffSec);
    for (const [unit, secs] of REL_UNITS) {
        if (abs >= secs || unit === 'second') {
            return relFmt.format(Math.round(diffSec / secs), unit);
        }
    }
    return relFmt.format(0, 'second');
}

/**
 * Display labels for an enum column, or null when it has none that can be
 * trusted. `enum-labels` are positional against `enum-values`, so a count
 * mismatch would mislabel every value; it is treated as no labels at all.
 */
export function usableEnumLabels(column: Column): string[] | null {
    const values = column.enumValues;
    const labels = column.enumLabels;
    if (!values?.length || !labels || labels.length !== values.length) return null;
    return labels;
}

/**
 * Value-to-label lookup for an enum column, or null when it has no usable labels.
 * The first occurrence of a repeated value wins, and an empty label is no label.
 */
function enumLabelMap(column: Column): ReadonlyMap<string, string> | null {
    const labels = usableEnumLabels(column);
    if (!labels) return null;
    const map = new Map<string, string>();
    column.enumValues!.forEach((value, index) => {
        if (!map.has(value)) map.set(value, labels[index]);
    });
    for (const [value, label] of map) if (!label) map.delete(value);
    return map;
}

/** The label for one enum value, or null when the column has no usable labels or the value is not one of them. */
export function enumLabelFor(value: unknown, column: Column): string | null {
    return enumLabelMap(column)?.get(String(value)) ?? null;
}

/** Renders one cell value of a column. Built once per column by {@link columnFormatter}. */
export type CellFormatter = (value: unknown) => ReactNode;

/**
 * Display for an exact numeric column (`money`, `decimal(10,4)`, …) with no
 * `display-format`, through `@bifrostql/react`'s shared number formatter: the
 * database pads every value to the declared scale (`money` is
 * `decimal(19,4)`, so 5000 arrives as `5000.0000`); the cell shows `5,000.00`.
 * The exact value is the hover text. `display-format: raw` shows the stored
 * text instead.
 */
/**
 * The text an exact numeric field (`money`, `decimal`) shows when the reader is
 * not typing in it: the grid's text for the same value (`575.0000` reads
 * `575.00`), so a form and the grid agree. `null` when the column is not exact
 * numeric, has its own `display-format`, or the value is not a number, so the
 * caller shows the stored value. Editing never sees this text: a focused field
 * shows the stored value, and only what the reader types is saved.
 */
export function exactNumericFieldText(value: unknown, column: Column): string | null {
    if (value === null || value === undefined || value === '') return null;
    if (resolveDisplayFormat(column) !== null) return null;
    const scale = exactNumericScale(baseType(column).db, column.scale);
    return scale === null ? null : formatNumberForDisplay(value, { scale });
}

/**
 * The text an exact numeric field (`money`, `decimal`) shows while the reader
 * types in it: the stored value, ungrouped, with the zeros the database padded
 * it with trimmed back to the places the grid shows (`575.0000` edits as
 * `575.00`, `12.3450` as `12.345`). Trimming trailing zeros never changes the
 * value, so editing still starts from the exact number, and focusing a field
 * no longer turns `575.00` into `575.0000`. `null` when
 * {@link exactNumericFieldText} would not format the value either.
 */
export function exactNumericEditText(value: unknown, column: Column): string | null {
    if (typeof value !== 'string' || !/^-?\d+(?:\.\d+)?$/.test(value)) return null;
    if (resolveDisplayFormat(column) !== null) return null;
    const scale = exactNumericScale(baseType(column).db, column.scale);
    if (scale === null) return null;
    const dot = value.indexOf('.');
    if (dot < 0) return value;
    const keep = Math.min(scale, 2);
    let end = value.length;
    while (end > dot + 1 + keep && value[end - 1] === '0') end--;
    return value.slice(0, end === dot + 1 ? dot : end);
}

function exactNumericFormatter(scale: number): (value: unknown) => ReactNode {
    return (value) => {
        const text = formatNumberForDisplay(value, { scale });
        return text === null ? String(value) : <span title={String(value)}>{text}</span>;
    };
}

/** Renders a non-empty value that is not an enum label, for one resolved format. */
function formatterFor(fmt: DisplayFormat | null): (value: unknown) => ReactNode {
    switch (fmt) {
        case 'date':
        case 'datetime':
        case 'time': {
            const display = fmt === 'date' ? dateFmt : fmt === 'time' ? timeFmt : dateTimeFmt;
            return (value) => {
                const date = toDate(value);
                if (!date) return String(value); // unparseable → show raw rather than hide it
                return <span title={exactFmt.format(date)}>{display.format(date)}</span>;
            };
        }
        case 'relative':
            return (value) => {
                const date = toDate(value);
                if (!date) return String(value);
                return (
                    <span title={exactFmt.format(date)} className="cursor-help underline decoration-dotted decoration-muted-foreground/40 underline-offset-2">
                        {formatRelative(date)}
                    </span>
                );
            };
        case 'number':
        case 'percent': {
            const style = fmt;
            return (value) => {
                // The server sends BigInt and Decimal as decimal strings; the
                // shared formatter formats them exactly, never through Number().
                // Other text ("1e3", " 12 ") is read as a JS number, as before.
                const text = formatNumberForDisplay(value, { style })
                    ?? (typeof value === 'string' ? formatNumberForDisplay(Number(value), { style }) : null);
                return text === null ? String(value) : <span title={String(value)}>{text}</span>;
            };
        }
        default:
            return (value) => String(value);
    }
}

/**
 * A check or a cross for a boolean value, with the value itself as hover text and
 * screen-reader text. Anything that is not a JSON boolean renders raw, so a
 * mistyped value stays visible instead of reading as false.
 */
function formatBoolean(value: unknown): ReactNode {
    if (typeof value !== 'boolean') return String(value);
    const Icon = value ? Check : X;
    return (
        <span title={String(value)} className={value ? 'inline-flex text-foreground' : 'inline-flex text-muted-foreground'}>
            <Icon className="size-3.5" aria-hidden="true" />
            <span className="sr-only">{String(value)}</span>
        </span>
    );
}

/**
 * A binary value (base64 on the wire) as its size, "16 bytes", "2.4 KB". Its
 * base64 text is no use to a reader and can be megabytes long; the grid's
 * content viewer opens the bytes themselves (an image, a download).
 */
function formatBinary(value: unknown): ReactNode {
    if (typeof value !== 'string') return String(value);
    return (
        <span className="font-mono text-xs text-muted-foreground" title={`Binary, ${binaryByteLength(value)} bytes`}>
            {formatBinaryPreview(value)}
        </span>
    );
}

/** A rowversion: the counter as SQL Server prints it, 0x00000000000007D9 (H-40). */
function formatRowVersion(value: unknown): ReactNode {
    if (typeof value !== 'string') return String(value);
    return <span className="font-mono text-xs">{binaryHex(value)}</span>;
}

function compileColumnFormatter(column: Column, formatKey: string | undefined): CellFormatter {
    // Enum columns often store codes (0, 1, 2) whose meaning lives in the labels.
    const labels = enumLabelMap(column);
    const displayFormat = resolveDisplayFormat(column, formatKey);
    // With no explicit format, a boolean column renders as a glyph and an exact
    // numeric one without the database's scale padding.
    const numericScale = displayFormat === null ? exactNumericScale(baseType(column).db, column.scale) : null;
    const format = displayFormat === null && isRowVersionColumn({ dbType: column.dbType ?? '', paramType: column.paramType })
        ? formatRowVersion
        : displayFormat === null && isBinaryDbType(column.dbType ?? '')
        ? formatBinary
        : displayFormat === null && baseType(column).param === 'boolean'
        ? formatBoolean
        : numericScale !== null
            ? exactNumericFormatter(numericScale)
            : formatterFor(displayFormat);
    return (value) => {
        if (value === null || value === undefined) return <EmptyValue kind="null" />;
        if (value === '') return <EmptyValue kind="empty" />;
        const label = labels?.get(String(value));
        if (label !== undefined) return <span title={String(value)}>{label}</span>;
        return format(value);
    };
}

// Keyed by the column object: schema columns are rebuilt, never mutated, when the
// schema reloads, so a stale formatter cannot outlive the column it was built from.
const formatters = new WeakMap<Column, Map<string, CellFormatter>>();

/**
 * The cell formatter for a column: resolves its display format, enum labels and Intl
 * formatters once, so rendering a cell is a lookup and one format call. See
 * {@link formatColumnValue} for what it renders.
 */
export function columnFormatter(column: Column, formatKey?: string): CellFormatter {
    let byKey = formatters.get(column);
    if (!byKey) {
        byKey = new Map();
        formatters.set(column, byKey);
    }
    const key = formatKey ?? '';
    let formatter = byKey.get(key);
    if (!formatter) {
        formatter = compileColumnFormatter(column, formatKey);
        byKey.set(key, formatter);
    }
    return formatter;
}

/** Driver type names of a true/false column, lower-cased. */
const BOOLEAN_DB_TYPES: ReadonlySet<string> = new Set(['bit', 'bool', 'boolean']);
const resultColumns = new Map<string, Column>();

/**
 * The cell formatter for one column of a raw SQL result (the desktop SQL
 * console, the query builder's Run output), where all that is known of the
 * column is the driver's type name: the grid's own formatter for a column of
 * that database type. NULL shows the grid's muted NULL (it printed the same
 * plain "NULL" as the string 'NULL'), a datetime reads "Jan 1, 2025, 7:00 AM"
 * (not "2025-01-01T07:00:00"), a boolean is the grid's check or cross, money
 * and decimal drop their scale padding, and a JSON value is its JSON text
 * (R2-15).
 */
export function resultCellFormatter(dbType: string | undefined): CellFormatter {
    const key = (dbType ?? '').trim();
    let column = resultColumns.get(key);
    if (!column) {
        column = {
            name: '', dbName: '', graphQlName: '', label: '',
            paramType: BOOLEAN_DB_TYPES.has(key.toLowerCase()) ? 'Boolean' : '',
            dbType: key,
            isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false,
            metadata: {},
        };
        resultColumns.set(key, column);
    }
    const format = columnFormatter(column);
    const isBoolean = column.paramType === 'Boolean';
    return (value) => {
        if (value !== null && typeof value === 'object') return JSON.stringify(value);
        // SQLite has no boolean storage: a BOOLEAN column's driver value is 0 or 1.
        if (isBoolean && (value === 0 || value === 1)) return format(value === 1);
        return format(value);
    };
}

/**
 * Format a scalar value for display, given its column. Returns a muted
 * placeholder for null/empty, the enum label for a labelled enum value (with
 * the stored value in `title`), a locale-formatted node for known formats (with
 * a `title` revealing the exact value), or the plain string otherwise.
 */
export function formatColumnValue(value: unknown, column: Column, options?: FormatOptions): ReactNode {
    return columnFormatter(column, options?.formatKey)(value);
}

/**
 * Formats a number into an abbreviated string representation.
 *
 * @example
 * ```typescript
 * abbreviateNumber(12)      // "12"
 * abbreviateNumber(1200)    // "1.2k"
 * abbreviateNumber(45000)   // "45k"
 * abbreviateNumber(1200000) // "1.2M"
 * ```
 *
 * @param num - Number to abbreviate
 * @returns Abbreviated string representation
 */
export function abbreviateNumber(num: number | null): string {
    if (num === null) return "—";
    if (num === 0) return "0";
    if (num < 1000) return num.toString();
    if (num < 1000000) {
        const k = num / 1000;
        return k % 1 === 0 ? `${k.toFixed(0)}k` : `${k.toFixed(1)}k`;
    }
    const m = num / 1000000;
    return m % 1 === 0 ? `${m.toFixed(0)}M` : `${m.toFixed(1)}M`;
}
