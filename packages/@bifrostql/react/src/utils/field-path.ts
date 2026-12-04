/**
 * Read a column or a dotted path (`client.name`) from a row. A key that
 * exists on the row as written wins, so a column whose name contains a dot
 * still reads. Through a list (a one-to-many relation) the path reads each
 * element and returns the values as a list.
 */
export function readField(
  row: Record<string, unknown>,
  field: string,
): unknown {
  if (field in row || !field.includes('.')) return row[field];
  let value: unknown = row;
  for (const segment of field.split('.')) {
    if (value === null || value === undefined) return undefined;
    if (Array.isArray(value)) {
      value = value.map((item) =>
        item && typeof item === 'object'
          ? (item as Record<string, unknown>)[segment]
          : undefined,
      );
      continue;
    }
    if (typeof value !== 'object') return undefined;
    value = (value as Record<string, unknown>)[segment];
  }
  return value;
}

/** Whether `field` reads through a related object rather than a column. */
export function isNestedField(field: string): boolean {
  return field.includes('.');
}
