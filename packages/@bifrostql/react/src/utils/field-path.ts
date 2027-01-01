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

/**
 * The one value a row has for a `groupBy` field: a column, or a dotted path
 * through to-one relations (`client.name`). A path through a list (a
 * to-many relation, `contacts.name`) has no single value per row, so it
 * throws rather than give each row a group of its own.
 */
export function readGroupField(
  row: Record<string, unknown>,
  field: string,
): unknown {
  if (field in row || !field.includes('.')) return row[field];
  let value: unknown = row;
  for (const segment of field.split('.')) {
    if (value === null || value === undefined) return undefined;
    if (Array.isArray(value)) throw listGroupError(field);
    if (typeof value !== 'object') return undefined;
    const link = value as Record<string, unknown>;
    // The server answers a to-many link as a page: `{ total, data: [...] }`.
    if (!(segment in link) && Array.isArray(link.data)) {
      throw listGroupError(field);
    }
    value = link[segment];
  }
  if (Array.isArray(value)) throw listGroupError(field);
  return value;
}

function listGroupError(field: string): Error {
  return new Error(
    `groupBy field "${field}" reads through a list (a to-many relation), so a row has no single value to group by. ` +
      'Group by a column or a path through to-one relations.',
  );
}
