/**
 * Client-side validation from the rules the server publishes per column in
 * `_dbSchema`. It mirrors the server's write-path validator
 * (`ExtendedServerValidationTransformer` plus `SchemaDerivedValueValidator` in
 * BifrostQL.Core): the same rules, the same insert/update semantics for
 * `required`, and the same message text, so a form shows the sentence the
 * server would have answered with, before the write is sent.
 *
 * The server stays the authority. This check only refuses what the server
 * would refuse; a rule the client cannot evaluate (a pattern JavaScript cannot
 * compile, a bound that parses neither as a number nor as a date) is left to
 * the server rather than guessed at.
 */

/** Which write a row is checked for. `required` depends on it. */
export type WriteMode = 'insert' | 'update';

/**
 * `extensions.code` the server gives a validation refusal. `INVALID_VALUE`
 * is the code for type-derived refusals (an unparseable date, an integer out
 * of range, too many digits); any declared rule (`required`, `min`,
 * `pattern`, ...) answers `BIFROST_EXECUTION_ERROR`.
 */
export type ValidationErrorCode = 'BIFROST_EXECUTION_ERROR' | 'INVALID_VALUE';

/**
 * One column's effective validation rules, as `_dbSchema` publishes them
 * (`dbColumnSchema`). Every rule is optional; a column with none passes.
 */
export interface ColumnRules {
  /** GraphQL field name: the key the row carries the value under. */
  graphQlName: string;
  /** GraphQL scalar of the column (`Int!`, `Decimal`, `String`, ...). */
  paramType?: string | null;
  /** Database type name (`datetime2`, `date`, `varchar(40)`, ...). */
  dbType?: string | null;
  /** Required on insert, and on update when the field is sent. */
  required?: boolean | null;
  minLength?: number | null;
  maxLength?: number | null;
  /**
   * What `minLength` and `maxLength` count, as the database enforces the
   * column's length (`_dbSchema`'s `lengthUnit`): `codePoints` (MySQL,
   * PostgreSQL, SQLite), `utf16CodeUnits` (SQL Server `nvarchar`, where an
   * emoji counts two) or `utf8Bytes` (SQL Server `varchar` under a UTF-8
   * collation). Absent, lengths count UTF-16 code units, as servers before
   * `lengthUnit` did. See {@link textLength}.
   */
  lengthUnit?: TextLengthUnit | (string & {}) | null;
  /** Numeric (`"0.01"`) or ISO date (`"2020-01-01"`) lower bound. */
  min?: string | null;
  /** Numeric or ISO date upper bound. */
  max?: string | null;
  /** Numeric increment, counted from `min` (or 0). */
  step?: string | null;
  /** Regular expression the whole value must match. */
  pattern?: string | null;
  /** Message for a `pattern` failure, replacing the default. */
  patternMessage?: string | null;
  /** Declared precision of an exact numeric column. */
  precision?: number | null;
  /** Declared scale paired with `precision`. */
  scale?: number | null;
  /** The values the column accepts, when it declares a set. */
  enumValues?: readonly string[] | null;
  /** `email` or `url`. */
  inputType?: string | null;
}

/** What a column's declared length counts. See {@link ColumnRules.lengthUnit}. */
export type TextLengthUnit = 'codePoints' | 'utf16CodeUnits' | 'utf8Bytes';

const utf8 = new TextEncoder();

/**
 * The length of `text` in a column's length unit, as the server's validator
 * and the database measure it: code points (a surrogate pair counts one),
 * UTF-16 code units (`text.length`) or UTF-8 bytes. An unknown or absent unit
 * counts UTF-16 code units. Use it for a character counter beside an input,
 * so the counter and the refusal agree.
 */
export function textLength(
  text: string,
  unit: TextLengthUnit | (string & {}) | null | undefined,
): number {
  if (unit === 'codePoints') {
    let count = 0;
    // for...of walks code points; a lone surrogate counts one, as on the server.
    for (const _ of text) count++;
    return count;
  }
  if (unit === 'utf8Bytes') return utf8.encode(text).length;
  return text.length;
}

/** A table's validation rules: its `_dbSchema` entry, or any object of the same shape. */
export interface TableRules {
  /** GraphQL table name, when known. */
  graphQlName?: string;
  /** The columns the caller may see, each with its rules. */
  columns: readonly ColumnRules[];
}

