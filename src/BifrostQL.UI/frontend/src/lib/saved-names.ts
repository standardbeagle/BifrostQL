import { randomUuid } from "@bifrostql/react";
import type { ConfirmOptions } from "./dialogs";

/**
 * One name per saved object of a kind. Every pane that saves (queries, charts,
 * pivots, reports, dashboards, forms) minted a fresh id on a new save, so
 * saving "Price by product" twice left two entries no one could tell apart in
 * the open list. Each pane asks {@link chooseSaveSlot} where a save goes.
 */

/** Names compare trimmed and case-insensitively: "Orders " and "orders" are one name. */
export function sameSavedName(a: string, b: string): boolean {
  return a.trim().toLocaleLowerCase() === b.trim().toLocaleLowerCase();
}

/** The saved object other than `selfId` already holding `name`, or null. */
export function findNameClash<T extends { id: string; name: string }>(objects: readonly T[], name: string, selfId: string | null | undefined): T | null {
  return objects.find((object) => object.id !== selfId && sameSavedName(object.name, name)) ?? null;
}

export interface SaveSlot {
  id: string;
  version: number;
}

export type SaveSlotChoice =
  | { slot: SaveSlot }
  /** The user declined to replace the other object: nothing is saved, nothing to report. */
  | { cancelled: true }
  /** The save would rename an existing object onto another's name: the sentence to show. */
  | { refused: string };

/**
 * Where a save of `name` goes:
 * - no other object of the kind has the name: the open object (`active`), or a new one;
 * - a new object would take another's name: ask to replace it, and if the user
 *   agrees write over that object (its id and version, so the store's
 *   optimistic check still applies);
 * - an open object would be renamed onto another's name: refused, since
 *   replacing would also delete the open one behind the user's back.
 */
export async function chooseSaveSlot(args: {
  objects: readonly { id: string; name: string; version: number }[];
  name: string;
  active: SaveSlot | null | undefined;
  /** The kind in a sentence: "chart", "pivot", "saved query". */
  noun: string;
  confirm: (options: ConfirmOptions) => Promise<boolean>;
  /** Id for a new object; a random UUID unless the kind has its own source. */
  newId?: () => string;
}): Promise<SaveSlotChoice> {
  const { objects, name, active, noun, confirm, newId = randomUuid } = args;
  const clash = findNameClash(objects, name, active?.id);
  if (!clash) return { slot: active ? { id: active.id, version: active.version } : { id: newId(), version: 0 } };
  if (active) return { refused: `Another ${noun} is already named "${clash.name}". Choose a different name.` };
  const replace = await confirm({
    title: `Replace "${clash.name}"?`,
    description: `A ${noun} named "${clash.name}" already exists. Replace it with this one? Its current contents will be lost.`,
    confirmLabel: "Replace",
    destructive: true,
  });
  return replace ? { slot: { id: clash.id, version: clash.version } } : { cancelled: true };
}
