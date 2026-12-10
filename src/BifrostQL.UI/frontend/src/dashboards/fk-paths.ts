import type { PaneTable } from "../lib/pane-schema";

/** How far a dashboard filter follows many-to-one links: `order_items → orders → customers`. */
export const MAX_FILTER_PATH_DEPTH = 2;

/**
 * The link fields from `from` to `to` along many-to-one links, shortest first
 * (breadth-first, at most MAX_FILTER_PATH_DEPTH links, each table visited
 * once so a cycle ends): `["order", "customer"]` for order_items → customers.
 * `[]` for the same table; null when no path reaches it, and the tile is then
 * not filtered (Power BI's "no interaction").
 */
export function filterPath(schema: readonly Pick<PaneTable, "graphQlName" | "links">[], from: string, to: string, maxDepth = MAX_FILTER_PATH_DEPTH): string[] | null {
  if (from === to) return [];
  const byName = new Map(schema.map((table) => [table.graphQlName, table]));
  const seen = new Set([from]);
  let frontier: Array<{ table: string; path: string[] }> = [{ table: from, path: [] }];
  for (let depth = 0; depth < maxDepth && frontier.length > 0; depth++) {
    const next: typeof frontier = [];
    for (const { table, path } of frontier) {
      for (const link of byName.get(table)?.links ?? []) {
        if (seen.has(link.table)) continue;
        const reached = [...path, link.field];
        if (link.table === to) return reached;
        seen.add(link.table);
        next.push({ table: link.table, path: reached });
      }
    }
    frontier = next;
  }
  return null;
}

/** `inner` nested under each link field of `path`: `{ order: { customer: inner } }`. */
export function throughPath(path: readonly string[], inner: Record<string, unknown>): Record<string, unknown> {
  return path.reduceRight<Record<string, unknown>>((filter, field) => ({ [field]: filter }), inner);
}
