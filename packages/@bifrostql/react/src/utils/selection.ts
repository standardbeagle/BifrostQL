import { assertGraphqlName } from './graphql-identifiers';

/**
 * A field argument value written into the document. Only values that cannot
 * carry text of their own are literals: numbers, booleans, `null`, enum
 * members (`{ enum: 'name_asc' }`, validated as a GraphQL name), and lists or
 * objects of those (object keys validated as names). A string, or any value
 * that came from a user, goes through a {@link SelectionVariable} instead, so
 * it travels in `variables` and never changes the document text.
 */
export type SelectionArgument =
  | number
  | boolean
  | null
  | { readonly enum: string }
  | SelectionVariable
  | readonly SelectionArgument[]
  | { readonly [key: string]: SelectionArgument };

/**
 * A field argument bound to a request variable: `$<variable>: <type>` is
 * declared on the operation and `value` is sent in `variables`. The variable
 * name must be a GraphQL name and the type a named or list type (`String!`,
 * `[Int!]`), so neither can carry other text.
 */
export interface SelectionVariable {
  readonly variable: string;
  readonly type: string;
  readonly value: unknown;
}

/**
 * One field of a selection with an alias, arguments or a nested selection:
 * `{ alias: 'label', name: 'title' }` selects `label: title`, and
 * `{ name: 'orders', args: { limit: 11 }, fields: ['total'] }` selects
 * `orders(limit: 11) { total }`.
 */
export interface SelectionField {
  readonly name: string;
  readonly alias?: string;
  readonly args?: { readonly [name: string]: SelectionArgument };
  readonly fields?: readonly SelectionEntry[];
}

/**
 * A selection entry: a field path string (`'id'`, `'client.name'`) or a
 * {@link SelectionField}.
 */
export type SelectionEntry = string | SelectionField;

/** A selection set's text plus the variables its arguments declare. */
export interface SelectionResult {
  /** The selection set's fields, without the enclosing braces. */
  text: string;
  /** `$name: Type` declarations, one per variable an argument uses. */
  variableDefinitions: string[];
  /** The values for those declarations. */
  variables: Record<string, unknown>;
}

const GRAPHQL_TYPE =
  /^(?:[_A-Za-z][_0-9A-Za-z]*!?|\[[_A-Za-z][_0-9A-Za-z]*!?\]!?)$/;

interface SelectionNode {
  /** `alias: name(args)` as emitted; two entries merge only when it matches. */
  head: string;
  children: Map<string, SelectionNode> | null;
}

function isSelectionVariable(value: object): value is SelectionVariable {
  return 'variable' in value && 'type' in value;
}

function isEnumArgument(value: object): value is { enum: string } {
  const keys = Object.keys(value);
  return keys.length === 1 && keys[0] === 'enum';
}

function conflict(path: readonly string[], shape: boolean): never {
  throw new Error(
    shape
      ? `Invalid GraphQL selection: "${path.join('.')}" is selected both as a field and as a nested selection.`
      : `Invalid GraphQL selection: "${path.join('.')}" is selected twice under one response key with different names or arguments.`,
  );
}

class SelectionBuilder {
  private readonly root = new Map<string, SelectionNode>();
  private readonly declarations = new Map<string, SelectionVariable>();

  constructor(private readonly reserved: ReadonlySet<string>) {}

  add(entries: readonly SelectionEntry[]): void {
    this.addTo(this.root, entries, []);
  }

  result(indent: string): SelectionResult {
    const emit = (tree: Map<string, SelectionNode>): string[] =>
      [...tree.values()].map(({ head, children }) =>
        children ? `${head} { ${emit(children).join(' ')} }` : head,
      );
    const variables: Record<string, unknown> = {};
    const variableDefinitions: string[] = [];
    for (const [name, decl] of this.declarations) {
      variableDefinitions.push(`$${name}: ${decl.type}`);
      variables[name] = decl.value;
    }
    return {
      text: emit(this.root).join(`\n${indent}`),
      variableDefinitions,
      variables,
    };
  }

  private addTo(
    tree: Map<string, SelectionNode>,
    entries: readonly SelectionEntry[],
    path: readonly string[],
  ): void {
    for (const entry of entries) {
      if (typeof entry === 'string') this.addPath(tree, entry, path);
      else this.addField(tree, entry, path);
    }
  }

  private place(
    tree: Map<string, SelectionNode>,
    key: string,
    head: string,
    nested: boolean,
    path: readonly string[],
  ): SelectionNode {
    const existing = tree.get(key);
    if (existing) {
      if ((existing.children !== null) !== nested) conflict(path, true);
      if (existing.head !== head) conflict(path, false);
      return existing;
    }
    const node: SelectionNode = { head, children: nested ? new Map() : null };
    tree.set(key, node);
    return node;
  }

  private addPath(
    tree: Map<string, SelectionNode>,
    fieldPath: string,
    parent: readonly string[],
  ): void {
    const segments = fieldPath.split('.');
    let node = tree;
    segments.forEach((segment, i) => {
      assertGraphqlName(segment, 'selection field');
      const path = [...parent, ...segments.slice(0, i + 1)];
      const leaf = i === segments.length - 1;
      const placed = this.place(node, segment, segment, !leaf, path);
      if (placed.children) node = placed.children;
    });
  }

