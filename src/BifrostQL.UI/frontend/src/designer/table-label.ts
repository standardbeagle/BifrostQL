import { humanizeTableName } from "@bifrostql/react";
import type { BuilderTable } from "../lib/builder-bridge";
import type { VisualJoin } from "../lib/visual-query";

/**
 * What the builder calls a table on screen and in control names: its
 * humanized name ("Order Lines"), with the schema added only when another
 * schema has a table of the same name ("Orders (sales)"). Controls named with
 * the qualified database name read "Add bft_..._uireview.customers" to a
 * screen reader (UI-039).
 */
export function tableLabel(qualified: string, tables: readonly BuilderTable[]): string {
  const table = tables.find((t) => t.qualified === qualified);
  if (!table) return qualified;
  const name = humanizeTableName(table.name);
  const shared = tables.some((t) => t !== table && t.name === table.name);
  return shared ? `${name} (${table.schema})` : name;
}

/**
 * A join as the builder shows it: "Orders.customer_id = Customers.id". Each
 * side names its table by {@link tableLabel}; a table placed twice keeps its
 * alias, which is how the design tells the two apart. The line read
 * "dbo.orders.(customer_id) = dbo.customers.(id)", and on MySQL every name
 * carried the full database name (R2-07). A composite key keeps its brackets.
 */
export function joinLabel(join: Pick<VisualJoin, "leftTable" | "leftColumns" | "rightTable" | "rightColumns">, tables: readonly BuilderTable[]): string {
  const side = (ref: string, columns: readonly string[]) => {
    const name = tables.some((t) => t.qualified === ref) ? tableLabel(ref, tables) : ref;
    return columns.length === 1 ? `${name}.${columns[0]}` : `${name}.(${columns.join(", ")})`;
  };
  return `${side(join.leftTable, join.leftColumns)} = ${side(join.rightTable, join.rightColumns)}`;
}
