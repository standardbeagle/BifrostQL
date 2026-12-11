/** Detected content type for smart rendering */
export type ContentKind = 'json' | 'xml' | 'php-serialized' | 'binary' | 'longtext' | 'text';

const binaryDbTypes = new Set(['binary', 'varbinary', 'image', 'blob', 'tinyblob', 'mediumblob', 'longblob', 'bytea']);
const longTextDbTypes = new Set(['text', 'ntext', 'xml']);
const jsonDbTypes = new Set(['json', 'jsonb']);
const largeTextDbTypes = new Set(['text', 'ntext', 'tinytext', 'mediumtext', 'longtext', 'xml', 'clob', 'nclob']);

/**
 * The dbType without its first `(` through its last `)`: `varchar(max)` is
 * `varchar`. Index arithmetic, not `/\(.*\)/`, which rescanned the rest of
 * the string from every `(` and went quadratic on a type with many `(` and no
 * `)` (CodeQL js/polynomial-redos).
 */
function stripTypeArguments(dbType: string): string {
    const open = dbType.indexOf('(');
    const close = dbType.lastIndexOf(')');
    return open >= 0 && close > open ? dbType.slice(0, open) + dbType.slice(close + 1) : dbType;
}

/** Check if a dbType is a binary/blob type */
export function isBinaryDbType(dbType: string): boolean {
    return binaryDbTypes.has(stripTypeArguments(dbType.toLowerCase()));
}

/**
 * A SQL Server rowversion: an 8-byte row counter, base64 on the wire like
 * every binary value. The catalog spells it `timestamp`, which on MySQL and
 * SQLite is a date-time; the server maps the SQL Server one to `String` and
 * the date-time to `DateTime`, so the paramType tells them apart (H-40).
 */
export function isRowVersionColumn(col: { dbType: string; paramType?: string }): boolean {
    const base = stripTypeArguments(col.dbType.toLowerCase()).trim();
    if (base === 'rowversion') return true;
    return base === 'timestamp' && /^string!?$/i.test((col.paramType ?? '').trim());
}

/** A binary column: a binary/blob dbType, or a SQL Server rowversion. */
export function isBinaryColumn(col: { dbType: string; paramType?: string }): boolean {
    return isBinaryDbType(col.dbType) || isRowVersionColumn(col);
}

/** A base64 value as `0x` and upper-case hex, as SQL Server prints a rowversion. */
export function binaryHex(base64: string): string {
    let bytes: string;
    try {
        bytes = atob(base64);
    } catch {
        return base64;
    }
    let hex = '0x';
    for (let i = 0; i < bytes.length; i++) hex += bytes.charCodeAt(i).toString(16).padStart(2, '0').toUpperCase();
    return hex;
}

/** Check if a dbType is a native JSON type (json, jsonb). */
export function isJsonDbType(dbType: string): boolean {
    return jsonDbTypes.has(stripTypeArguments(dbType.toLowerCase()));
}

/** Column-level JSON check: native JSON dbType or the JSON GraphQL scalar. */
export function isJsonColumn(col: { dbType: string; paramType?: string }): boolean {
    return isJsonDbType(col.dbType) || col.paramType === 'JSON';
}

/** Check if a dbType is a long text type (text, ntext, varchar(max), xml) */
export function isLongTextDbType(dbType: string): boolean {
    const normalized = dbType.toLowerCase();
    const base = stripTypeArguments(normalized);
    if (longTextDbTypes.has(base)) return true;
    if (normalized.includes('(max)')) return true;
    return false;
}

/**
 * Column-level "large value" check for fetch-on-demand decisions (grid SELECT
 * exclusion, sortability, content-viewer cells). Prefers the server's
 * dialect-decided `dbColumnSchema.isLargeValue` flag; the dbType-name fallback
 * exists only for servers that predate the flag. The name heuristic is WRONG on
 * PostgreSQL and SQLite — `text` is their ordinary string type, not a LOB — which
 * is exactly why the server flag is authoritative when present.
 */
export function isLargeValueColumn(col: { dbType: string; isLargeValue?: boolean }): boolean {
    if (typeof col.isLargeValue === 'boolean') return col.isLargeValue;
    return isBinaryDbType(col.dbType) || isLongTextDbType(col.dbType);
}

/**
 * Whether a dbType is a large TEXT type on some engine: MySQL's TEXT family,
 * SQL Server's text/ntext and (n)varchar(max), xml, CLOB. Never a binary type
 * (`varbinary(max)` is binary).
 */
export function isLargeTextDbType(dbType: string): boolean {
    if (isBinaryDbType(dbType)) return false;
    const normalized = dbType.toLowerCase();
    const base = stripTypeArguments(normalized).trim();
    if (largeTextDbTypes.has(base)) return true;
    return normalized.includes('(max)') && (base === 'varchar' || base === 'nvarchar');
}


/**
 * Whether the grid leaves a column out of its page SELECT and shows a "content"
 * badge until it is expanded: a large value that is not text (blob, bytea,
 * varbinary(max), image), which a cell cannot show anyway.
 *
 * Large text (MySQL TEXT/LONGTEXT, SQL Server nvarchar(max)/ntext, xml) is
 * selected and shown inline, truncated, with the expander, as PostgreSQL and
 * SQLite `text` always were. Deferring it put the same italic "content" badge
 * on every row, NULLs included, so the column could not be read or scanned and
 * NULL looked like text (R1-01). {@link isLargeValueColumn} still decides what
 * cannot be sorted or edited inline.
 */
