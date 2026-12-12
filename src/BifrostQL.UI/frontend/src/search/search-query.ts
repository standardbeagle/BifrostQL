/**
 * The search box's query language, parsed into the `dba-search` request. Pure: no React, no
 * bridge. The grammar (also on the user guide's search page):
 *
 * - words match object names (and definitions, comments and row data); `"a phrase"` matches the
 *   phrase as written; `word*` matches names that start with it;
 * - `-word` / `-op:value` excludes; `a OR b` (upper case) matches either;
 * - object operators match that kind's name: `table:` `view:` `column:` `index:` `fk:`
 *   `constraint:` `proc:` `function:` `trigger:` `sequence:`;
 * - scope operators: `kind:` (object kinds, comma-separated, plus `content`), `schema:`,
 *   `in:<table>` (or `schema.table`), `type:` (a data type family or part of a type name),
 *   `content:` (a term matched against row data only), `match:prefix|exact`;
 * - switches: `-content` (no row data), `-hidden` (leave out what the API hides).
 *
 * An unknown `word:` stays a plain term and adds a hint; nothing typed is silently dropped.
 */

export type SearchKind =
  | 'schema' | 'table' | 'view' | 'column' | 'index' | 'constraint'
  | 'procedure' | 'function' | 'trigger' | 'sequence' | 'type' | 'content';

export type SearchField =
  | 'any' | 'content' | 'table' | 'view' | 'column' | 'index' | 'constraint' | 'fk'
  | 'procedure' | 'function' | 'trigger' | 'sequence';

export type MatchMode = 'contains' | 'prefix' | 'exact';

export type DataFamily = 'text' | 'number' | 'date' | 'binary' | 'bool' | 'json' | 'uuid' | 'other';

/** Every object kind, in the order results are grouped. */
export const SEARCH_KINDS: readonly SearchKind[] = [
  'schema', 'table', 'view', 'column', 'index', 'constraint', 'procedure', 'function', 'trigger', 'sequence', 'type', 'content',
];

export const DATA_FAMILIES: readonly DataFamily[] = ['text', 'number', 'date', 'binary', 'bool', 'json', 'uuid', 'other'];

export const MATCH_MODES: readonly MatchMode[] = ['contains', 'prefix', 'exact'];

/** The object operators, by every spelling, to the field they target. */
const FIELD_OPS: Record<string, SearchField> = {
  table: 'table', view: 'view', column: 'column', col: 'column', index: 'index', idx: 'index',
  constraint: 'constraint', fk: 'fk', proc: 'procedure', procedure: 'procedure',
  function: 'function', func: 'function', fn: 'function', trigger: 'trigger', sequence: 'sequence', seq: 'sequence',
  content: 'content',
};

/** The scope operators. */
const SCOPE_OPS = ['kind', 'schema', 'in', 'type', 'match'] as const;
type ScopeOp = (typeof SCOPE_OPS)[number];

/** `kind:` values by every spelling. */
const KIND_ALIASES: Record<string, SearchKind> = {
  schema: 'schema', schemas: 'schema', table: 'table', tables: 'table', view: 'view', views: 'view',
  column: 'column', columns: 'column', col: 'column', index: 'index', indexes: 'index', idx: 'index',
  constraint: 'constraint', constraints: 'constraint', fk: 'constraint', key: 'constraint', keys: 'constraint',
  procedure: 'procedure', procedures: 'procedure', proc: 'procedure', function: 'function', functions: 'function',
  func: 'function', fn: 'function', trigger: 'trigger', triggers: 'trigger', sequence: 'sequence', sequences: 'sequence',
  seq: 'sequence', type: 'type', types: 'type', content: 'content', row: 'content', rows: 'content', data: 'content',
};

/** One token as typed: what it is, and its source text (for chips and for rebuilding the box). */
export interface QueryToken {
  /** The token's text in the box, negation and quotes included. */
  raw: string;
  type: 'term' | 'field' | 'scope' | 'switch' | 'or';
  negated: boolean;
  /** The canonical operator: a field, a scope op, or `content-off` / `hidden-off`; null for a plain term. */
  op: SearchField | ScopeOp | 'content-off' | 'hidden-off' | null;
  /** The value, unquoted, without a trailing `*`. */
  value: string;
  quoted: boolean;
  /** A trailing `*` on an unquoted value. */
  prefix: boolean;
  /** Set when the token looked like `name:value` with an unknown name (it is then a plain term). */
  unknownOp: string | null;
}