/**
 * One field's refusal: the shape of the server's `ValidationError`
 * (`FieldName`, `Message`), keyed by GraphQL field name, plus the code the
 * server answers the write with.
 */
export interface FieldValidationError {
  /** GraphQL field name the refusal is about. */
  field: string;
  /** The server's sentence for this refusal (`email must be a valid email address.`). */
  message: string;
  /**
   * What the server would put in `extensions.code` for this refusal alone. A
   * client-side check gives a {@link ValidationErrorCode}; a server refusal
   * tied to a field (`BifrostGraphQLError.fieldErrors`) carries the server's
   * code, such as `CONFLICT` or `FOREIGN_KEY_VIOLATION`.
   */
  code: ValidationErrorCode | (string & {});
  /** Batch only: the operation's index in the array passed to `mutate`. */
  index?: number;
  /** Batch only: the table the operation targets. */
  table?: string;
}

/**
 * The `_dbSchema` column fields {@link validateRow} reads. Select these to
 * build a {@link TableRules} yourself; `usePolicy(table).rules` already does.
 */
export const COLUMN_RULE_FIELDS =
  'graphQlName paramType dbType required minLength maxLength lengthUnit min max step pattern patternMessage precision scale enumValues inputType';

const DECLARED: ValidationErrorCode = 'BIFROST_EXECUTION_ERROR';
const TYPE_DERIVED: ValidationErrorCode = 'INVALID_VALUE';

/**
 * Checks `row` against `table`'s rules and returns every refusal the server
 * would answer the write with, in the server's order: per column, the
 * declared rules (`required`, length, range, step, pattern, input type, enum
 * values), then the type-derived checks. An empty array means the client
 * found nothing to refuse.
 *
 * `required` follows the server: on `insert` a required field must be sent
 * and not blank; on `update` it is checked only when the row sends it, so a
 * partial update never has to repeat untouched required fields. A field the
 * row does not send is not checked otherwise. A column the table does not
 * list (one the caller may not see) is not checked: the server arbitrates.
 *
 * @param table - The table's rules (`usePolicy(table).rules`). `undefined`
 *   while they load: nothing is checked.
 * @param row - Values keyed by GraphQL field name, as the write sends them.
 * @param mode - `'insert'` (default) or `'update'`.
 */
export function validateRow(
  table: TableRules | undefined | null,
  row: Record<string, unknown>,
  mode: WriteMode = 'insert',
): FieldValidationError[] {
  if (!table) return [];
  const errors: FieldValidationError[] = [];
  for (const column of table.columns) {
    const present =
      Object.prototype.hasOwnProperty.call(row, column.graphQlName) &&
      row[column.graphQlName] !== undefined;
    errors.push(...checkColumn(column, present, row[column.graphQlName], mode));
  }
  return errors;
}

/**
 * Checks one value the write sends for `column`, as {@link validateRow} would
 * inside a row. Use it for a single input or grid cell.
 *
 * @param mode - Defaults to `'update'`: the value is sent, so `required`
 *   refuses only a blank.
 */
export function validateField(
  column: ColumnRules,
  value: unknown,
  mode: WriteMode = 'update',
): FieldValidationError[] {
  return checkColumn(column, value !== undefined, value, mode);
}

/**
 * Joins refusals the way the server joins them into one GraphQL error
 * message: a space after a sentence, `; ` after anything else.
 */
export function validationMessage(
  errors: readonly { readonly message: string }[],
): string {
  return errors.reduce(
    (text, { message }) =>
      text ? text + (/[.!?]$/.test(text) ? ' ' : '; ') + message : message,
    '',
  );
}

/**
 * The code the server answers a write with for these refusals:
 * `INVALID_VALUE` when every one is type-derived, else
 * `BIFROST_EXECUTION_ERROR`.
 */
export function validationCode(
  errors: readonly FieldValidationError[],
): ValidationErrorCode {
  return errors.length > 0 && errors.every((e) => e.code === TYPE_DERIVED)
    ? TYPE_DERIVED
    : DECLARED;
}

