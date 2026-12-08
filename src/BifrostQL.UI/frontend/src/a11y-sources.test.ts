import { describe, expect, it } from "vitest";

// Accessibility facts that hold for every component, read off the sources so a
// new control is held to them without a per-component test. The browser-level
// guard is the axe pass in tests/BifrostQL.UI.E2E/tests/a11y.spec.ts; these catch
// the same mistakes at unit-test speed, and in screens the E2E pass doesn't open.
const raw = import.meta.glob(["./**/*.tsx", "!./**/*.test.tsx", "!./**/*.stories.tsx"], {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

// Strip comments so prose naming an attribute doesn't count. String literals are
// walked so a `//` inside one (a URL) is kept.
function stripComments(text: string): string {
  let out = "";
  let i = 0;
  while (i < text.length) {
    const c = text[i];
    const n = text[i + 1];
    if (c === "/" && n === "*") {
      const end = text.indexOf("*/", i + 2);
      i = end < 0 ? text.length : end + 2;
      continue;
    }
    if (c === "/" && n === "/") {
      const end = text.indexOf("\n", i);
      i = end < 0 ? text.length : end;
      continue;
    }
    if (c === '"' || c === "'" || c === "`") {
      let j = i + 1;
      while (j < text.length && text[j] !== c) j += text[j] === "\\" ? 2 : 1;
      out += text.slice(i, j + 1);
      i = j + 1;
      continue;
    }
    out += c;
    i++;
  }
  return out;
}

const code = Object.fromEntries(Object.entries(raw).map(([f, t]) => [f, stripComments(t)]));

describe("desktop UI accessibility source facts", () => {
  it("every resize separator comes from usePanelSize's separatorProps", () => {
    // A hand-written role="separator" that is focusable needs aria-valuenow,
    // valuemin and valuemax (axe aria-required-attr, critical); the hook's
    // separatorProps carry them, so handles must spread it instead.
    const offenders: string[] = [];
    let spreads = 0;
    for (const [file, text] of Object.entries(code)) {
      if (/role\s*=\s*\{?\s*["']separator["']/.test(text)) offenders.push(file);
      spreads += (text.match(/\.separatorProps\}/g) ?? []).length;
    }
    expect(offenders).toEqual([]);
    expect(spreads).toBeGreaterThan(0);
  });
});

// ── Contrast of the palette's text/background pairs (WCAG 2.2 AA, 1.4.3) ──
const css = import.meta.glob(["./app.css", "./connection/connection.css"], {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

/** app.css's palette block for a theme: `:root { ... }` (dark) or `:root.light { ... }`. */
function palette(theme: "dark" | "light"): string {
  const text = css["./app.css"].replace(/\/\*[\s\S]*?\*\//g, "");
  const open = theme === "dark" ? /(?<![\w.-]):root\s*\{/ : /(?<![\w.-]):root\.light\s*\{/;
  const m = open.exec(text);
  if (!m) throw new Error(`app.css: no ${theme} palette block`);
  return text.slice(m.index, text.indexOf("}", m.index));
}

/** A `--name: #rrggbb` constant in a theme's palette. */
function hex(theme: "dark" | "light", name: string): string {
  const m = palette(theme).match(new RegExp(`${name}\\s*:\\s*(#[0-9a-fA-F]{6})\\b`));
  if (!m) throw new Error(`${theme}: ${name} is not a #rrggbb constant`);
  return m[1];
}

function luminance(h: string): number {
  const [r, g, b] = [1, 3, 5]
    .map((i) => parseInt(h.slice(i, i + 2), 16) / 255)
    .map((c) => (c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: string, b: string): number {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
}

describe("desktop UI palette contrast", () => {
  // [foreground, background]: every text-on-surface pairing the palette
  // promises, held in BOTH themes. A filled control's label is --text-on-fill.
  const pairs: [string, string][] = [
    ["--text-on-fill", "--accent-action-fill"],
    ["--text-on-fill", "--accent-action-fill-hover"],
    ["--text-on-fill", "--accent-danger-fill"],
    ["--text-bright", "--void"],
    ["--text-primary", "--void-surface"],
    ["--text-primary", "--void-elevated"],
    ["--text-muted", "--void"],
    ["--text-muted", "--void-surface"],
    ["--text-muted", "--void-elevated"],
    ["--text-muted", "--void-highlight"],
    ["--text-secondary", "--void-elevated"],
    ["--text-secondary", "--void-highlight"],
    ["--accent-action", "--void"],
    // --ui-primary as text in the editor; the hovered-row surface is darker
    // than --void-surface, so these two bound it.
    ["--accent-action-text", "--void"],
    ["--accent-action-text", "--void-surface"],
    ["--accent-danger", "--void"],
    ["--accent-violet", "--void-surface"],
    ["--status-danger-text", "--void-surface"],
    ["--status-warning-text", "--void-surface"],
    ["--status-success-text", "--void-surface"],
    ["--status-selected-text", "--void-surface"],
    // The SQL editor's tokens on its surface and on the active line.
    ...["keyword", "string", "number", "comment", "type", "punctuation", "special"].flatMap((t): [string, string][] => [
      [`--syntax-${t}`, "--void-surface"],
      [`--syntax-${t}`, "--void-highlight"],
    ]),
  ];
  const themes = ["dark", "light"] as const;

  it.each(themes.flatMap((theme) => pairs.map(([fg, bg]) => [theme, fg, bg] as const)))("%s: %s on %s reaches 4.5:1", (theme, fg, bg) => {
    expect(contrast(hex(theme, fg), hex(theme, bg))).toBeGreaterThanOrEqual(4.5);
  });

  it("light: the hover/outline border reaches 3:1 on white (WCAG 1.4.11)", () => {
    // It outlines the theme switch, whose unchecked options have no fill of
    // their own; a slate-300 edge would be 1.5:1 there.
    expect(contrast(hex("light", "--void-border-hover"), hex("light", "--void-surface"))).toBeGreaterThanOrEqual(3);
  });

  it("white-text fills use the -fill tokens, never the text accents", () => {
    // `background: var(--accent-action)` under white text was 3.5:1 (shell) and
    // 2.9:1 (connection screen). Each rule block is checked for the pairing.
    const offenders: string[] = [];
    let fills = 0;
    for (const [file, text] of Object.entries(css)) {
      for (const block of text.replace(/\/\*[\s\S]*?\*\//g, "").split("}")) {
        const whiteText = /(^|[\s;{])color:\s*(white|#fff\b|#ffffff\b|var\(--text-bright\)|var\(--text-on-fill\))/.test(block);
        if (!whiteText) continue;
        if (/background(-color)?:\s*var\(--accent-(action|danger)(-hover)?\)/.test(block)) offenders.push(`${file}: ${block.trim().slice(0, 60)}`);
        if (/background(-color)?:\s*var\(--accent-(action|danger)-fill/.test(block)) fills++;
      }
    }
    expect(offenders).toEqual([]);
    expect(fills).toBeGreaterThan(0);
  });
});

/** Every opening tag `<name ...>` in a file, attributes included (JSX-aware). */
function openTags(text: string, name: string): string[] {
  const out: string[] = [];
  for (const m of text.matchAll(new RegExp(`<${name}(?=[\\s/>])`, "g"))) {
    let i = (m.index ?? 0) + m[0].length;
    let depth = 0;
    let quote: string | null = null;
    for (; i < text.length; i++) {
      const c = text[i];
      if (quote) { if (c === quote) quote = null; continue; }
      if (c === '"' || c === "'" || c === "`") { quote = c; continue; }
      if (c === "{") depth++;
      else if (c === "}") depth--;
      else if (c === ">" && depth === 0) break;
    }
    out.push(text.slice((m.index ?? 0) + m[0].length, i));
  }
  return out;
}

describe("desktop UI ARIA source facts", () => {
  it("aria-label sits only on elements with a role that takes a name", () => {
    // A span/div/p has no role, so ARIA prohibits naming it (axe
    // aria-prohibited-attr, serious, on 15 screens: the "HTTP transport" dot,
    // the dashboard grid). Give it a role (img, group, region, status) or drop
    // the label.
    const offenders: string[] = [];
    let labelled = 0;
    for (const [file, text] of Object.entries(code)) {
      for (const tag of ["span", "div", "p"]) {
        for (const attrs of openTags(text, tag)) {
          if (!/\baria-label\s*=/.test(attrs)) continue;
          labelled++;
          if (!/\brole\s*=|\.separatorProps\}/.test(attrs)) offenders.push(`${file}: <${tag}${attrs.replace(/\s+/g, " ").slice(0, 70)}`);
        }
      }
    }
    expect(offenders).toEqual([]);
    expect(labelled).toBeGreaterThan(0);
  });
});

describe("reduced motion", () => {
  // UI-067: only the connection screen honoured prefers-reduced-motion; the
  // editor's spinners, fetch bar, menus and dialogs animated regardless.
  const sheets = import.meta.glob(["./app.css"], { query: "?raw", import: "default", eager: true }) as Record<string, string>;

  it("the stylesheet settles every animation and transition under prefers-reduced-motion", () => {
    const text = Object.values(sheets).join("\n").replace(/\/\*[\s\S]*?\*\//g, "");
    const block = text.match(/@media\s*\(prefers-reduced-motion:\s*reduce\)\s*\{\s*\*\s*,\s*\*::before\s*,\s*\*::after\s*\{([^}]*)\}/);
    expect(block, "a universal reduced-motion rule").not.toBeNull();
    expect(block![1]).toMatch(/animation-duration:\s*0\.01ms\s*!important/);
    expect(block![1]).toMatch(/animation-iteration-count:\s*1\s*!important/);
    expect(block![1]).toMatch(/transition-duration:\s*0\.01ms\s*!important/);
  });
});