export interface SearchAtom { field: SearchField | 'any'; text: string; mode: MatchMode }
export interface SearchClause { negated: boolean; anyOf: SearchAtom[] }

/** The `dba-search` payload. Empty lists are left out on the wire (see {@link toPayload}). */
export interface SearchRequest {
  clauses: SearchClause[];
  kinds: SearchKind[];
  excludeKinds: SearchKind[];
  schemas: string[];
  excludeSchemas: string[];
  tables: string[];
  excludeTables: string[];
  types: string[];
  excludeTypes: string[];
  content: boolean;
  includeHidden: boolean;
}

export interface ParsedQuery {
  tokens: QueryToken[];
  request: SearchRequest;
  /** Sentences for what was not understood (unknown operators, a value missing, a stray OR). */
  hints: string[];
  /** True when there is nothing to search for (no term and no scope). */
  empty: boolean;
}

/** The longest text the host takes for one term (`DbaSearchRequest.MaxTextLength`). */
export const MAX_TERM_LENGTH = 128;

// ---- tokenizer ------------------------------------------------------------------------------

/** Splits the box into raw tokens: whitespace separates, double quotes group (also after `op:`). */
export function splitTokens(query: string): string[] {
  const out: string[] = [];
  let i = 0;
  while (i < query.length) {
    while (i < query.length && /\s/.test(query[i])) i++;
    if (i >= query.length) break;
    const start = i;
    let inQuote = false;
    while (i < query.length) {
      const ch = query[i];
      if (ch === '"') inQuote = !inQuote;
      else if (!inQuote && /\s/.test(ch)) break;
      i++;
    }
    out.push(query.slice(start, i));
  }
  return out;
}

function unquote(text: string): { value: string; quoted: boolean } {
  if (text.startsWith('"')) {
    const end = text.endsWith('"') && text.length > 1 ? text.length - 1 : text.length;
    return { value: text.slice(1, end), quoted: true };
  }
  return { value: text, quoted: false };
}

/** Classifies one raw token. */
export function classify(raw: string): QueryToken {
  if (raw === 'OR' || raw === '|') {
    return { raw, type: 'or', negated: false, op: null, value: raw, quoted: false, prefix: false, unknownOp: null };
  }
  const negated = raw.length > 1 && raw.startsWith('-');
  const body = negated ? raw.slice(1) : raw;
  const base = { raw, negated, quoted: false, prefix: false, unknownOp: null as string | null };

  if (negated && body.toLowerCase() === 'content') return { ...base, type: 'switch', op: 'content-off', value: '' };
  if (negated && body.toLowerCase() === 'hidden') return { ...base, type: 'switch', op: 'hidden-off', value: '' };

  const colon = body.indexOf(':');
  if (colon > 0 && !body.startsWith('"') && /^[A-Za-z]+$/.test(body.slice(0, colon))) {
    const name = body.slice(0, colon).toLowerCase();
    const { value: unquoted, quoted } = unquote(body.slice(colon + 1));
    const prefix = !quoted && unquoted.length > 1 && unquoted.endsWith('*');
    const value = prefix ? unquoted.slice(0, -1) : unquoted;
    if (name in FIELD_OPS) return { ...base, type: 'field', op: FIELD_OPS[name], value, quoted, prefix };
    if ((SCOPE_OPS as readonly string[]).includes(name)) return { ...base, type: 'scope', op: name as ScopeOp, value, quoted, prefix };
    const plain = unquote(body);
    return { ...base, type: 'term', op: null, value: plain.value, quoted: plain.quoted, unknownOp: name };
  }

  const { value: unquoted, quoted } = unquote(body);
  const prefix = !quoted && unquoted.length > 1 && unquoted.endsWith('*');
  return { ...base, type: 'term', op: null, value: prefix ? unquoted.slice(0, -1) : unquoted, quoted, prefix };
}

export function tokenize(query: string): QueryToken[] {
  return splitTokens(query).map(classify);
}

// ---- parser ---------------------------------------------------------------------------------

const emptyRequest = (): SearchRequest => ({
  clauses: [], kinds: [], excludeKinds: [], schemas: [], excludeSchemas: [], tables: [], excludeTables: [],
  types: [], excludeTypes: [], content: true, includeHidden: true,
});

const pushUnique = <V>(list: V[], value: V) => { if (!list.includes(value)) list.push(value); };

/** The mode a term's value is matched with: a phrase contains, `word*` is a prefix, else the box's default. */
function modeOf(token: QueryToken, defaultMode: MatchMode): MatchMode {
  if (token.prefix) return 'prefix';
  if (token.quoted) return 'contains';
  return defaultMode;
}