function checkColumn(
  column: ColumnRules,
  present: boolean,
  value: unknown,
  mode: WriteMode,
): FieldValidationError[] {
  const field = column.graphQlName;
  const errors: FieldValidationError[] = [];
  const declared = (message: string) =>
    errors.push({ field, message, code: DECLARED });
  const typeDerived = (message: string) =>
    errors.push({ field, message, code: TYPE_DERIVED });

  if (column.required && (mode === 'insert' || present)) {
    if (!present || isMissing(value)) declared(`${field} is required.`);
  }
  if (!present || value === null || value === undefined) return errors;

  const text = valueText(value);
  // Blank text skips the rules below, as the server's do, but not the enum list:
  // the column would store it, and it is not a listed value.
  if (isMissing(value)) {
    checkEnum(column, field, text, declared);
    return errors;
  }

  // Length: the server measures the value's string form, whatever its type,
  // in the column's own unit (MySQL's VARCHAR(10) holds ten characters even
  // when they take thirteen UTF-16 units).
  if (text !== undefined) {
    const length = textLength(text, column.lengthUnit);
    if (isPositive(column.minLength) && length < column.minLength) {
      declared(`${field} must be at least ${column.minLength} characters.`);
    }
    if (isPositive(column.maxLength) && length > column.maxLength) {
      declared(`${field} must be at most ${column.maxLength} characters.`);
    }
  }

  checkRange(column, field, value, declared);

  if (column.pattern) {
    const matcher = patternMatcher(column.pattern);
    if (matcher && !matcher.test(text ?? '')) {
      declared(column.patternMessage || `${field} is invalid.`);
    }
  }

  if (text) {
    const inputType = (column.inputType ?? '').toLowerCase();
    if (inputType === 'email' && !isValidEmail(text)) {
      declared(`${field} must be a valid email address.`);
    } else if (inputType === 'url' && !isValidUrl(text)) {
      declared(`${field} must be a valid URL.`);
    }
  }

  checkEnum(column, field, text, declared);

  checkTypeDerived(column, field, value, typeDerived);
  return errors;
}

/**
 * The enum list, as the server checks it: on a numeric field (Int, Short,
 * Byte, BigInt, Float, Decimal) the list is a set of numbers, so `1.0` is the
 * listed `1`; any other field compares the text exactly.
 */
function checkEnum(
  column: ColumnRules,
  field: string,
  text: string | undefined,
  declared: (message: string) => void,
): void {
  if (
    !column.enumValues ||
    column.enumValues.length === 0 ||
    text === undefined
  )
    return;
  const number = NUMERIC_SCALARS.has(baseScalar(column.paramType))
    ? canonicalNumber(text)
    : undefined;
  const listed =
    number !== undefined
      ? column.enumValues.some((entry) => canonicalNumber(entry) === number)
      : column.enumValues.includes(text);
  if (!listed) {
    declared(`${field} must be one of: ${column.enumValues.join(', ')}.`);
  }
}

const NUMERIC_SCALARS = new Set([
  'Int',
  'Short',
  'Byte',
  'BigInt',
  'Float',
  'Decimal',
]);

/**
 * Number text (optional sign, decimal point and exponent, as the server's
 * enum check reads it) in one exact form: significant digits and the decimal
 * point's position. Exact, so a BigInt past 2^53 still compares honestly.
 */
function canonicalNumber(text: string): string | undefined {
  const match = /^([+-]?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/.exec(text);
  if (!match) return undefined;
  const [, sign, whole, fraction = '', exponent] = match;
  if (whole === '' && fraction === '') return undefined;
  const all = whole + fraction;
  const significant = all.replace(/^0+/, '');
  const point =
    whole.length + Number(exponent ?? 0) - (all.length - significant.length);
  // Trailing zeros by index: an unanchored `/0+$/` rescans every run of
  // zeros to its end, quadratic on `1000…01` (CodeQL js/polynomial-redos).
  let end = significant.length;
  while (end > 0 && significant.charCodeAt(end - 1) === 48) end--;
  const digits = significant.slice(0, end);
  if (digits === '') return '0';
  return `${sign === '-' ? '-' : ''}${digits}e${point}`;
}

/** Blank as the server reads it: null, or text that is empty or whitespace. */
function isMissing(value: unknown): boolean {
  return (
    value === null || (typeof value === 'string' && value.trim().length === 0)
  );
}

function isPositive(value: number | null | undefined): value is number {
  return typeof value === 'number' && value > 0;
}

/** The value's string form, as the server's `Convert.ToString` would read it. */
function valueText(value: unknown): string | undefined {
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'bigint') {
    return String(value);
  }
  if (typeof value === 'boolean') return value ? 'True' : 'False';
  if (value instanceof Date) return value.toISOString();
  return undefined;
}

