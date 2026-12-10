import { downloadTextFile } from "@standardbeagle/edit-db";
import { isNativeSaveAvailable, saveBinaryFileNative, saveTextFileNative } from "./file-bridge";

/**
 * Where a pane's export goes: the desktop shell's save dialog when the
 * in-process bridge is up, else a browser download. Every export in the panes
 * goes through here, so none of them depends on the webview honouring an
 * `<a download>` click. Resolves to the saved path, or null when the user
 * cancelled the dialog or the browser took the download.
 */
export async function saveTextFile(filename: string, content: string, mime: string): Promise<string | null> {
  if (isNativeSaveAvailable()) {
    const result = await saveTextFileNative(filename, content);
    return result.saved ? result.path ?? null : null;
  }
  downloadTextFile(content, filename, mime);
  return null;
}

/** A binary export (a PNG): the native save dialog, else a browser download of the blob. */
export async function saveBlobFile(filename: string, blob: Blob): Promise<string | null> {
  if (isNativeSaveAvailable()) {
    const result = await saveBinaryFileNative(filename, await blobToBase64(blob));
    return result.saved ? result.path ?? null : null;
  }
  if (typeof document === "undefined") return null;
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = filename;
  document.body.appendChild(link);
  link.click();
  link.remove();
  URL.revokeObjectURL(url);
  return null;
}

async function blobToBase64(blob: Blob): Promise<string> {
  const bytes = new Uint8Array(await blob.arrayBuffer());
  let binary = "";
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(binary);
}

/** A file name from a user-chosen title: letters, digits, dashes and underscores, never empty. */
export function exportFileBase(title: string, fallback: string): string {
  const base = title.trim().replace(/[^\p{L}\p{N}_-]+/gu, "-").replace(/^-+|-+$/g, "").slice(0, 80);
  return base || fallback;
}
