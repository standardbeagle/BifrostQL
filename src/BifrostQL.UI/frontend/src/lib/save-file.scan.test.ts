import { describe, expect, it } from "vitest";

/**
 * Every export in the desktop UI saves through lib/save-file.ts: the native
 * save dialog in the desktop window, an anchor download only in a browser.
 * An `<a download>` click inside the webview saves silently into Downloads on
 * Linux (WebKitGTK, measured) with no dialog and no path shown, and Photino
 * implements no download delegate on macOS (WKWebView), so a pane that clicks
 * an anchor itself never shows the user where the file went. The report
 * runner, the SQL console's result grid and the ERD export did.
 */
const sources = import.meta.glob(["../**/*.{ts,tsx}", "!../**/*.test.{ts,tsx}", "!../**/*.stories.tsx"], {
  eager: true, query: "?raw", import: "default",
}) as Record<string, string>;

const SEAM = "./save-file.ts";
/** The ways a source can start a download without the seam. */
const DOWNLOADS = [/\.download\s*=/g, /\bdownload=\{/g, /\bdownload(?:Text|Binary)File\b/g, /\.toDataURL\(/g];

function hits(text: string): string[] {
  return DOWNLOADS.flatMap((pattern) => [...text.matchAll(pattern)].map((m) => m[0]));
}

describe("export downloads", () => {
  it("start only in lib/save-file.ts", () => {
    const offenders = Object.entries(sources)
      .filter(([file]) => file !== SEAM)
      .flatMap(([file, text]) => hits(text).map((hit) => `${file}: ${hit}`));
    expect(offenders).toEqual([]);
  });

  it("are found where they are (control)", () => {
    // The seam's browser fallbacks: one anchor download, one edit-db text download.
    expect(hits(sources[SEAM] ?? "")).toEqual([".download =", "downloadTextFile", "downloadTextFile"]);
  });
});
