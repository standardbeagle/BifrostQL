import { describe, expect, it } from "vitest";
import assistantCss from "./assistant.css?raw";
import appCss from "../app.css?raw";

/** The declarations of the one rule whose selector is exactly `selector`. */
function rule(css: string, selector: string): string {
  // Top-level rules only: a reduced-motion @media block also names the transcript.
  const text = css.replace(/\/\*[\s\S]*?\*\//g, "").replace(/@media[^{]*\{(?:[^{}]*\{[^{}]*\})*[^{}]*\}/g, "");
  const escaped = selector.replace(/[.*+?^${}()|[\]\\-]/g, "\\$&");
  const matches = [...text.matchAll(new RegExp(`(?:^|[\\s}])${escaped}\\s*\\{([^}]*)\\}`, "g"))];
  expect(matches).toHaveLength(1);
  return matches[0][1];
}

// H-47: after two questions the document was 1456 px tall in an 880 px window and
// the app header scrolled away. The data tables' screen-reader spans are
// absolute; with no positioned ancestor they sat at their offset in the
// transcript's content, past its scroll box, and stretched the page.
describe("assistant layout", () => {
  it("makes the transcript the positioned ancestor of what scrolls inside it", () => {
    expect(rule(assistantCss, ".assistant-transcript")).toMatch(/(^|;)\s*position:\s*relative\s*(;|$)/);
    expect(rule(assistantCss, ".assistant-transcript")).toMatch(/overflow-y:\s*auto/);
  });

  it("pins a screen-reader span to its positioned ancestor's corner", () => {
    const srOnly = rule(appCss, ".bifrost-sr-only");
    expect(srOnly).toMatch(/position:\s*absolute/);
    expect(srOnly).toMatch(/(^|;)\s*top:\s*0\s*(;|$)/);
    expect(srOnly).toMatch(/(^|;)\s*left:\s*0\s*(;|$)/);
  });
});
