// @vitest-environment jsdom
import { act, cleanup, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ChartBox } from "./chart-frame";

vi.mock("recharts", () => ({
  ResponsiveContainer: ({ children }: { children?: React.ReactNode }) => <div data-testid="responsive">{children}</div>,
}));

/** A ResizeObserver the test drives: `resize(width)` reports a new box to every observer. */
let observers: Array<(entries: Array<{ contentRect: { width: number } }>) => void> = [];
const resize = (width: number) => act(() => { for (const notify of observers) notify([{ contentRect: { width } }]); });
let measured = 0;

beforeEach(() => {
  observers = [];
  vi.stubGlobal("ResizeObserver", class {
    readonly notify: (entries: Array<{ contentRect: { width: number } }>) => void;
    constructor(notify: (entries: Array<{ contentRect: { width: number } }>) => void) { this.notify = notify; }
    observe() { observers.push(this.notify); }
    disconnect() { observers = observers.filter((notify) => notify !== this.notify); }
  });
  vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(() => ({ width: measured, height: 0, top: 0, left: 0, right: measured, bottom: 0, x: 0, y: 0, toJSON: () => ({}) }) as DOMRect);
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

// Seen once: every chart in a pane kept mounted behind another (or a collapsed
// card) logged Recharts' "The width(0) and height(0) of chart should be greater than 0".
describe("ChartBox", () => {
  it("draws nothing into a box with no width, and draws once it has one", () => {
    measured = 0;
    render(<ChartBox><svg /></ChartBox>);
    expect(screen.queryByTestId("responsive")).toBeNull();
    resize(480);
    expect(screen.getByTestId("responsive")).toBeTruthy();
    resize(0);
    expect(screen.queryByTestId("responsive")).toBeNull();
  });

  it("draws at once into a box that already has a width, filled or not", () => {
    measured = 320;
    render(<><ChartBox><svg /></ChartBox><ChartBox fill><svg /></ChartBox></>);
    expect(screen.getAllByTestId("responsive")).toHaveLength(2);
  });
});
