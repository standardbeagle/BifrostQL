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

export function saveRecording(client: SavedObjectsClient, name: string, recording: SavedRecording, id?: string): Promise<SavedObject> {
  const newId = id ?? (typeof crypto !== 'undefined' && 'randomUUID' in crypto ? crypto.randomUUID() : `rec-${Date.now()}`);
  return client.put({ id: newId, type: RECORDING_SAVED_OBJECT_TYPE, name, definition: recording, version: 0 });
}
