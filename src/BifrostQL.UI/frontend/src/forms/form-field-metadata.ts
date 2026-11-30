import type { FieldWidgetHint } from "@standardbeagle/edit-db";

/** Where a host mounts the app-metadata overlay (`UseBifrostAppMetadata`). */
export const APP_METADATA_PATH = "/_app-metadata";

/**
 * The app-metadata overlay's field hints for one bound table, keyed by column
 * name, or `undefined` when the host serves no overlay (404, network error,
 * unreadable body) or has no entry for the table. The overlay is optional: a
 * form then runs from its saved definition alone.
 *
 * `table` is the form's qualified `schema.table`, which is how the overlay keys
 * its `entities`.
 */
export async function loadFormFieldMetadata(
  table: string,
  fetchImpl: typeof fetch = globalThis.fetch,
  url: string = APP_METADATA_PATH,
): Promise<Record<string, FieldWidgetHint> | undefined> {
  try {
    const response = await fetchImpl(url, { credentials: "same-origin", headers: { Accept: "application/json" } });
    if (!response.ok) return undefined;
    const body = (await response.json()) as { entities?: Record<string, { fields?: Record<string, unknown> }> } | null;
    const fields = body?.entities?.[table]?.fields;
    if (!fields || typeof fields !== "object") return undefined;
    const hints: Record<string, FieldWidgetHint> = {};
    for (const [column, raw] of Object.entries(fields)) {
      if (!raw || typeof raw !== "object") continue;
      const field = raw as Record<string, unknown>;
      hints[column] = {
        widget: typeof field.widget === "string" ? field.widget : undefined,
        visible: typeof field.visible === "boolean" ? field.visible : undefined,
        readOnly: typeof field.readOnly === "boolean" ? field.readOnly : undefined,
      };
    }
    return hints;
  } catch {
    return undefined;
  }
}
