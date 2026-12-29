import { useCallback, useState } from "react";
import type { ChartDefinition } from "./chart-model";
import type { DrillPath } from "./drill-model";

const TOP_LEVEL: DrillPath = [];

/**
 * Where a chart is drilled to, kept with the definition it belongs to: any
 * edit to the chart starts it at the top level again. The path is the same
 * object until it moves, so a chart request may be memoized on it.
 */
export function useDrillPath(definition: ChartDefinition): [DrillPath, (path: DrillPath) => void] {
  const [drill, setDrill] = useState<{ of: ChartDefinition; path: DrillPath }>({ of: definition, path: TOP_LEVEL });
  const setPath = useCallback((path: DrillPath) => setDrill({ of: definition, path }), [definition]);
  return [drill.of === definition ? drill.path : TOP_LEVEL, setPath];
}
