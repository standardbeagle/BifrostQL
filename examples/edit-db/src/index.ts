import { Editor } from './editor';

export default Editor;
export { Editor };
export type { GraphQLFetcher } from './common/fetcher';
export { HttpGraphQLFetcher, GraphQLRequestError, fetcherTransport } from './common/fetcher';
export { useTableMutation } from './hooks/useTableMutation';
export type { UseTableMutationResult } from './hooks/useTableMutation';
// A host's own bottom-edge notices sit above the grid's pager (R2-18).
export { useToastInset, useToastClearance } from './hooks/useToast';
export {
  createSavedObjectsClient,
  parseSavedObject,
  SavedObjectConflictError,
  SAVED_OBJECTS_PATH,
} from './common/saved-objects';
export type {
  SavedObject,
  SavedObjectType,
  SavedObjectsClient,
} from './common/saved-objects';
export { FormRunner, FormRunnerView, resolveDefinitionTable } from './components/form-runner';
export { FormRunnerHost } from './components/form-runner-host';
export { notifyRowsChanged } from './lib/editor-clients';
export { parseFormDefinition, visibleFields } from './lib/form-definition';
export type { FormDefinition, FormField, FormControlType } from './lib/form-definition';
export type { FieldWidgetHint } from './lib/form-widget';
export {
  buildCsv,
  buildJson,
  formatCsvCell,
  exportAllRows,
  downloadTextFile,
  filenameFor,
  mimeFor,
  UTF8_BOM,
  DEFAULT_ROW_CAP,
} from './lib/export';
export type {
  ExportFormat,
  JsonMode,
  CsvOptions,
  JsonOptions,
  ExportPage,
  ExportResult,
  ExportRunner,
  RunExportOptions,
} from './lib/export';
export { serializeColumnFilters, deserializeColumnFilters } from './lib/query-builder';
export type { TableAction } from './lib/table-action';
export type { SaveFileRequest } from './hooks/useEditorConfig';
export { ConfirmDialog } from './components/confirm-dialog';
export { useRovingToolbar } from './hooks/useRovingToolbar';
export type { RovingToolbar } from './hooks/useRovingToolbar';
export { PromptDialog } from './components/prompt-dialog';
export type { Table, Column } from './types/schema';
export { resultCellFormatter } from './lib/format-value';
export type { CellFormatter } from './lib/format-value';
// Linked-row labels by key, for surfaces that hold only an FK value (pivot, charts).
export { fetchForeignLabels, FOREIGN_LABEL_BATCH } from './lib/foreign-labels';
export type { ForeignLabelLookup, ForeignLabelMap } from './lib/foreign-labels';
export { unmatchedKeyText, unmatchedRowPhrase } from './lib/row-label';
// Binary inspection (hex, PDF, broken-image diagnosis), shared with the desktop SQL console.
export { BinaryViewer } from './components/binary/BinaryViewer';
export type { BinaryViewerProps } from './components/binary/BinaryViewer';
export { bytesSource, base64Source, blobUrlSource } from './components/binary/binary-source';
export type { BinarySource, BinaryChunk } from './components/binary/binary-source';
export { setPdfWorkerSrc } from './components/binary/PdfView';
export { diagnoseBinary, detectFormat, base64ToBytes } from './lib/binary-diagnose';
export type { BinaryDiagnosis, DiagnoseInput } from './lib/binary-diagnose';
export { isBinaryDbType } from './lib/content-detect';