  private addField(
    tree: Map<string, SelectionNode>,
    field: SelectionField,
    parent: readonly string[],
  ): void {
    assertGraphqlName(field.name, 'selection field');
    if (field.alias !== undefined) {
      assertGraphqlName(field.alias, 'selection alias');
    }
    const key = field.alias ?? field.name;
    const path = [...parent, key];
    const args = field.args ? Object.entries(field.args) : [];
    const argText =
      args.length > 0
        ? `(${args
            .map(([name, value]) => {
              assertGraphqlName(name, 'field argument');
              return `${name}: ${this.argument(value)}`;
            })
            .join(', ')})`
        : '';
    const prefix =
      field.alias !== undefined && field.alias !== field.name
        ? `${field.alias}: `
        : '';
    if (field.fields !== undefined && field.fields.length === 0) {
      throw new Error(
        `Invalid GraphQL selection: "${path.join('.')}" has an empty nested selection.`,
      );
    }
    const node = this.place(
      tree,
      key,
      `${prefix}${field.name}${argText}`,
      field.fields !== undefined,
      path,
    );
    if (node.children && field.fields) {
      this.addTo(node.children, field.fields, path);
    }
  }

  private argument(value: SelectionArgument): string {
    if (value === null) return 'null';
    if (typeof value === 'boolean') return String(value);
    if (typeof value === 'number') {
      if (!Number.isFinite(value)) {
        throw new Error(`Invalid GraphQL argument value: ${String(value)}`);
      }
      return String(value);
    }
    if (typeof value !== 'object') {
      // A string reaching here came past the types: written out it would be
      // text in the document, so it has to travel as a variable.
      throw new Error(
        'Invalid GraphQL argument value: pass a string as { variable, type, value }, never as literal text.',
      );
    }
    if (Array.isArray(value)) {
      return `[${(value as readonly SelectionArgument[])
        .map((v) => this.argument(v))
        .join(', ')}]`;
    }
    if (isSelectionVariable(value)) return this.variable(value);
    if (isEnumArgument(value)) {
      assertGraphqlName(value.enum, 'enum argument');
      return value.enum;
    }
    const fields = Object.entries(value as Record<string, SelectionArgument>);
    return `{${fields
      .map(([name, v]) => {
        assertGraphqlName(name, 'argument field');
        return `${name}: ${this.argument(v)}`;
      })
      .join(', ')}}`;
  }

  private variable(decl: SelectionVariable): string {
    assertGraphqlName(decl.variable, 'variable');
    if (typeof decl.type !== 'string' || !GRAPHQL_TYPE.test(decl.type)) {
      throw new Error(`Invalid GraphQL variable type: ${String(decl.type)}`);
    }
    if (this.reserved.has(decl.variable)) {
      throw new Error(
        `Invalid GraphQL variable: $${decl.variable} is reserved by the query builder.`,
      );
    }
    const existing = this.declarations.get(decl.variable);
    if (
      existing &&
      (existing.type !== decl.type || !Object.is(existing.value, decl.value))
    ) {
      throw new Error(
        `Invalid GraphQL variable: $${decl.variable} is bound twice with different types or values.`,
      );
    }
    this.declarations.set(decl.variable, decl);
    return `$${decl.variable}`;
  }
}

/**
 * Turn selection entries into a selection set plus the variables its
 * arguments declare.
 *
 * A plain name selects a column; a dotted path (`client.name`, `_can.update`)
 * selects through a related object, so `['id', 'client.name', 'client.city']`
 * becomes `id client { name city }`. A {@link SelectionField} adds an alias,
 * arguments or a nested selection:
 * `{ name: 'orders', args: { limit: 11 }, fields: ['total'] }` becomes
 * `orders(limit: 11) { total }`. Entries sharing a response key merge when
 * they agree on name and arguments, and throw when they do not.
 *
 * Every name, alias, argument name, enum member and variable is validated as
 * a GraphQL name, and a string argument is refused unless it goes through a
 * variable, so no entry can add text of its own to the document.
 *
 * @param reservedVariables - Variable names the caller declares itself
 *   (`filter`), which an argument may not reuse.
 */
export function buildSelection(
  fields: readonly SelectionEntry[],
  indent = '      ',
  reservedVariables: readonly string[] = [],
): SelectionResult {
  const builder = new SelectionBuilder(new Set(reservedVariables));
  builder.add(fields);
  return builder.result(indent);
}

/**
 * {@link buildSelection}'s text alone, for a selection whose arguments are
 * all literals. Throws when an argument uses a variable, because its
 * declaration and value would be lost: use {@link buildSelection} or
 * `buildGraphqlQuery` for those.
 */
export function buildSelectionSet(
  fields: readonly SelectionEntry[],
  indent = '      ',
): string {
  const { text, variableDefinitions } = buildSelection(fields, indent);
  if (variableDefinitions.length > 0) {
    throw new Error(
      'buildSelectionSet cannot return variable bindings; use buildSelection or buildGraphqlQuery for a selection whose arguments use variables.',
    );
  }
  return text;
}
