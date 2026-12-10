/**
 * "What the assistant sees": the chat tools a profile gives the assistant, compared with a
 * baseline (the profile as last applied). The tool definitions are the server's own
 * (`assistant-tools-preview`, i.e. `ChatConnectorRegistry.BuildToolSet`); this module only
 * compares them. A column is read off a tool's input schema as an enum value that names a
 * column of the database, so a column the draft hides is one that drops out of every enum.
 */

export interface ToolDefinition {
  name: string;
  description: string;
  inputSchema: unknown;
}

export type DiffStatus = 'added' | 'removed' | 'same';

export interface ColumnMark {
  name: string;
  status: DiffStatus;
}

export interface ToolDiff {
  name: string;
  status: DiffStatus;
  description: string;
  columns: ColumnMark[];
}

/** Every string under an `enum` array anywhere in `schema`, in first-seen order. */
export function enumValues(schema: unknown): string[] {
  const seen = new Set<string>();
  const walk = (node: unknown): void => {
    if (Array.isArray(node)) { node.forEach(walk); return; }
    if (node === null || typeof node !== 'object') return;
    for (const [key, value] of Object.entries(node as Record<string, unknown>)) {
      if (key === 'enum' && Array.isArray(value)) {
        for (const item of value) if (typeof item === 'string') seen.add(item);
      } else {
        walk(value);
      }
    }
  };
  walk(schema);
  return [...seen];
}

/** The database columns a tool's schema names. */
export function toolColumns(tool: ToolDefinition, columnNames: ReadonlySet<string>): string[] {
  return enumValues(tool.inputSchema).filter((value) => columnNames.has(value));
}

function markColumns(before: string[], after: string[]): ColumnMark[] {
  const kept = new Set(after);
  const had = new Set(before);
  return [
    ...after.map((name): ColumnMark => ({ name, status: had.has(name) ? 'same' : 'added' })),
    ...before.filter((name) => !kept.has(name)).map((name): ColumnMark => ({ name, status: 'removed' })),
  ];
}

/**
 * The draft's tools against the baseline's: each draft tool with its columns marked (a column the
 * baseline had and the draft does not is `removed`), then every baseline tool the draft dropped.
 */
export function diffTools(
  baseline: readonly ToolDefinition[],
  draft: readonly ToolDefinition[],
  columnNames: ReadonlySet<string>,
): ToolDiff[] {
  const before = new Map(baseline.map((tool) => [tool.name, tool]));
  const after = new Set(draft.map((tool) => tool.name));
  const diffs = draft.map((tool): ToolDiff => {
    const old = before.get(tool.name);
    const now = toolColumns(tool, columnNames);
    return {
      name: tool.name,
      status: old ? 'same' : 'added',
      description: tool.description,
      columns: markColumns(old ? toolColumns(old, columnNames) : now, now),
    };
  });
  for (const tool of baseline) {
    if (after.has(tool.name)) continue;
    diffs.push({
      name: tool.name,
      status: 'removed',
      description: tool.description,
      columns: toolColumns(tool, columnNames).map((name) => ({ name, status: 'removed' })),
    });
  }
  return diffs;
}

/** The rules one list has that the other lacks, for the apply confirmation. */
export function diffRules(before: readonly string[], after: readonly string[]): { added: string[]; removed: string[] } {
  const had = new Set(before);
  const has = new Set(after);
  return { added: after.filter((r) => !had.has(r)), removed: before.filter((r) => !has.has(r)) };
}
