/**
 * The one place a numeric database value becomes display text.
 *
 * Every client surface that shows a number (edit-db's grid, detail and form
 * cells, grouped sums; the desktop UI's pivot, charts, dashboards and reports;
 * this package's aggregate footers) formats through here, so a `money` value
 * reads `5,000.00` on every screen instead of `5000.0000` on whichever one was
 * not fixed. Exports stay raw: they never call this. Guarded by edit-db's
 * `src/lib/display-names-hygiene.test.ts`, which fails on an `Intl.NumberFormat`
 * built anywhere else in the three client packages.
 */

/** Plain decimal text, as the server sends BigInt and Decimal values. */
const DECIMAL_TEXT = /^-?\d+(?:\.\d+)?$/;

export interface NumberDisplayOptions {
  /**
   * The column's declared scale (fraction digits). Up to two places always
   * show (fewer when the scale is smaller), so money keeps its cents; places
   * past that show only when they are not zero, so nothing is rounded. When
   * omitted, decimal text supplies its own scale (the database pads values to
   * it: `5000.0000` is scale 4) and a JS number uses up to three places.
   */
  scale?: number;
  /**
   * `percent` multiplies by 100 and shows up to two places, or exactly `scale`
   * places when given. `currency` uses `currency` (default USD).
   */
  style?: 'number' | 'percent' | 'currency';
  /** ISO 4217 code for `style: 'currency'`. */
  currency?: string;
}

const formatters = new Map<string, Intl.NumberFormat>();

// Intl formatters cost hundreds of µs to build and little to call: cache each
// distinct option set.
function formatterFor(
  key: string,
  options: Intl.NumberFormatOptions,
): Intl.NumberFormat {
  let fmt = formatters.get(key);
  if (!fmt) {
    fmt = new Intl.NumberFormat(undefined, options);
    formatters.set(key, fmt);
  }
  return fmt;
}

function fractionDigitsOf(text: string): number {
  const dot = text.indexOf('.');
  return dot < 0 ? 0 : text.length - dot - 1;
}

/**
 * The scale an exact numeric column type implies: `money` / `smallmoney` are
 * scale 4, `decimal` / `numeric` / `dec` use the declared scale (20 when the
 * schema does not say), anything else is not exact numeric (`null`).
 */
export function exactNumericScale(
  dbType: string | null | undefined,
  declaredScale?: number | null,
): number | null {
  // Everything before the first `(`, by index: `/\(.*$/` retried from every
  // `(` when a line break followed, quadratic in the text (CodeQL
  // js/polynomial-redos).
  const lowered = String(dbType ?? '').toLowerCase();
  const open = lowered.indexOf('(');
  const base = (open < 0 ? lowered : lowered.slice(0, open)).trim();
  if (base === 'money' || base === 'smallmoney') return 4;
  if (base === 'decimal' || base === 'numeric' || base === 'dec')
    return typeof declaredScale === 'number' && declaredScale >= 0
      ? declaredScale
      : 20;
  return null;
}

/**
 * Display text for a numeric value: digits grouped for the reader's locale,
 * the fraction trimmed to what {@link NumberDisplayOptions.scale} allows, and
 * decimal text formatted exactly (never through a double, so a value past 15
 * significant digits keeps its digits). Returns `null` when `value` is not a
 * number or decimal text, so the caller shows it as it is.
 */
export function formatNumberForDisplay(
  value: unknown,
  options: NumberDisplayOptions = {},
): string | null {
  let formattable: number | Intl.StringNumericLiteral;
  if (typeof value === 'number') {
    if (!Number.isFinite(value)) return null;
    formattable = value;
  } else if (typeof value === 'bigint') {
    formattable = value.toString() as Intl.StringNumericLiteral;
  } else if (typeof value === 'string' && DECIMAL_TEXT.test(value)) {
    formattable = value as Intl.StringNumericLiteral;
  } else {
    return null;
  }

  const style = options.style ?? 'number';
  if (style === 'percent') {
    const digits = options.scale;
    return (
      digits === undefined
        ? formatterFor('percent', {
            style: 'percent',
            maximumFractionDigits: 2,
          })
        : formatterFor(`percent:${digits}`, {
            style: 'percent',
            minimumFractionDigits: digits,
            maximumFractionDigits: digits,
          })
    ).format(formattable);
  }
  if (style === 'currency') {
    const currency = options.currency ?? 'USD';
    return formatterFor(`currency:${currency}`, {
      style: 'currency',
      currency,
    }).format(formattable);
  }

  const scale =
    options.scale ??
    (typeof formattable === 'string' ? fractionDigitsOf(formattable) : null);
  if (scale === null) return formatterFor('number', {}).format(formattable);
  const max = Math.min(Math.max(scale, 0), 20);
  return formatterFor(`scale:${max}`, {
    minimumFractionDigits: Math.min(max, 2),
    maximumFractionDigits: max,
  }).format(formattable);
}

/**
 * Display text for an aggregate (`sum`, `avg`, `min`, `max`) over `column`:
 * over an exact numeric column (`money`, `decimal`) it reads as the column's
 * cells do (`2,755.80`, never `2,755.8`); over anything else, or with no
 * column (a `count`), as {@link formatNumberForDisplay}. Returns `null` when
 * `value` is not a number.
 */
export function formatMeasureForDisplay(
  value: unknown,
  column?: { dbType?: string | null; scale?: number | null } | null,
): string | null {
  const scale = column ? exactNumericScale(column.dbType, column.scale) : null;
  return formatNumberForDisplay(value, scale === null ? {} : { scale });
}

/**
 * An ISO 8601 date-time as the server sends every engine's date-time types
 * (`2025-01-01T14:00:00`, `2025-01-01T14:00:00.123Z`, `...+02:00`): a date, a
 * `T`, and at least hours and minutes. A bare date or any other text is not.
 */
const ISO_DATE_TIME =
  /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d{1,9})?)?(?:Z|[+-]\d{2}:?\d{2})?$/;

const dateTimeFormat = new Intl.DateTimeFormat(undefined, {
  dateStyle: 'medium',
  timeStyle: 'short',
});

/**
 * Display text for ISO 8601 date-time text, as edit-db's grid shows a
 * date-time column (`Jan 1, 2025, 2:00 PM` in the reader's locale), or `null`
 * when `value` is not date-time text. Text with no offset is local time, as
 * the grid reads it.
 */
export function formatDateTimeTextForDisplay(value: unknown): string | null {
  if (typeof value !== 'string' || !ISO_DATE_TIME.test(value)) return null;
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? null : dateTimeFormat.format(date);
}

/**
 * A cell value whose column type is not known: decimal text with a fraction
 * (how the server sends `money` and `decimal`, padded to the scale) is
 * formatted as {@link formatNumberForDisplay} would, and ISO date-time text
 * as {@link formatDateTimeTextForDisplay} would, so a report, pivot or
 * dashboard row reads a timestamp as the grid does instead of raw
 * `2025-01-01T14:00:00`; anything else, integers included (they are often
 * keys), is shown as it is.
 */
export function formatCellForDisplay(value: unknown): string {
  if (value === null || value === undefined) return '';
  const dateTime = formatDateTimeTextForDisplay(value);
  if (dateTime !== null) return dateTime;
  if (
    typeof value === 'string' &&
    DECIMAL_TEXT.test(value) &&
    value.includes('.')
  )
    return formatNumberForDisplay(value) ?? value;
  if (typeof value === 'number' && !Number.isInteger(value))
    return formatNumberForDisplay(value) ?? String(value);
  if (typeof value === 'object') return JSON.stringify(value);
  return String(value);
}