export function isDeferredGridColumn(col: { dbType: string; isLargeValue?: boolean }): boolean {
    return isLargeValueColumn(col) && !isLargeTextDbType(col.dbType);
}

/** Detect content kind from a string value and optional dbType hint */
export function detectContentKind(value: string, dbType?: string): ContentKind {
    // The declared type first: an empty or NULL blob is still binary. Checked
    // after the emptiness test, a NULL varbinary opened as "Text 0 chars" with
    // Edit, and saving it wrote UTF-16 text into the column (H-36).
    if (dbType && isBinaryDbType(dbType)) return 'binary';

    if (!value) return 'text';

    // Native JSON columns (json/jsonb) are JSON by declaration — trust the
    // schema even when the serialized value doesn't pass the bracket heuristic
    // (e.g. a JSON scalar string, or a top-level number/string value).
    if (dbType && isJsonDbType(dbType)) return 'json';

    const trimmed = value.trimStart();

    // JSON detection
    if ((trimmed.startsWith('{') && trimmed.endsWith('}')) ||
        (trimmed.startsWith('[') && trimmed.endsWith(']'))) {
        try {
            JSON.parse(trimmed);
            return 'json';
        } catch { /* not valid JSON */ }
    }

    // XML detection
    if (trimmed.startsWith('<?xml') || (trimmed.startsWith('<') && trimmed.includes('</') && trimmed.endsWith('>'))) {
        return 'xml';
    }

    // PHP serialized detection: a:2:{...} s:5:"hello" i:42; O:8:"stdClass":1:{...}
    if (/^[aOsidb]:\d+[:{;]/.test(trimmed)) {
        return 'php-serialized';
    }

    // Long text heuristic
    if (value.length > 200 || value.includes('\n')) return 'longtext';

    return 'text';
}

/** Max characters to show in a table cell before truncating */
export const CELL_TRUNCATE = 80;

/** Truncate text for table cell display */
export function truncateForCell(value: string): string {
    if (value.length <= CELL_TRUNCATE) return value;
    return value.slice(0, CELL_TRUNCATE) + '...';
}

/**
 * The number of bytes a base64 value decodes to. The `=` padding carries no
 * bytes: `AA==` is one byte, not three.
 */
export function binaryByteLength(base64: string): number {
    const padding = base64.endsWith('==') ? 2 : base64.endsWith('=') ? 1 : 0;
    return Math.max(0, Math.floor(base64.length * 3 / 4) - padding);
}

/** Format binary data (base64 string) for display: its size, "16 bytes", "2.4 KB". */
export function formatBinaryPreview(value: string): string {
    const byteLength = binaryByteLength(value);
    if (byteLength < 1024) return `${byteLength} bytes`;
    if (byteLength < 1024 * 1024) return `${(byteLength / 1024).toFixed(1)} KB`;
    return `${(byteLength / (1024 * 1024)).toFixed(1)} MB`;
}

/** What a binary (base64) value actually IS, sniffed from its magic bytes. */
export type SniffedBinary =
    | { kind: 'image'; mime: string; extension: string }
    | { kind: 'pdf'; mime: 'application/pdf'; extension: '.pdf' }
    | { kind: 'unknown'; mime: 'application/octet-stream'; extension: '.bin' };

/**
 * Sniffs an image/document type from the FIRST BYTES of a base64 value — never
 * from a column name or a user-supplied mime string, so a mislabeled blob can
 * only ever downgrade to the generic binary rendering, not upgrade to <img>.
 */
export function sniffBinaryContent(base64: string): SniffedBinary {
    const unknown: SniffedBinary = { kind: 'unknown', mime: 'application/octet-stream', extension: '.bin' };
    let head: string;
    try {
        // 24 base64 chars decode the first 18 bytes — enough for every magic below.
        head = atob(base64.slice(0, 24));
    } catch {
        return unknown;
    }
    const byte = (i: number) => head.charCodeAt(i);
    if (head.length >= 4 && byte(0) === 0x89 && head.slice(1, 4) === 'PNG') return { kind: 'image', mime: 'image/png', extension: '.png' };
    if (head.length >= 3 && byte(0) === 0xff && byte(1) === 0xd8 && byte(2) === 0xff) return { kind: 'image', mime: 'image/jpeg', extension: '.jpg' };
    if (head.slice(0, 4) === 'GIF8') return { kind: 'image', mime: 'image/gif', extension: '.gif' };
    if (head.slice(0, 4) === 'RIFF' && head.slice(8, 12) === 'WEBP') return { kind: 'image', mime: 'image/webp', extension: '.webp' };
    if (head.slice(0, 4) === '%PDF') return { kind: 'pdf', mime: 'application/pdf', extension: '.pdf' };
    return unknown;
}

/** A data: URL for an inline binary preview (only call for sniffed images). */
export function binaryDataUrl(base64: string, mime: string): string {
    return `data:${mime};base64,${base64}`;
}