export function parseQuery(query: string): ParsedQuery {
  const tokens = tokenize(query);
  const request = emptyRequest();
  const hints: string[] = [];

  // match: first: it sets the default mode of every plain value.
  let defaultMode: MatchMode = 'contains';
  for (const t of tokens) {
    if (t.op !== 'match') continue;
    const mode = t.value.toLowerCase() as MatchMode;
    if (MATCH_MODES.includes(mode) && !t.negated) defaultMode = mode;
    else hints.push(`match: takes contains, prefix or exact; "${t.value}" was ignored.`);
  }

  let previousClause: SearchClause | null = null;
  let pendingOr = false;
  for (const t of tokens) {
    if (t.type === 'or') {
      if (previousClause === null || previousClause.negated) hints.push('OR needs a word on each side; it was read as nothing.');
      else pendingOr = true;
      continue;
    }

    if (t.type === 'term' || t.type === 'field') {
      if (t.unknownOp) hints.push(`"${t.unknownOp}:" is not an operator, so "${t.raw}" is searched as text.`);
      if (t.value.trim().length === 0) {
        hints.push(t.type === 'field' ? `${t.raw} needs a value after the colon.` : `"${t.raw}" has nothing to search for.`);
        pendingOr = false;
        continue;
      }
      const atom: SearchAtom = {
        field: t.type === 'field' ? (t.op as SearchField) : 'any',
        text: t.value.slice(0, MAX_TERM_LENGTH),
        mode: modeOf(t, defaultMode),
      };
      if (t.value.length > MAX_TERM_LENGTH) hints.push(`"${t.value.slice(0, 20)}…" is cut to ${MAX_TERM_LENGTH} characters.`);
      if (pendingOr && previousClause && !t.negated) {
        previousClause.anyOf.push(atom);
      } else {
        if (pendingOr) hints.push('OR needs a word on each side; it was read as nothing.');
        previousClause = { negated: t.negated, anyOf: [atom] };
        request.clauses.push(previousClause);
      }
      pendingOr = false;
      continue;
    }

    if (pendingOr) {
      hints.push('OR joins words and object operators only; it was read as nothing.');
      pendingOr = false;
    }
    previousClause = null;

    if (t.type === 'switch') {
      if (t.op === 'content-off') request.content = false;
      if (t.op === 'hidden-off') request.includeHidden = false;
      continue;
    }

    // scope operators
    const value = t.value.trim();
    if (t.op === 'match') continue;
    if (value.length === 0) {
      hints.push(`${t.raw} needs a value after the colon.`);
      continue;
    }
    switch (t.op) {
      case 'kind':
        for (const part of value.split(',').map((p) => p.trim().toLowerCase()).filter(Boolean)) {
          const kind = KIND_ALIASES[part];
          if (!kind) hints.push(`kind: has no "${part}"; use ${SEARCH_KINDS.join(', ')}.`);
          else pushUnique(t.negated ? request.excludeKinds : request.kinds, kind);
        }
        break;
      case 'schema':
        pushUnique(t.negated ? request.excludeSchemas : request.schemas, value);
        break;
      case 'in':
        pushUnique(t.negated ? request.excludeTables : request.tables, value);
        break;
      case 'type':
        pushUnique(t.negated ? request.excludeTypes : request.types, value.toLowerCase());
        break;
    }
  }
  if (pendingOr) hints.push('OR needs a word on each side; it was read as nothing.');

  const empty = request.clauses.length === 0 && request.kinds.length === 0 && request.schemas.length === 0
    && request.tables.length === 0 && request.types.length === 0;
  return { tokens, request, hints, empty };
}

/** The wire payload: empty lists and default switches left out, so the host's defaults apply. */
export function toPayload(request: SearchRequest, limit?: number): Record<string, unknown> {
  const payload: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(request)) {
    if (Array.isArray(value) && value.length === 0) continue;
    if ((key === 'content' || key === 'includeHidden') && value === true) continue;
    payload[key] = value;
  }
  if (limit !== undefined) payload.limit = limit;
  return payload;
}

/** The texts of every term that can match (positive clauses), for highlighting. */
export function highlightTerms(request: SearchRequest): string[] {
  const out: string[] = [];
  for (const clause of request.clauses) {
    if (clause.negated) continue;
    for (const atom of clause.anyOf) pushUnique(out, atom.text);
  }
  return out.sort((a, b) => b.length - a.length);
}

