import { createSavedObjectsClient, type SavedObject, type SavedObjectsClient } from "@standardbeagle/edit-db";
import { parseChartDefinition, storedChartDefinition, type ChartDefinition, type ChartDefinitionV2 } from "./chart-model";

export const chartStore = createSavedObjectsClient();
/** Charts are query sub-kind objects, preserving the single saved-object schema. */
export const CHART_SAVED_OBJECT_TYPE = "query" as const;

/** Saves in the oldest format that holds the chart (storedChartDefinition). */
export async function saveChart(client: SavedObjectsClient, object: Omit<SavedObject, "type"> & { definition: ChartDefinition }): Promise<SavedObject> {
  if (!parseChartDefinition(object.definition)) throw new Error("Invalid chart definition.");
  return client.put({ ...object, definition: storedChartDefinition(object.definition), type: CHART_SAVED_OBJECT_TYPE });
}
/** A saved chart as a v2 definition (a v1 save is upgraded), or null when the object is not a chart. */
export function openChart(object: SavedObject): ChartDefinitionV2 | null {
  return object.type === CHART_SAVED_OBJECT_TYPE ? parseChartDefinition(object.definition) : null;
}
