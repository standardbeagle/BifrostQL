import type { ExportFormatter } from '../hooks/use-bifrost-table.types';
import { readField } from './field-path';

const FORMULA_START = /^[=+\-@\t\r]/;
// `\d+(?:\.\d*)?`, not `\d+\.?\d*`: the latter splits a digit run between its
// two `\d` at every position, so an exported cell of `-` and many digits
// ending in a letter backtracked quadratically (CodeQL js/polynomial-redos).
const PLAIN_NUMBER = /^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?$/;

/**
 * Neutralise a cell a spreadsheet would run as a formula (CSV injection):
 * text starting with `=`, `+`, `-`, `@`, a tab or a carriage return gets a
 * leading `'`, per the OWASP guidance, so Excel, LibreOffice and Sheets
 * show it as text. A plain number such as `-5` is left alone: it cannot
 * call anything, and prefixing it would turn every negative into text.
 */
export function neutralizeFormula(text: string): string {
  return FORMULA_START.test(text) && !PLAIN_NUMBER.test(text)
    ? `'${text}`
    : text;
}

export function escapeCsvValue(value: unknown): string {
  if (value === null || value === undefined) return '';
  const str = neutralizeFormula(String(value));
  if (
    str.includes(',') ||
    str.includes('"') ||
    str.includes('\n') ||
    str.includes('\r')
  ) {
    return `"${str.replace(/"/g, '""')}"`;
  }
  return str;
}

export function formatExportValue(
  value: unknown,
  field: string,
  row: Record<string, unknown>,
  formatters?: Record<string, ExportFormatter>,
): string {
  if (formatters?.[field]) {
    return formatters[field](value, field, row);
  }
  if (value === null || value === undefined) return '';
  return String(value);
}

export function rowsToCsv(
  rows: Record<string, unknown>[],
  fields: string[],
  headers: string[],
  formatters?: Record<string, ExportFormatter>,
): string {
  const headerLine = headers.map(escapeCsvValue).join(',');
  const dataLines = rows.map((row) =>
    fields
      .map((field) =>
        escapeCsvValue(
          formatExportValue(readField(row, field), field, row, formatters),
        ),
      )
      .join(','),
  );
  return [headerLine, ...dataLines].join('\n');
}

export function rowsToTsv(
  rows: Record<string, unknown>[],
  fields: string[],
  headers: string[],
  formatters?: Record<string, ExportFormatter>,
): string {
  // Pasted or opened in a spreadsheet, a TSV cell runs as a formula too.
  const cell = (text: string) => neutralizeFormula(text).replace(/\t/g, ' ');
  const headerLine = headers.map(cell).join('\t');
  const dataLines = rows.map((row) =>
    fields
      .map((field) =>
        cell(formatExportValue(readField(row, field), field, row, formatters)),
      )
      .join('\t'),
  );
  return [headerLine, ...dataLines].join('\n');
}

export function rowsToJson(
  rows: Record<string, unknown>[],
  fields: string[],
  formatters?: Record<string, ExportFormatter>,
): string {
  const filtered = rows.map((row) => {
    const obj: Record<string, unknown> = {};
    for (const field of fields) {
      if (formatters?.[field]) {
        obj[field] = formatters[field](readField(row, field), field, row);
      } else {
        obj[field] = readField(row, field);
      }
    }
    return obj;
  });
  return JSON.stringify(filtered, null, 2);
}

/** Throws where a file cannot be downloaded: a server, React Native. */
export function assertCanDownload(): void {
  if (typeof window === 'undefined' || typeof document === 'undefined') {
    throw new Error(
      'Cannot write the export file: there is no document to download it with.',
    );
  }
}

/** Saves `content` as a file the browser downloads; throws with no document. */
export function triggerDownload(
  content: string,
  filename: string,
  mimeType: string,
): void {
  assertCanDownload();
  const blob = new Blob([content], { type: mimeType });
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = filename;
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  URL.revokeObjectURL(url);
}