// ---- the advanced panel ---------------------------------------------------------------------

/** What the advanced panel edits. Everything else in the box stays as typed. */
export interface AdvancedState {
  kinds: SearchKind[];
  schema: string;
  table: string;
  family: string;
  match: MatchMode;
  content: boolean;
  hidden: boolean;
}

export const DEFAULT_ADVANCED: AdvancedState = { kinds: [], schema: '', table: '', family: '', match: 'contains', content: true, hidden: true };

/** Quotes a value that holds a space or a quote-free operator would split. */
export function quoteValue(value: string): string {
  return /[\s"]/.test(value) ? `"${value.replace(/"/g, '')}"` : value;
}

/** Whether the panel owns this token (it is then rebuilt from the panel, not kept as typed). */
function panelOwns(t: QueryToken, seen: Set<string>): boolean {
  if (t.type === 'switch') return true;
  if (t.type !== 'scope' || t.negated) return false;
  if (t.op === 'kind' || t.op === 'match') return true;
  // One schema:, in: and type: belong to the panel; any further one stays as typed.
  if (t.op && !seen.has(t.op)) {
    seen.add(t.op);
    return true;
  }
  return false;
}

/** The panel's state as the box says it, and the rest of the box as typed. */
export function panelOf(query: string): { state: AdvancedState; rest: string } {
  const tokens = tokenize(query);
  const { request } = parseQuery(query);
  const state: AdvancedState = { ...DEFAULT_ADVANCED, kinds: [...request.kinds] };
  const seen = new Set<string>();
  const rest: string[] = [];
  for (const t of tokens) {
    if (!panelOwns(t, seen)) {
      rest.push(t.raw);
      continue;
    }
    if (t.op === 'schema') state.schema = t.value;
    if (t.op === 'in') state.table = t.value;
    if (t.op === 'type') state.family = t.value.toLowerCase();
    if (t.op === 'match' && MATCH_MODES.includes(t.value.toLowerCase() as MatchMode)) state.match = t.value.toLowerCase() as MatchMode;
    if (t.op === 'content-off') state.content = false;
    if (t.op === 'hidden-off') state.hidden = false;
  }
  state.kinds = SEARCH_KINDS.filter((k) => state.kinds.includes(k));
  return { state, rest: rest.join(' ') };
}

/** The box with the panel's state written in: the rest as typed, then the panel's operators. */
export function withPanel(query: string, state: AdvancedState): string {
  const { rest } = panelOf(query);
  const parts = rest.length > 0 ? [rest] : [];
  const kinds = SEARCH_KINDS.filter((k) => state.kinds.includes(k));
  if (kinds.length > 0) parts.push(`kind:${kinds.join(',')}`);
  if (state.schema.trim()) parts.push(`schema:${quoteValue(state.schema.trim())}`);
  if (state.table.trim()) parts.push(`in:${quoteValue(state.table.trim())}`);
  if (state.family.trim()) parts.push(`type:${quoteValue(state.family.trim().toLowerCase())}`);
  if (state.match !== 'contains') parts.push(`match:${state.match}`);
  if (!state.content) parts.push('-content');
  if (!state.hidden) parts.push('-hidden');
  return parts.join(' ');
}

/** The box with one more operator (a facet click). An operator already there is not added twice. */
export function addOperator(query: string, op: 'kind' | 'schema' | 'in' | 'type', value: string): string {
  const token = `${op}:${quoteValue(value)}`;
  if (tokenize(query).some((t) => t.type === 'scope' && !t.negated && t.op === op && t.value.toLowerCase() === value.toLowerCase())) return query;
  const trimmed = query.trim();
  return trimmed.length > 0 ? `${trimmed} ${token}` : token;
}

/** The box without the token at `index` (a chip's remove button). */
export function removeToken(query: string, index: number): string {
  return splitTokens(query).filter((_, i) => i !== index).join(' ');
}

/** A chip's text for a token. */
export function chipLabel(t: QueryToken): string {
  const not = t.negated ? 'not ' : '';
  const value = t.prefix ? `${t.value}*` : t.quoted ? `"${t.value}"` : t.value;
  switch (t.type) {
    case 'or': return 'OR';
    case 'switch': return t.op === 'content-off' ? 'no row data' : 'leave out hidden';
    case 'field': return `${not}${t.op === 'fk' ? 'foreign key' : t.op}: ${value}`;
    case 'scope': return `${not}${t.op}: ${value}`;
    default: return `${not}${value}`;
  }
}
