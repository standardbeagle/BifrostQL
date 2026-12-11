import { createSavedObjectsClient, type SavedObject, type SavedObjectsClient } from '@standardbeagle/edit-db';
import { parseSavedRecording, type SavedRecording } from './recording-model';

/** Recordings are `query` saved objects with their own definition kind, like charts and pivots. */
export const RECORDING_SAVED_OBJECT_TYPE = 'query' as const;

export const recordingStore: SavedObjectsClient = createSavedObjectsClient();

export interface SavedRecordingEntry {
  id: string;
  name: string;
  version: number;
  recording: SavedRecording;
}

/** Every saved recording; other `query` objects (queries, charts, pivots) are left out. */
export async function listRecordings(client: SavedObjectsClient, signal?: AbortSignal): Promise<SavedRecordingEntry[]> {
  const objects = await client.list(RECORDING_SAVED_OBJECT_TYPE, signal);
  const out: SavedRecordingEntry[] = [];
  for (const o of objects) {
    const recording = parseSavedRecording(o.definition);
    if (recording) out.push({ id: o.id, name: o.name, version: o.version, recording });
  }
  return out.sort((a, b) => b.recording.startedAt.localeCompare(a.recording.startedAt));
}

/** The saved recording already called `name` (names compare without case or edge spaces), if any. */
export function sameName(list: readonly SavedRecordingEntry[], name: string, except?: string): SavedRecordingEntry | undefined {
  const wanted = name.trim().toLocaleLowerCase();
  return list.find((e) => e.id !== except && e.name.trim().toLocaleLowerCase() === wanted);
}

/** The sentence for a name another saved recording already has. */
export const duplicateNameText = (name: string) =>
  `A saved recording is already called “${name.trim()}”. Choose another name, or rename or delete that one.`;

/** Renames a saved recording in place (same id, its current version, so a concurrent change is refused). */
export function renameRecording(client: SavedObjectsClient, entry: SavedRecordingEntry, name: string): Promise<SavedObject> {
  return client.put({ id: entry.id, type: RECORDING_SAVED_OBJECT_TYPE, name: name.trim(), definition: entry.recording, version: entry.version });
}

export function deleteRecording(client: SavedObjectsClient, entry: SavedRecordingEntry): Promise<void> {
  return client.remove(RECORDING_SAVED_OBJECT_TYPE, entry.id);
}

export function saveRecording(client: SavedObjectsClient, name: string, recording: SavedRecording, id?: string): Promise<SavedObject> {
  const newId = id ?? (typeof crypto !== 'undefined' && 'randomUUID' in crypto ? crypto.randomUUID() : `rec-${Date.now()}`);
  return client.put({ id: newId, type: RECORDING_SAVED_OBJECT_TYPE, name, definition: recording, version: 0 });
}