function checkRange(
  column: ColumnRules,
  field: string,
  value: unknown,
  declared: (message: string) => void,
): void {
  // Date bounds compare dates; anything else compares as a decimal. A bound
  // that parses neither way is ignored, as the server ignores it.
  const minDate = wallClock(column.min);
  const maxDate = wallClock(column.max);
  if (minDate !== undefined || maxDate !== undefined) {
    const instant =
      value instanceof Date
        ? value.getTime()
        : typeof value === 'string'
          ? wallClock(value)
          : undefined;
    if (instant !== undefined) {
      if (minDate !== undefined && instant < minDate) {
        declared(`${field} must be on or after ${dateText(column.min!)}.`);
      }
      if (maxDate !== undefined && instant > maxDate) {
        declared(`${field} must be on or before ${dateText(column.max!)}.`);
      }
      return;
    }
  }

  const numeric = decimalOf(value);
  if (numeric === undefined) return;
  const min = decimalOf(column.min);
  const max = decimalOf(column.max);
  if (min !== undefined && numeric < min) {
    declared(`${field} must be at least ${decimalText(column.min!)}.`);
  }
  if (max !== undefined && numeric > max) {
    declared(`${field} must be at most ${decimalText(column.max!)}.`);
  }
  const step = decimalOf(column.step);
  if (step !== undefined && step > 0) {
    const steps = (numeric - (min ?? 0)) / step;
    if (Math.abs(steps - Math.round(steps)) > 0.0000001) {
      declared(
        `${field} must be in increments of ${decimalText(column.step!)}.`,
      );
    }
  }
}

/** Whole-number ranges per GraphQL scalar; BigInt is checked as text. */
const INTEGER_RANGES: Record<string, { min: number; max: number }> = {
  Int: { min: -2147483648, max: 2147483647 },
  Short: { min: -32768, max: 32767 },
  Byte: { min: 0, max: 255 },
};
const BIGINT_MIN = -(2n ** 63n);
const BIGINT_MAX = 2n ** 63n - 1n;

/**
 * The whole numbers a column's GraphQL integer scalar (`Int`, `Short`, `Byte`,
 * `BigInt`, with or without `!`) accepts, or `undefined` for any other scalar.
 * A value outside it is refused by the server before the database sees it:
 * as a write's validation error, or, as a query variable, as a GraphQL
 * conversion error. Check typed key text against it first (`Go to record`).
 */
export function integerRange(
  paramType: string | null | undefined,
): { min: bigint; max: bigint } | undefined {
  const scalar = baseScalar(paramType);
  if (scalar === 'BigInt') return { min: BIGINT_MIN, max: BIGINT_MAX };
  const range = INTEGER_RANGES[scalar];
  return range ? { min: BigInt(range.min), max: BigInt(range.max) } : undefined;
}
const FRACTIONAL_SCALARS = new Set(['Float', 'Decimal']);

