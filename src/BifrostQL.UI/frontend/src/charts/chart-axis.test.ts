import { describe, expect, it } from "vitest";
import { categoryAxisLayout, shortenLabel } from "./chart-axis";

// T-05: a dashboard tile's x axis culled overlapping labels, so orders by
// status named two of six bars. These pin the layout that keeps every one.
const statuses = ["cancelled", "delivered", "pending", "processing", "refunded", "shipped"];

describe("categoryAxisLayout", () => {
  it("keeps every label horizontal when the longest fits its band", () => {
    expect(categoryAxisLayout(["Open", "Packed", "Shipped"], 900)).toEqual({ angle: 0, interval: 0, height: 30, maxChars: Infinity });
  });

  it("rotates rather than drops labels in a dashboard tile's width", () => {
    // A 3-column tile at 1440px leaves about 250px of axis: ~42px a band.
    const layout = categoryAxisLayout(statuses, 250);
    expect(layout.interval).toBe(0);
    expect(layout.angle).toBe(-45);
    expect(layout.height).toBeGreaterThan(30);
  });

  it("stands labels vertical when 45° ones would collide, still one per category", () => {
    const layout = categoryAxisLayout(Array.from({ length: 16 }, (_, i) => `category ${i}`), 250);
    expect(layout).toMatchObject({ angle: -90, interval: 0 });
  });

  it("thins ticks only when more categories than lines of text fit", () => {
    const layout = categoryAxisLayout(Array.from({ length: 60 }, (_, i) => `day ${i}`), 250);
    expect(layout.angle).toBe(-90);
    // 250/60 ≈ 4.2px a band: every 4th tick keeps a 14px line apart.
    expect(layout.interval).toBe(3);
  });

  it("lays out horizontally while the width is unknown", () => {
    expect(categoryAxisLayout(statuses, 0)).toMatchObject({ angle: 0, interval: 0 });
    expect(categoryAxisLayout([], 300)).toMatchObject({ angle: 0, interval: 0 });
  });
});

describe("shortenLabel", () => {
  it("keeps a label that fits and cuts a long one with an ellipsis", () => {
    expect(shortenLabel("processing", 12)).toBe("processing");
    expect(shortenLabel("Northern Territory warehouse", 12)).toBe("Northern Te…");
    expect(Array.from(shortenLabel("Northern Territory warehouse", 12))).toHaveLength(12);
  });
});
