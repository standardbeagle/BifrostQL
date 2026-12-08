import { isGraphqlName } from './graphql-identifiers';

/**
 * The introspection read of a table's sort-enum members:
 * `__type(name: "<Table>SortEnum") { enumValues { name } }`. The type name
 * travels as the `$name` variable; build it with {@link sortEnumTypeName}.
 */
export const SORT_MEMBERS_QUERY =
  'query SortMembers($name: String!) { __type(name: $name) { enumValues { name } } }';

/** The server's sort enum for a table: `<GraphQlName>SortEnum`. Null for an invalid name. */
export function sortEnumTypeName(table: string): string | null {
  return isGraphqlName(table) ? `${table}SortEnum` : null;
}

/** The answer of {@link SORT_MEMBERS_QUERY}. */
export interface SortMembersAnswer {
  __type?: { enumValues?: Array<{ name: string }> | null } | null;
}

/** The member names of a {@link SORT_MEMBERS_QUERY} answer, or null when it holds none. */
export function readSortMembers(
  answer: SortMembersAnswer | null | undefined,
): ReadonlySet<string> | null {
  const values = answer?.__type?.enumValues;
  return values ? new Set(values.map((value) => value.name)) : null;
}

/**
 * A foreign-key column that shows its linked row's label: `link` is the
 * to-one relationship field (`customer`), `labelColumn` the linked table's
 * label column (`name`), `keyColumns` the FK columns on this table, in order
 * (`customer_id`).
 */
export interface LabelSortLink {
  link: string;
  labelColumn: string;
  keyColumns: readonly string[];
}

/**
 * The sort tokens for a foreign-key column that shows its linked row's label,
 * so the rows come back in the order the user reads: the server's
 * `<link>__<labelColumn>_<dir>` member (a scoped sub-query over the linked
 * table, in the ORDER BY), then the FK columns in the same direction, so rows
 * whose labels tie keep a stable order and rows of one linked row stay
 * together. When the server does not offer the member (`members` null: not
 * read, introspection off, or a name the server leaves out as ambiguous), the
 * FK columns alone, which is the key order the column sorted by before.
 */
export function labelSortTokens(
  link: LabelSortLink,
  direction: 'asc' | 'desc',
  members: ReadonlySet<string> | null,
): string[] {
  const keys = link.keyColumns.map((column) => `${column}_${direction}`);
  if (!isGraphqlName(link.link) || !isGraphqlName(link.labelColumn))
    return keys;
  const member = `${link.link}__${link.labelColumn}`;
  return members?.has(`${member}_asc`)
    ? [`${member}_${direction}`, ...keys]
    : keys;
}