function checkTypeDerived(
  column: ColumnRules,
  field: string,
  value: unknown,
  typeDerived: (message: string) => void,
): void {
  const temporal = temporalKindOf(column.dbType);
  if (temporal) {
    if (typeof value === 'string' && !parsesAsTemporal(temporal, value)) {
      const noun =
        temporal === 'datetime'
          ? 'date/time'
          : temporal === 'date'
            ? 'date'
            : 'time';
      typeDerived(`${field} must be a valid ${noun} (ISO 8601).`);
    }
    return;
  }

  // The server's SchemaDerivedValueValidator.ValidateIdentifierText: GUID,
  // network-address and PostgreSQL interval columns take text, refused here as
  // there rather than by the engine's generic error (H-30).
  const identifier = identifierKindOf(column.dbType);
  if (identifier && typeof value === 'string' && value.trim() !== '') {
    const text = value.trim();
    if (
      identifier === 'guid' &&
      !GUID_TEXT.test(text) &&
      !POSTGRES_UUID_TEXT.test(text)
    ) {
      typeDerived(
        `${field} must be a valid GUID (for example 3f2504e0-4f89-11d3-9a0c-0305e82c3301).`,
      );
    } else if (identifier === 'inet' && !isNetworkAddress(text)) {
      typeDerived(
        `${field} must be a valid IP address (for example 192.168.0.1 or 10.0.0.0/8).`,
      );
    } else if (identifier === 'interval' && !INTERVAL_TEXT.test(text)) {
      typeDerived(
        `${field} must be a valid interval (for example 1 day 02:30:00, 3 hours or P1DT2H30M).`,
      );
    }
    return;
  }

  const scalar = baseScalar(column.paramType);
  if (scalar === 'BigInt') {
    const text = typeof value === 'bigint' ? String(value) : valueText(value);
    if (text === undefined || typeof value === 'boolean') return;
    const trimmed = text.trim();
    if (!/^[+-]?\d+$/.test(trimmed)) {
      typeDerived(`${field} must be a whole number.`);
      return;
    }
    const big = BigInt(trimmed);
    if (big < BIGINT_MIN || big > BIGINT_MAX) {
      typeDerived(`${field} must be between ${BIGINT_MIN} and ${BIGINT_MAX}.`);
    }
    return;
  }

  const range = INTEGER_RANGES[scalar];
  if (range) {
    if (typeof value === 'boolean') return;
    const numeric = decimalOf(value);
    if (numeric === undefined) {
      if (typeof value === 'string') {
        typeDerived(`${field} must be a whole number.`);
      }
      return;
    }
    if (!Number.isInteger(numeric)) {
      typeDerived(`${field} must be a whole number.`);
    } else if (numeric < range.min || numeric > range.max) {
      typeDerived(`${field} must be between ${range.min} and ${range.max}.`);
    }
    return;
  }

  if (FRACTIONAL_SCALARS.has(scalar) && typeof value === 'string') {
    if (decimalOf(value) === undefined) {
      typeDerived(`${field} must be a number.`);
      return;
    }
  }

  // Declared precision: only the integer part can overflow; excess fraction
  // digits round on write, so they pass (as on the server).
  if (typeof column.precision === 'number') {
    const digits = integerDigits(value);
    const allowed = Math.max(column.precision - (column.scale ?? 0), 0);
    if (digits !== undefined && digits > allowed) {
      typeDerived(
        `${field} must have at most ${allowed} digits before the decimal point.`,
      );
    }
  }
}

