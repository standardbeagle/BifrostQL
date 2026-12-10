import type { ChartData, ChartDefinitionV2, ChartDrillFilter, ChartMeasure, ChartType } from "../chart-model";

/**
 * What every chart visual is given. A visual draws `data` (mapped from server
 * aggregate rows, never from page rows) inside a ChartBox.
 */
export interface ChartVisualProps {
  type: ChartType;
  data: ChartData;
  measures: ChartMeasure[];
  /** The grouped columns: the category axis, then the series when the type uses one. */
  dimensions: string[];
  /** The whole definition, when the caller has it (ordering, top-N, palette, hierarchy). */
  definition?: ChartDefinitionV2;
  /** A click on a mark, as grid filters; absent when the chart does not drill. */
  onDrill?: (filters: ChartDrillFilter[]) => void;
  /** Fill the box it is given (a dashboard tile) instead of the pane's 320px. */
  fill?: boolean;
}
