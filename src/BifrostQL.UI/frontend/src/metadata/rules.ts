/**
 * The Metadata pane's form <-> metadata rule strings.
 *
 * The rules are the profile; the form is a view of the rules it understands. A rule the form
 * understands is one selector `schema.table` or `schema.table.column` (schema may be `*`) whose
 * keys are all ones the form edits, with values the form can show. Any other rule is kept
 * verbatim in `extraRules`, after the generated ones, so nothing the author wrote is dropped.
 *
 * Generated rules are canonical (one rule per table, then one per column, keys in a fixed order),
 * so `formToRules(rulesToForm(rules))` returns canonical rules unchanged, and is idempotent on
 * any other list. This module never decides whether a rule is valid: the server's validation runs
 * the runtime loader (`metadata-validate`).
 */

/** The keys this form writes, exactly as `MetadataKeys` spells them. */
export const KEYS = {
  visibility: 'visibility',
  title: 'title',
  label: 'label',
  description: 'description',
  softDelete: 'soft-delete',
  chatConnector: 'chat-connector',
} as const;

/** The `chat-connector` token that gives a table the assistant's explore and aggregate tools. */
export const EXPLORE_TOKEN = 'explore';

export interface ColumnForm {
  name: string;
  hidden: boolean;
  label: string;
  description: string;
}

export interface TableForm {
  /** The schema as the rule names it: a database schema, or `*` for any. */
  schema: string;
  name: string;
  hidden: boolean;
  /** The name people see for the table. */
  title: string;
  /** The column that labels a row (`label` on a table). */
  label: string;
  description: string;
  /** The soft-delete column, or '' for none. */
  softDelete: string;
  /** The raw `chat-connector` token list (`explore`, `explore,plan`, ...), or '' for none. */
  chatConnector: string;
  columns: ColumnForm[];
}

export interface ProfileForm {
  tables: TableForm[];
  /** Rules the form does not edit, kept verbatim and emitted after the generated ones. */
  extraRules: string[];
}

export const emptyForm = (): ProfileForm => ({ tables: [], extraRules: [] });

const TABLE_KEYS = new Set<string>([KEYS.visibility, KEYS.title, KEYS.label, KEYS.description, KEYS.softDelete, KEYS.chatConnector]);
const COLUMN_KEYS = new Set<string>([KEYS.visibility, KEYS.label, KEYS.description]);

/** Characters a name cannot carry in a selector: the grammar's own punctuation. */
const SELECTOR_PUNCTUATION = /[.,{}*|`]/;

/** Why `name` cannot be written in a rule's selector, or null when it can. */
export function selectorNameProblem(name: string): string | null {
  if (name.trim() !== name || name === '') return 'has leading or trailing spaces';
  if (SELECTOR_PUNCTUATION.test(name)) return 'contains one of . , { } * | `';
  return null;
}

/** Why `value` cannot be written as a rule value, or null when it can. */
export function valueProblem(value: string): string | null {
  if (value.includes('`')) return 'a value cannot contain a backtick (`)';
  if (/[\r\n]/.test(value)) return 'a value must be one line';
  return null;
}

/** A value as the rule writes it: backtick-quoted when it holds the ';' that ends a property. */
export function encodeValue(value: string): string {
  return value.includes(';') ? `\`${value}\`` : value;
}

/** The loader's own unwrap: one whole backtick span loses its backticks, anything else is kept. */
function decodeValue(raw: string): string {
  const value = raw.trim();
  if (value.length >= 2 && value[0] === '`' && value.indexOf('`', 1) === value.length - 1) return value.slice(1, -1);
  return value;
}

/** The property block split on ';' outside backtick spans, as the loader splits it; null when a span is open. */
function splitProperties(block: string): string[] | null {
  const segments: string[] = [];
  let current = '';
  let verbatim = false;
  for (const ch of block) {
    if (ch === '`') { verbatim = !verbatim; current += ch; }
    else if (ch === ';' && !verbatim) { segments.push(current); current = ''; }
    else current += ch;
  }
  if (verbatim) return null;
  segments.push(current);
  return segments.filter((s) => s.trim() !== '');
}

interface ParsedRule { parts: string[]; properties: Map<string, string> }

/** A rule the form can hold, or null (it stays verbatim). */
function parseFormRule(rule: string): ParsedRule | null {
  const match = /^\s*([^{}]+?)\s*\{(.*)\}\s*$/s.exec(rule);
  if (!match) return null;
  const selector = match[1].trim();
  if (selector.includes(',') || selector.includes('|')) return null;
  const parts = selector.split('.');
  if (parts.length < 2 || parts.length > 3) return null;
  if (parts.some((p, i) => p === '' || p.trim() !== p || (p.includes('*') && !(i === 0 && p === '*')))) return null;
  const segments = splitProperties(match[2]);
  if (!segments) return null;
  const allowed = parts.length === 2 ? TABLE_KEYS : COLUMN_KEYS;
  const properties = new Map<string, string>();
  for (const segment of segments) {
    const colon = segment.indexOf(':');
    if (colon < 0) return null;
    const key = segment.slice(0, colon).trim();
    const value = decodeValue(segment.slice(colon + 1));
    if (!allowed.has(key) || properties.has(key) || value === '') return null;
    if (key === KEYS.visibility && value !== 'hidden') return null;
    properties.set(key, value);
  }
  if (properties.size === 0) return null;
  return { parts, properties };
}