/** .NET `Guid.TryParse`'s D, N, B and P forms: hyphens optional, braces or parentheses. */
const GUID_TEXT =
  /^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|\{[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\}|\([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\))$/i;

/**
 * PostgreSQL's uuid input beyond those forms: 32 hex digits with a hyphen
 * allowed after any group of four, optionally in braces. The server's
 * SchemaDerivedValueValidator accepts it too.
 */
const POSTGRES_UUID_TEXT =
  /^(?:[0-9a-f]{4}(?:-?[0-9a-f]{4}){7}|\{[0-9a-f]{4}(?:-?[0-9a-f]{4}){7}\})$/i;

function identifierKindOf(
  dbType: string | null | undefined,
): 'guid' | 'inet' | 'interval' | undefined {
  const normalized = (dbType ?? '').trim().toLowerCase();
  const paren = normalized.indexOf('(');
  const base = paren >= 0 ? normalized.slice(0, paren).trimEnd() : normalized;
  if (base === 'uniqueidentifier' || base === 'uuid') return 'guid';
  if (base === 'inet' || base === 'cidr') return 'inet';
  if (base === 'interval') return 'interval';
  return undefined;
}

// PostgreSQL's interval input, the server's SchemaDerivedValueValidator.IntervalText
// rule: `[@] quantity unit [quantity unit ...] [ago]` (a quantity is a signed
// number with an optional unit, a time 10:00:05.5 or a year-month pair 1-2),
// or ISO 8601 with designators (P1Y2M3DT4H5M6S, PT1H) or in the alternative
// form (P0001-02-03T04:05:06). Broad on purpose: refusing text the engine
// would read is worse than letting it refuse.
const INTERVAL_NUMBER = String.raw`[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)`;
const INTERVAL_UNIT =
  String.raw`(?:microseconds?|milliseconds?|seconds?|minutes?|hours?|days?|weeks?|months?|years?|decades?|centur(?:y|ies)|millenni(?:um|ums|a)` +
  String.raw`|usecs?|us|msecs?|ms|secs?|s|mins?|m|hrs?|h|d|w|mons?|yrs?|y|decs?|cent|c|mils?)`;
const INTERVAL_TOKEN =
  String.raw`(?:[+-]?[0-9]+:[0-9]+(?::[0-9]+(?:\.[0-9]*)?)?|[+-]?[0-9]+-[0-9]+|` +
  INTERVAL_NUMBER +
  String.raw`(?:\s*` +
  INTERVAL_UNIT +
  ')?)';
const INTERVAL_ISO_N = INTERVAL_NUMBER;
const INTERVAL_ISO_DATE = `(?:${INTERVAL_ISO_N}Y(?:${INTERVAL_ISO_N}M)?(?:${INTERVAL_ISO_N}W)?(?:${INTERVAL_ISO_N}D)?|${INTERVAL_ISO_N}M(?:${INTERVAL_ISO_N}W)?(?:${INTERVAL_ISO_N}D)?|${INTERVAL_ISO_N}W(?:${INTERVAL_ISO_N}D)?|${INTERVAL_ISO_N}D)`;
const INTERVAL_ISO_TIME = `T(?:${INTERVAL_ISO_N}H(?:${INTERVAL_ISO_N}M)?(?:${INTERVAL_ISO_N}S)?|${INTERVAL_ISO_N}M(?:${INTERVAL_ISO_N}S)?|${INTERVAL_ISO_N}S)`;
const INTERVAL_TEXT = new RegExp(
  String.raw`^(?:@\s*)?${INTERVAL_TOKEN}(?:\s+${INTERVAL_TOKEN})*(?:\s+ago)?$` +
    `|^P(?:${INTERVAL_ISO_DATE}(?:${INTERVAL_ISO_TIME})?|${INTERVAL_ISO_TIME})$` +
    String.raw`|^P[0-9]+-[0-9]+-[0-9]+(?:T[0-9]+:[0-9]+:[0-9]+(?:\.[0-9]*)?)?$`,
  'i',
);

function isIpv4(text: string): boolean {
  const parts = text.split('.');
  return (
    parts.length === 4 &&
    parts.every((p) => /^\d{1,3}$/.test(p) && Number(p) <= 255)
  );
}

function isIpv6(text: string): boolean {
  if (!/^[0-9a-f:.]+$/i.test(text) || !text.includes(':')) return false;
  const halves = text.split('::');
  if (halves.length > 2) return false;
  const groups = (part: string) => (part === '' ? [] : part.split(':'));
  const all = halves.flatMap(groups);
  const last = all.at(-1);
  const embeddedV4 = last !== undefined && last.includes('.');
  if (embeddedV4 && !isIpv4(last)) return false;
  const hex = embeddedV4 ? all.slice(0, -1) : all;
  if (!hex.every((g) => /^[0-9a-f]{1,4}$/i.test(g))) return false;
  const count = hex.length + (embeddedV4 ? 2 : 0);
  return halves.length === 2 ? count < 8 : count === 8;
}

/** An IPv4 or IPv6 address, with an optional `/prefix`, as `inet`/`cidr` take it. */
function isNetworkAddress(text: string): boolean {
  const slash = text.indexOf('/');
  const address = slash >= 0 ? text.slice(0, slash) : text;
  const v4 = isIpv4(address);
  if (!v4 && !isIpv6(address)) return false;
  if (slash < 0) return true;
  const prefix = text.slice(slash + 1);
  return /^\d{1,3}$/.test(prefix) && Number(prefix) <= (v4 ? 32 : 128);
}

function baseScalar(paramType: string | null | undefined): string {
  return (paramType ?? '').replace(/!$/, '').trim();
}

type TemporalKind = 'datetime' | 'date' | 'time';

/** The server's `ValidationRules.TemporalKindOf`, from the database type name. */
function temporalKindOf(
  dbType: string | null | undefined,
): TemporalKind | undefined {
  const normalized = (dbType ?? '').trim().toLowerCase();
  const paren = normalized.indexOf('(');
  const base = paren >= 0 ? normalized.slice(0, paren).trimEnd() : normalized;
  if (
    base === 'datetimeoffset' ||
    base === 'datetime' ||
    base === 'datetime2' ||
    base === 'smalldatetime' ||
    normalized.startsWith('timestamp')
  ) {
    return 'datetime';
  }
  if (base === 'date') return 'date';
  if (normalized.startsWith('time')) return 'time';
  return undefined;
}

function parsesAsTemporal(kind: TemporalKind, text: string): boolean {
  const trimmed = text.trim();
  if (kind === 'time') {
    return /^(\d+\.)?\d{1,2}:\d{2}(:\d{2}(\.\d+)?)?$/.test(trimmed);
  }
  return trimmed.length > 0 && !Number.isNaN(Date.parse(trimmed));
}

const ISO_DATE =
  /^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,3})\d*)?)?)?/;

