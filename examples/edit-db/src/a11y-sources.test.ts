import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

// Accessibility facts that hold for every component, read off the sources so a
// new control is held to them without a per-component test. The browser-level
// guard is the axe pass in tests/BifrostQL.UI.E2E/tests/a11y.spec.ts; these catch
// the same mistakes at unit-test speed, and in screens the E2E pass doesn't open.
const raw = import.meta.glob(["./**/*.tsx", "!./**/*.test.tsx", "!./**/*.stories.tsx", "!./stories/**"], {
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

/**
 * The string literals in a file, each closed by its own quote character. A
 * pattern closing on any quote (`["'`][^"'`]*["'`]`) fell out of step at the
 * first literal holding another quote character, and from there read the gaps
 * between literals as literals: it missed 69 of the 385 class strings, so the
 * -fill fact below never looked at those.
 */
function stringLiterals(text: string): string[] {
  return [...text.matchAll(/"(?:[^"\\\n]|\\.)*"|'(?:[^'\\\n]|\\.)*'|`(?:[^`\\]|\\.)*`/g)].map((m) => m[0]);
}

describe("edit-db accessibility source facts", () => {
  it("every resize separator spreads usePanelSize's separatorProps or carries its value", () => {
    // A focusable role="separator" needs aria-valuenow (axe aria-required-attr,
    // critical). Panel handles spread the hook's separatorProps; a hand-written
    // one (the grid's column handles, sized by the table library) states its
    // value, takes focus and handles keys itself.
    const offenders: string[] = [];
    let spreads = 0;
    let handWritten = 0;
    for (const [file, text] of Object.entries(code)) {
      spreads += (text.match(/\.separatorProps\}/g) ?? []).length;
      const separators = (text.match(/\brole\s*=\s*\{?\s*["']separator["']/g) ?? []).length;
      let checked = 0;
      for (const t of openTags(text, "div")) {
        if (!/\brole\s*=\s*\{?\s*["']separator["']/.test(t.attrs)) continue;
        checked++;
        if (!/\baria-valuenow\s*=/.test(t.attrs) || !/\baria-valuemin\s*=/.test(t.attrs)
          || !/\btabIndex\s*=/.test(t.attrs) || !/\bonKeyDown\s*=/.test(t.attrs)) {
          offenders.push(file);
        }
      }
      // A separator role on anything but a <div> is not checked above: flag it.
      if (checked !== separators) offenders.push(`${file}: role="separator" outside a <div>`);
      handWritten += checked;
    }
    expect(offenders).toEqual([]);
    expect(spreads).toBeGreaterThan(0);
    expect(handWritten).toBeGreaterThan(0);
  });
});

describe("edit-db contrast source facts", () => {
  it("reads every string literal, each closed by its own quote", () => {
    // Control for the scans below: a literal holding the other quote characters
    // does not swallow the next one.
    expect(stringLiterals(`a("it's", 'say "hi"'); b(\`x\`, "text-amber-500")`)).toEqual([`"it's"`, `'say "hi"'`, "`x`", `"text-amber-500"`]);
  });

  it("filled primary/destructive controls use the -fill tokens", () => {
    // --ui-primary / --ui-destructive double as text colours on the page, so a
    // host keeps them light; a filled control under -foreground text reads the
    // separate -fill token, which a host can darken to reach 4.5:1.
    const offenders: string[] = [];
    let fills = 0;
    for (const [file, text] of Object.entries(code)) {
      for (const cls of stringLiterals(text)) {
        if (/(^|[\s"'`:])bg-(primary|destructive)(?![-/\w])/.test(cls) && /text-(primary|destructive)-foreground/.test(cls)) {
          offenders.push(`${file}: ${cls.slice(0, 80)}`);
        }
        if (/bg-(primary|destructive)-fill/.test(cls)) fills++;
      }
    }
    expect(offenders).toEqual([]);
    expect(fills).toBeGreaterThan(0);
  });

  it("a palette text colour is dark enough for a light page, with its own dark: variant", () => {
    // The editor's light defaults (and the desktop UI's light theme) put text
    // on white: text-amber-500 was 2.1:1 there and text-amber-600 3.2:1 (the
    // near-limit character count, the grid's unsaved-rows count). A light-mode
    // shade below 700 is too pale on white; a 700+ shade is too dark on the
    // dark theme's surfaces, so it needs a dark: partner.
    const offenders: string[] = [];
    let checked = 0;
    for (const [file, text] of Object.entries(code)) {
      for (const literal of stringLiterals(text)) {
        for (const t of literal.matchAll(/(?<![\w:-])text-(red|orange|amber|yellow|lime|green|emerald|teal|cyan|sky|blue|indigo|violet|purple|fuchsia|pink|rose)-(\d{2,3})(?![\w/-])/g)) {
          checked++;
          const shade = Number(t[2]);
          if (shade < 700) offenders.push(`${file}: ${t[0]} (light shade below 700)`);
          else if (!new RegExp(`dark:text-${t[1]}-\\d`).test(literal)) offenders.push(`${file}: ${t[0]} (no dark: variant)`);
        }
      }
    }
    expect(offenders).toEqual([]);
    expect(checked).toBeGreaterThan(0);
  });

  it("text-bearing elements don't fade muted text with an opacity modifier", () => {
    // text-muted-foreground/60 on an HTML element (the NULL placeholder, the
    // empty-state hints, sidebar column counts) fell to 2.6-3.7:1. Icons
    // (capitalised components) may fade; text may not.
    const offenders: string[] = [];
    for (const [file, text] of Object.entries(code)) {
      for (const m of text.matchAll(/<[a-z][\w-]*\b[^>]*\btext-(?:muted-)?foreground\/\d+/g)) {
        offenders.push(`${file}: ${m[0].slice(0, 80)}`);
      }
    }
    expect(offenders).toEqual([]);
  });
});

/** Every opening tag `<name ...>` in a file, attributes included (JSX-aware). */
function openTags(text: string, name: string): { attrs: string; end: number; selfClosing: boolean }[] {
  const out: { attrs: string; end: number; selfClosing: boolean }[] = [];
  const re = new RegExp(`<${name}(?=[\\s/>])`, "g");
  for (const m of text.matchAll(re)) {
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
    const attrs = text.slice((m.index ?? 0) + m[0].length, i);
    out.push({ attrs, end: i + 1, selfClosing: attrs.trimEnd().endsWith("/") });
  }
  return out;
}

const NAMED = /\baria-label(ledby)?\s*=|\btitle\s*=/;

describe("edit-db accessible-name source facts", () => {
  it("every select trigger and text input has an accessible name", () => {
    // axe button-name (critical) flagged the quick-search column picker; the
    // filter submenus' operator pickers and value inputs were named only by a
    // placeholder. A control needs aria-label, aria-labelledby, or an id a
    // <Label htmlFor> points at.
    const offenders: string[] = [];
    let checked = 0;
    for (const [file, text] of Object.entries(code)) {
      for (const tag of ["SelectTrigger", "Input", "Textarea", "input", "textarea", "select"]) {
        for (const t of openTags(text, tag)) {
          if (/\btype\s*=\s*["'](checkbox|radio|hidden|file)["']/.test(t.attrs)) continue;
          checked++;
          // A spread ({...props}) forwards a name from the caller.
          const named = NAMED.test(t.attrs) || /\{\.\.\.\w+\}/.test(t.attrs) || /\bid\s*=/.test(t.attrs);
          if (!named) offenders.push(`${file}: <${tag}${t.attrs.replace(/\s+/g, " ").slice(0, 70)}`);
        }
      }
    }
    expect(offenders).toEqual([]);
    expect(checked).toBeGreaterThan(10);
  });

  it("every icon-only button has an accessible name", () => {
    // A button whose only child is an icon reads as "button" to a screen
    // reader (axe button-name, critical).
    const offenders: string[] = [];
    let iconOnly = 0;
    for (const [file, text] of Object.entries(code)) {
      for (const tag of ["Button", "button"]) {
        for (const t of openTags(text, tag)) {
          if (t.selfClosing) continue;
          const close = text.indexOf(`</${tag}>`, t.end);
          if (close < 0) continue;
          const inner = text.slice(t.end, close)
            .replace(/<[A-Z][\w.]*\b[^>]*\/>/g, "") // self-closing components (icons)
            .trim();
          if (inner !== "") continue;
          iconOnly++;
          if (!NAMED.test(t.attrs) && !/\{\.\.\.\w*\}/.test(t.attrs)) {
            offenders.push(`${file}: <${tag}${t.attrs.replace(/\s+/g, " ").slice(0, 70)}`);
          }
        }
      }
    }
    expect(offenders).toEqual([]);
    expect(iconOnly).toBeGreaterThan(0);
  });
});

describe("edit-db ARIA source facts", () => {
  it("aria-label sits only on elements with a role that takes a name", () => {
    // A span/div/p has no role, so ARIA prohibits naming it (axe
    // aria-prohibited-attr, serious). Give it a role or drop the label.
    const offenders: string[] = [];
    let labelled = 0;
    for (const [file, text] of Object.entries(code)) {
      for (const tag of ["span", "div", "p"]) {
        for (const t of openTags(text, tag)) {
          if (!/\baria-label\s*=/.test(t.attrs)) continue;
          labelled++;
          if (!/\brole\s*=|\.separatorProps\}/.test(t.attrs)) offenders.push(`${file}: <${tag}${t.attrs.replace(/\s+/g, " ").slice(0, 70)}`);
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
  // Read from disk: vitest hands CSS modules over empty unless css processing is
  // on, even with ?raw.
  const sheets = { "./globals.css": readFileSync(`${process.cwd()}/src/globals.css`, "utf8") };

  it("the stylesheet settles every animation and transition under prefers-reduced-motion", () => {
    const text = Object.values(sheets).join("\n").replace(/\/\*[\s\S]*?\*\//g, "");
    const block = text.match(/@media\s*\(prefers-reduced-motion:\s*reduce\)\s*\{\s*\*\s*,\s*\*::before\s*,\s*\*::after\s*\{([^}]*)\}/);
    expect(block, "a universal reduced-motion rule").not.toBeNull();
    expect(block![1]).toMatch(/animation-duration:\s*0\.01ms\s*!important/);
    expect(block![1]).toMatch(/animation-iteration-count:\s*1\s*!important/);
    expect(block![1]).toMatch(/transition-duration:\s*0\.01ms\s*!important/);
  });
});

describe("edit-db error announcement source facts", () => {
  it("an error message shown in the page sits in an alert", () => {
    // UI-061: a refused save (a constraint, a duplicate key) painted a red
    // banner that screen readers never heard. Every {<x>error.message} the
    // editor renders sits in role="alert" (or the Alert component, which has it).
    const offenders: string[] = [];
    let shown = 0;
    for (const [file, text] of Object.entries(code)) {
      for (const m of text.matchAll(/(?<!\$)\{\(?\w*[eE]rror(?: as Error\))?\??\.message\}/g)) {
        shown++;
        const window = text.slice(Math.max(0, m.index! - 600), m.index!);
        const start = Math.max(window.lastIndexOf("&&"), window.lastIndexOf("return"), window.lastIndexOf("? ("));
        if (!/role="alert"|<Alert\b/.test(window.slice(start))) {
          offenders.push(`${file}: ${text.slice(m.index!, m.index! + 40)}`);
        }
      }
    }
    expect(offenders).toEqual([]);
    expect(shown).toBeGreaterThan(10);
  });
});
