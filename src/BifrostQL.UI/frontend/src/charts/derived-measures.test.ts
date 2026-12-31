import { describe, expect, it } from "vitest";
import type { ChartData, ChartMeasure } from "./chart-model";
import { applyDerivedMeasures, formatPercent, percentOfTotal, periodOverPeriod, plotKey, plotLabel, ratio, runningTotal } from "./derived-measures";

const months = (...values: Array<number | null>) => values.map((value, index) => {
  const month = String(index + 1).padStart(2, "0");
  const last = new Date(Date.UTC(2025, index + 1, 0)).getUTCDate();
  return { category: `M${month}`, range: [`2025-${month}-01T00:00:00`, `2025-${month}-${last}T23:59:59.999`] as [string, string], values: { "sum:total": value } };
});

describe("derived measures", () => {
  it("divides each group by the server's grand total, never by the sum of the groups shown", () => {
    // The groups shown sum to 60 of a grand total of 200 (a top-3 cut): each share is under a third.
    const result = percentOfTotal([30, 20, 10], 200, "sum");
    expect(result).toEqual({ values: [0.15, 0.1, 0.05] });
  });

  it("refuses percent of total without a grand total, or for a measure that cannot be added", () => {
    expect(percentOfTotal([1, 2], undefined, "sum")).toEqual({ refused: expect.stringMatching(/grand total/) });
    expect(percentOfTotal([1, 2], 3, "avg")).toEqual({ refused: expect.stringMatching(/count, sum or distinct count/) });
  });

  it("adds a running total in the drawn order, and refuses a truncated result", () => {
    expect(runningTotal([5, null, 7, 3], undefined, "sum")).toEqual({ values: [5, 5, 12, 15] });
    expect(runningTotal([5, 7], "some are gone", "sum")).toEqual({ refused: expect.stringMatching(/needs every group/) });
    expect(runningTotal([5, 7], undefined, "avg")).toEqual({ refused: expect.stringMatching(/cannot be added up/) });
  });

  it("computes each month's change from the month before, with none for the first or after a gap", () => {
    const points = months(100, 120, 90);
    expect(periodOverPeriod(points, [100, 120, 90], undefined, false)).toEqual({ values: [null, 0.2, -0.25] });
    // April is missing: May's previous point is March, which is not the period before.
    const gapped = [points[0], points[1], { ...months(0, 0, 0, 0, 80)[4] }];
    expect(periodOverPeriod(gapped, [100, 120, 80], undefined, false)).toEqual({ values: [null, 0.2, null] });
  });

  it("refuses a change from the previous period over a truncated, measure-ordered or non-time result", () => {
    const points = months(1, 2);
    expect(periodOverPeriod(points, [1, 2], "some are gone", false)).toEqual({ refused: expect.stringMatching(/needs every period/) });
    expect(periodOverPeriod(points, [1, 2], undefined, true)).toEqual({ refused: expect.stringMatching(/time order/) });
    expect(periodOverPeriod([{}, {}], [1, 2], undefined, false)).toEqual({ refused: expect.stringMatching(/date dimension/) });
  });

  it("divides one measure by another within each group", () => {
    expect(ratio([10, 9, 4], [4, 0, null])).toEqual({ values: [2.5, null, null] });
  });

  it("writes each derived measure under its own key beside the plain one, and says why one is refused", () => {
    const plain: ChartMeasure = { op: "sum", column: "total" };
    const running: ChartMeasure = { op: "sum", column: "total", derived: { kind: "running-total" } };
    const share: ChartMeasure = { op: "sum", column: "total", derived: { kind: "percent-of-total" } };
    const data: ChartData = { kind: "cartesian", points: months(100, 300), totals: { "sum:total": 400 } };
    const out = applyDerivedMeasures(data, [plain, running, share], false);
    if (out.kind !== "cartesian") throw new Error("cartesian expected");
    expect(out.points.map((point) => [point.values["sum:total"], point.values[plotKey(running)], point.values[plotKey(share)]])).toEqual([[100, 100, 0.25], [300, 400, 0.75]]);
    expect(out.derivedNotice).toBeUndefined();
    const cut = applyDerivedMeasures({ ...data, truncated: true }, [plain, running, share], false);
    if (cut.kind !== "cartesian") throw new Error("cartesian expected");
    // The share still divides by the server total; the running total is refused.
    expect(cut.points.map((point) => [point.values[plotKey(running)], point.values[plotKey(share)]])).toEqual([[null, 0.25], [null, 0.75]]);
    expect(cut.derivedNotice).toMatch(/running total needs every group/);
    expect(cut.derivedNotice).toMatch(/only its top groups/);
    // The server's row limit cut this one: no Top N to blame, or to remove.
    const limited = applyDerivedMeasures({ ...data, truncated: true, incomplete: "The row limit cut the groups." }, [running, { ...running, derived: { kind: "period-over-period", offset: 1 } }], false);
    if (limited.kind !== "cartesian") throw new Error("cartesian expected");
    expect(limited.derivedNotice).toMatch(/running total needs every group, and the server did not return them all/);
    expect(limited.derivedNotice).toMatch(/needs every period, and the server did not return them all/);
    expect(limited.derivedNotice).not.toMatch(/top groups/);
  });

  it("names and formats what a derived measure plots", () => {
    expect(plotLabel({ op: "sum", column: "total", derived: { kind: "running-total" } })).toBe("Running total of Sum of Total");
    expect(plotLabel({ op: "sum", column: "total", derived: { kind: "ratio", denominator: 1 } }, [{ op: "sum", column: "total" }, { op: "count" }])).toBe("Sum of Total per Count");
    expect(formatPercent(0.1234)).toBe("12%");
    expect(formatPercent(-0.025)).toBe("-2.5%");
  });
});
