// @vitest-environment jsdom
import { afterEach, describe, expect, it } from "vitest";
import { resolveVars, serializeSvg } from "./export-image";
import { chartCsv } from "./chart-export";
import { exportFileBase } from "../lib/save-file";

afterEach(() => { document.body.innerHTML = ""; document.documentElement.removeAttribute("style"); });

describe("chart image export", () => {
  it("resolves every var() reference, nested fallbacks included", () => {
    const tokens: Record<string, string> = { "--chart-cat-1": "#338ced", "--ui-border": "#334155" };
    expect(resolveVars("var(--chart-cat-1)", (name) => tokens[name] ?? "")).toBe("#338ced");
    expect(resolveVars("var(--missing, var(--ui-border))", (name) => tokens[name] ?? "")).toBe("#334155");
    expect(resolveVars("var(--missing)", () => "")).toBe("currentColor");
  });

  it("serializes a chart's SVG with no var( left, so the file draws outside the page", () => {
    document.documentElement.style.setProperty("--chart-cat-1", "#338ced");
    document.documentElement.style.setProperty("--text-secondary", "#94a3b8");
    document.body.innerHTML = '<svg viewBox="0 0 10 10"><rect fill="var(--chart-cat-1)" width="5" height="5"/><text fill="var(--text-secondary)" style="stroke: var(--chart-cat-1)">West</text></svg>';
    const markup = serializeSvg(document.querySelector("svg")!);
    expect(markup).not.toContain("var(--");
    expect(markup).toContain('fill="#338ced"');
    expect(markup).toContain('fill="#94a3b8"');
    expect(markup).toContain("xmlns=\"http://www.w3.org/2000/svg\"");
    expect(markup).toContain(">West<");
  });

  it("names the file after the chart", () => {
    expect(exportFileBase("Revenue by region / Q2", "chart")).toBe("Revenue-by-region-Q2");
    expect(exportFileBase("  ", "chart")).toBe("chart");
  });
});

describe("chart CSV", () => {
  it("writes the groups as the chart names them, with the plotted values", () => {
    const csv = chartCsv({ kind: "cartesian", points: [{ category: "Ada Lovelace", key: "7", values: { "sum:total": 30, "sum:total|percent-of-total": 0.25 } }] },
      [{ op: "sum", column: "total" }, { op: "sum", column: "total", derived: { kind: "percent-of-total" } }], "Customer");
    expect(csv.startsWith("\uFEFF")).toBe(true);
    expect(csv.trim().split(/\r?\n/)).toEqual(["Customer,Sum of Total,% of total: Sum of Total (%)", "Ada Lovelace,30,25"]);
  });

  it("writes a stacked chart one column per series", () => {
    const csv = chartCsv({ kind: "cartesian", points: [{ category: "2025", values: { s0: 3, s1: null } }], series: [{ key: "s0", label: "North", value: "N" }, { key: "s1", label: "South", value: "S" }] }, [{ op: "count" }], "Year");
    expect(csv.startsWith("\uFEFF")).toBe(true);
    expect(csv.trim().split(/\r?\n/)).toEqual(["Year,North,South", "2025,3,"]);
  });
});