const sameName = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/** The form's entry for a table, matched as the loader matches: name case-insensitively, `*` any schema. */
export function findTable(form: ProfileForm, schema: string, name: string): TableForm | undefined {
  return form.tables.find((t) => sameName(t.name, name) && (t.schema === '*' || sameName(t.schema, schema)));
}

export function findColumn(table: TableForm | undefined, name: string): ColumnForm | undefined {
  return table?.columns.find((c) => sameName(c.name, name));
}

const blankTable = (schema: string, name: string): TableForm =>
  ({ schema, name, hidden: false, title: '', label: '', description: '', softDelete: '', chatConnector: '', columns: [] });
const blankColumn = (name: string): ColumnForm => ({ name, hidden: false, label: '', description: '' });

/** Rules -> form. Later rules override earlier ones key by key, as the runtime applies them. */
export function rulesToForm(rules: readonly string[]): ProfileForm {
  const form = emptyForm();
  for (const rule of rules) {
    const parsed = parseFormRule(rule);
    if (!parsed) { form.extraRules.push(rule); continue; }
    const [schema, tableName, columnName] = parsed.parts;
    let table = form.tables.find((t) => t.schema === schema && t.name === tableName);
    if (!table) { table = blankTable(schema, tableName); form.tables.push(table); }
    const props = parsed.properties;
    if (columnName === undefined) {
      if (props.has(KEYS.visibility)) table.hidden = true;
      if (props.has(KEYS.title)) table.title = props.get(KEYS.title)!;
      if (props.has(KEYS.label)) table.label = props.get(KEYS.label)!;
      if (props.has(KEYS.description)) table.description = props.get(KEYS.description)!;
      if (props.has(KEYS.softDelete)) table.softDelete = props.get(KEYS.softDelete)!;
      if (props.has(KEYS.chatConnector)) table.chatConnector = props.get(KEYS.chatConnector)!;
    } else {
      let column = table.columns.find((c) => c.name === columnName);
      if (!column) { column = blankColumn(columnName); table.columns.push(column); }
      if (props.has(KEYS.visibility)) column.hidden = true;
      if (props.has(KEYS.label)) column.label = props.get(KEYS.label)!;
      if (props.has(KEYS.description)) column.description = props.get(KEYS.description)!;
    }
  }
  return form;
}

function block(pairs: [string, string][]): string {
  return `{ ${pairs.map(([k, v]) => `${k}: ${encodeValue(v)}`).join('; ')} }`;
}

/** Form -> rules: canonical generated rules, then the verbatim ones. */
export function formToRules(form: ProfileForm): string[] {
  const rules: string[] = [];
  for (const table of form.tables) {
    const selector = `${table.schema}.${table.name}`;
    const pairs: [string, string][] = [];
    if (table.hidden) pairs.push([KEYS.visibility, 'hidden']);
    if (table.title.trim()) pairs.push([KEYS.title, table.title.trim()]);
    if (table.label.trim()) pairs.push([KEYS.label, table.label.trim()]);
    if (table.description.trim()) pairs.push([KEYS.description, table.description.trim()]);
    if (table.softDelete) pairs.push([KEYS.softDelete, table.softDelete]);
    if (table.chatConnector.trim()) pairs.push([KEYS.chatConnector, table.chatConnector.trim()]);
    if (pairs.length) rules.push(`${selector} ${block(pairs)}`);
    for (const column of table.columns) {
      const columnPairs: [string, string][] = [];
      if (column.hidden) columnPairs.push([KEYS.visibility, 'hidden']);
      if (column.label.trim()) columnPairs.push([KEYS.label, column.label.trim()]);
      if (column.description.trim()) columnPairs.push([KEYS.description, column.description.trim()]);
      if (columnPairs.length) rules.push(`${selector}.${column.name} ${block(columnPairs)}`);
    }
  }
  return [...rules, ...form.extraRules];
}

/** The `chat-connector` token list with `explore` switched on or off, other tokens kept. */
export function withExplore(tokens: string, on: boolean): string {
  const list = tokens.split(',').map((t) => t.trim()).filter(Boolean);
  const rest = list.filter((t) => t.toLowerCase() !== EXPLORE_TOKEN);
  return (on ? [EXPLORE_TOKEN, ...rest] : rest).join(',');
}

export function exposesExplore(tokens: string): boolean {
  return tokens.split(',').some((t) => t.trim().toLowerCase() === EXPLORE_TOKEN);
}

/** A copy of `form` with the table's entry updated (created for `schema.name` when absent). */
export function updateTable(form: ProfileForm, schema: string, name: string, change: (table: TableForm) => TableForm): ProfileForm {
  const existing = findTable(form, schema, name);
  if (existing) return { ...form, tables: form.tables.map((t) => (t === existing ? change(t) : t)) };
  return { ...form, tables: [...form.tables, change(blankTable(schema, name))] };
}

/** A copy of `form` with one column's entry updated (created when absent). */
export function updateColumn(form: ProfileForm, schema: string, table: string, column: string, change: (column: ColumnForm) => ColumnForm): ProfileForm {
  return updateTable(form, schema, table, (t) => {
    const existing = findColumn(t, column);
    return existing
      ? { ...t, columns: t.columns.map((c) => (c === existing ? change(c) : c)) }
      : { ...t, columns: [...t.columns, change(blankColumn(column))] };
  });
}

/** One line per rule for the Rules tab; blank lines dropped. */
export function parseRuleLines(text: string): string[] {
  return text.split(/\r?\n/).map((line) => line.trim()).filter((line) => line !== '');
}
