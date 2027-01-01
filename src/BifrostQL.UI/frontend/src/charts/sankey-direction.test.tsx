// @vitest-environment jsdom
import { cloneElement, type ReactElement } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render } from "@testing-library/react";

// The real Recharts layout in a box as narrow as a dashboard tile; jsdom has no
// layout, so only the container that measures the box is replaced.
vi.mock("recharts", async (original) => ({
  ...(await original<typeof import("recharts")>()),
  ResponsiveContainer: ({ children }: { children: ReactElement<{ width: number; height: number }> }) => cloneElement(children, { width: 230, height: 200 }),
}));

import { SankeyFlow } from "../dba/viz/SankeyFlow";
import type { Flow } from "../dba/viz/flows";
import { SankeyChart } from "./visuals/SankeyChart";

const nodes = [{ name: "west" }, { name: "open" }];
const links = [{ source: 0, target: 1, value: 29 }];

/** The x of each node's bar, by the node's name. */
function barX(container: HTMLElement): Record<string, number> {
  const bars = Array.from(container.querySelectorAll("text"))
    .filter((text) => text.previousElementSibling?.tagName === "rect")
    .map((text) => [text.textContent, Number(text.previousElementSibling?.getAttribute("x"))] as const);
  return Object.fromEntries(bars);
}

describe("a sankey in a narrow box", () => {
  afterEach(() => { cleanup(); });

  it("draws a chart's flow from left to right", () => {
    const { container } = render(<SankeyChart type="sankey" measures={[]} data={{ kind: "sankey", nodes, links }} dimensions={[]} fill />);
    const x = barX(container);
    expect(Object.keys(x)).toEqual(["west", "open"]);
    expect(x.west).toBeLessThan(x.open);
  });

  it("draws a Performance flow from left to right", () => {
    const flow = { nodes: nodes.map((node) => ({ id: node.name, ...node })), links, notes: [], unit: "rows" } as unknown as Flow;
    const { container } = render(<SankeyFlow flow={flow} title="Rows" fileName="rows" />);
    const x = barX(container);
    expect(Object.keys(x)).toEqual(["west", "open"]);
    expect(x.west).toBeLessThan(x.open);
  });
});
