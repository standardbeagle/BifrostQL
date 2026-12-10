// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render } from "@testing-library/react";
import { SANKEY_NODE_FILL, SankeyLinkShape, SankeyNodeShape } from "./sankey-shapes";

describe("sankey shapes", () => {
  afterEach(() => { cleanup(); });

  it("labels a source-column node right of its bar and a target-column node left of it", () => {
    const { container } = render(<svg>
      <SankeyNodeShape x={10} y={0} width={8} height={20} payload={{ name: "orders", sourceLinks: [] }} />
      <SankeyNodeShape x={200} y={0} width={8} height={20} payload={{ name: "lines", sourceLinks: [{}] }} />
    </svg>);
    const [source, target] = Array.from(container.querySelectorAll("text"));
    expect(source.getAttribute("x")).toBe("24");
    expect(source.getAttribute("text-anchor")).toBe("start");
    expect(source.textContent).toBe("orders");
    expect(target.getAttribute("x")).toBe("194");
    expect(target.getAttribute("text-anchor")).toBe("end");
    expect(container.querySelector("rect")?.getAttribute("fill")).toBe(SANKEY_NODE_FILL);
  });

  it("drills a clicked band by the nodes' keys, falling back to their names", () => {
    const onDrillFlow = vi.fn();
    const { container } = render(<svg><SankeyLinkShape linkWidth={4} onDrillFlow={onDrillFlow}
      payload={{ source: { name: "Ada", key: "7" }, target: { name: "books" } }} /></svg>);
    fireEvent.click(container.querySelector("path.bifrost-sankey-link")!);
    expect(onDrillFlow).toHaveBeenCalledWith("7", "books");
  });

  it("draws a band that takes no click without a drill handler", () => {
    const { container } = render(<svg><SankeyLinkShape payload={{ source: { name: "a" }, target: { name: "b" } }} /></svg>);
    expect((container.querySelector("path") as SVGPathElement).style.cursor).toBe("");
  });
});