/**
 * The wall-clock instant of an ISO date or date-time, ignoring any zone
 * suffix: the server compares `DateTime` ticks, which do not carry the zone.
 */
function wallClock(text: string | null | undefined): number | undefined {
  if (typeof text !== 'string') return undefined;
  const match = ISO_DATE.exec(text.trim());
  if (!match) return undefined;
  const [, y, mo, d, h, mi, s, ms] = match;
  const instant = Date.UTC(
    Number(y),
    Number(mo) - 1,
    Number(d),
    Number(h ?? 0),
    Number(mi ?? 0),
    Number(s ?? 0),
    Number((ms ?? '0').padEnd(3, '0')),
  );
  return Number.isNaN(instant) ? undefined : instant;
}

/** A date bound as the server prints it (`yyyy-MM-dd`). */
function dateText(bound: string): string {
  return bound.trim().slice(0, 10);
}

const DECIMAL_TEXT = /^[+-]?(\d+(\.\d*)?|\.\d+)$/;

/**
 * A number the server's `decimal.TryParse(NumberStyles.Number)` would read:
 * plain decimal text with an optional sign, thousands separators and
 * surrounding spaces. No exponents.
 */
function decimalOf(value: unknown): number | undefined {
  if (typeof value === 'number')
    return Number.isFinite(value) ? value : undefined;
  if (typeof value === 'bigint') return Number(value);
  if (typeof value !== 'string') return undefined;
  const text = value.trim().replace(/,/g, '');
  return DECIMAL_TEXT.test(text) ? Number(text) : undefined;
}

/** A numeric bound as the server prints the parsed decimal. */
function decimalText(bound: string): string {
  const text = bound.trim().replace(/,/g, '');
  if (!DECIMAL_TEXT.test(text)) return bound.trim();
  const negative = text.startsWith('-');
  const unsigned = text.replace(/^[+-]/, '');
  const [whole, fraction] = unsigned.split('.');
  const integer = whole.replace(/^0+(?=\d)/, '') || '0';
  const body =
    fraction !== undefined && fraction !== ''
      ? `${integer}.${fraction}`
      : integer;
  return negative && /[1-9]/.test(body) ? `-${body}` : body;
}

/** Digits before the decimal point, counted on the text so nothing rounds. */
function integerDigits(value: unknown): number | undefined {
  const text =
    typeof value === 'number' || typeof value === 'bigint'
      ? String(value)
      : typeof value === 'string'
        ? value.trim().replace(/,/g, '')
        : undefined;
  if (text === undefined || !DECIMAL_TEXT.test(text)) return undefined;
  const whole = text.replace(/^[+-]/, '').split('.')[0];
  return whole.replace(/^0+/, '').length;
}

const patternCache = new Map<string, RegExp | null>();

/**
 * The matcher for a declared pattern, anchored as `^(?:pattern)$` exactly as
 * the server anchors it (a full-string match even when the pattern starts
 * with `^`). A pattern JavaScript cannot compile is left to the server.
 */
function patternMatcher(pattern: string): RegExp | null {
  let matcher = patternCache.get(pattern);
  if (matcher === undefined) {
    try {
      matcher = new RegExp(`^(?:${pattern})$`);
    } catch {
      matcher = null;
    }
    patternCache.set(pattern, matcher);
  }
  return matcher;
}

/**
 * Approximates the server's `MailAddress(value).Address == value`: one
 * addr-spec, no display name, no whitespace, a dotted domain.
 */
function isValidEmail(value: string): boolean {
  if (/\s/.test(value)) return false;
  const at = value.lastIndexOf('@');
  if (at <= 0 || at === value.length - 1) return false;
  const domain = value.slice(at + 1);
  return (
    domain.includes('.') && !domain.startsWith('.') && !domain.endsWith('.')
  );
}

/** The server's `Uri.TryCreate(Absolute)` restricted to http and https. */
function isValidUrl(value: string): boolean {
  try {
    const url = new URL(value);
    return url.protocol === 'http:' || url.protocol === 'https:';
  } catch {
    return false;
  }
}
