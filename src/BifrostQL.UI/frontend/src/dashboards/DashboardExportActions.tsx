import { useRef, useState } from "react";
import type { SavedObject, SavedObjectsClient } from "@standardbeagle/edit-db";
import { renderElementPng } from "../charts/export-image";
import { exportFileBase, saveBlobFile, saveTextFile } from "../lib/save-file";
import type { DashboardDefinition } from "./dashboard-model";
import { buildDashboardFile, importDashboardFile, parseDashboardFile } from "./dashboard-file";
import "./dashboard-print.css";

/** The class the pane carries while it prints: a page-wide grid the charts lay out for before the print dialog opens. */
export const PRINTING_CLASS = "bifrost-dashboard-pane--printing";

const nextFrame = () => new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));

/**
 * Print to PDF: the pane takes the landscape page's width, the charts lay out
 * again for it (their containers observe their size), and then the print
 * dialog opens; the dashboard print stylesheet keeps only the tiles.
 */
export async function printDashboard(pane: HTMLElement, print: () => void = () => window.print()): Promise<void> {
  pane.classList.add(PRINTING_CLASS);
  // A webview whose print() returns before it renders the page still has the
  // print layout until `afterprint`; one that blocks fires it before returning.
  const done = () => { pane.classList.remove(PRINTING_CLASS); window.removeEventListener("afterprint", done); };
  window.addEventListener("afterprint", done);
  try {
    window.dispatchEvent(new Event("resize"));
    await nextFrame(); await nextFrame(); await new Promise((resolve) => setTimeout(resolve, 150));
    print();
  } catch (reason) { done(); throw reason; }
}

/**
 * The dashboard toolbar's export actions: a PNG of the tiles, print to PDF,
 * and the dashboard as a file to share (with the saved charts and queries its
 * tiles bind to), plus importing such a file.
 */
export function DashboardExportActions({ name, definition, objects, store, onImported, onError }: { name: string; definition: DashboardDefinition; objects: readonly SavedObject[]; store: SavedObjectsClient; onImported: (object: SavedObject) => void; onError: (message: string | null) => void }) {
  const anchor = useRef<HTMLSpanElement>(null);
  const fileInput = useRef<HTMLInputElement>(null);
  const [status, setStatus] = useState<string | null>(null);
  const fileBase = exportFileBase(name, "dashboard");
  const run = (action: () => Promise<string | null | void>) => { onError(null); setStatus(null); void action().then((message) => { if (message) setStatus(message); }).catch((reason) => onError(reason instanceof Error ? reason.message : String(reason))); };
  const grid = () => anchor.current?.closest(".bifrost-dashboard-main")?.querySelector<HTMLElement>(".bifrost-dashboard-grid");
  const pane = () => anchor.current?.closest<HTMLElement>(".bifrost-dashboard-pane");
  const empty = definition.tiles.length === 0;
  return <span ref={anchor} className="bifrost-dashboard-export">
    <button type="button" disabled={empty} onClick={() => run(async () => { const element = grid(); if (!element) return; const path = await saveBlobFile(`${fileBase}.png`, await renderElementPng(element)); return path ? `Saved ${path}` : null; })}>Export PNG</button>
    <button type="button" disabled={empty} onClick={() => run(async () => { const element = pane(); if (element) await printDashboard(element); })}>Print / PDF</button>
    <button type="button" disabled={empty} onClick={() => run(async () => { const path = await saveTextFile(`${fileBase}.dashboard.json`, JSON.stringify(buildDashboardFile(name, definition, objects), null, 2), "application/json;charset=utf-8;"); return path ? `Saved ${path}` : null; })}>Export file</button>
    <button type="button" onClick={() => fileInput.current?.click()}>Import file</button>
    <input ref={fileInput} type="file" accept=".json,application/json" hidden aria-label="Dashboard file to import" onChange={(event) => {
      const file = event.target.files?.[0];
      event.target.value = "";
      if (!file) return;
      run(async () => { const imported = await importDashboardFile(parseDashboardFile(await file.text()), store, objects); onImported(imported); return `Imported "${imported.name}".`; });
    }} />
    {status && <span role="status" className="bifrost-dashboard-export__status">{status}</span>}
  </span>;
}
