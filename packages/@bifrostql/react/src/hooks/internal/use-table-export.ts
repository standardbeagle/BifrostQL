import { useCallback, useEffect, useRef } from 'react';
import {
  assertCanDownload,
  rowsToCsv,
  rowsToJson,
  rowsToTsv,
  triggerDownload,
} from '../../utils/table-export';
import type {
  ColumnConfig,
  ExportConfig,
  ExportFormat,
  ExportResult,
  ExportState,
} from '../use-bifrost-table.types';

export interface UseTableExportOptions {
  columnOrder: string[];
  visibleColumns: string[];
  columns: ColumnConfig[];
  data: Record<string, unknown>[];
  exportConfig: ExportConfig | undefined;
  table: string;
  /** Reads every row of the current query, for `allPages`. */
  fetchAll: ExportState['fetchAll'];
}

function assertCanCopy(): void {
  if (typeof navigator === 'undefined' || !navigator.clipboard) {
    throw new Error(
      'Cannot copy the rows: there is no clipboard here (a browser has one on https pages and localhost only).',
    );
  }
}

/** Derives export actions (CSV, Excel/TSV, JSON, clipboard) from the visible,
 * ordered columns and the loaded page, or every row of the query. */
export function useTableExport({
  columnOrder,
  visibleColumns,
  columns,
  data,
  exportConfig,
  table,
  fetchAll,
}: UseTableExportOptions): ExportState {
  const getExportFields = useCallback((): {
    fields: string[];
    headers: string[];
  } => {
    const orderedVisible = columnOrder.filter((f) =>
      visibleColumns.includes(f),
    );
    const headers = orderedVisible.map((f) => {
      const col = columns.find((c) => c.field === f);
      return col?.header ?? f;
    });
    return { fields: orderedVisible, headers };
  }, [columnOrder, visibleColumns, columns]);

  // Every all-pages read this table started, aborted when the table unmounts: a download nobody waited
  // for must not appear after the table is gone.
  const reads = useRef(new Set<AbortController>());
  useEffect(() => {
    const live = reads.current;
    return () => {
      for (const controller of live) controller.abort();
      live.clear();
    };
  }, []);

  // The loaded page, or every row of the query when `allPages` is asked
  // for. Writing the page happens synchronously in the caller's event (a
  // download must start inside the click); every page waits for the read.
  const withRows = useCallback(
    async (
      allPages: boolean | undefined,
      // Throws where the rows cannot go anywhere, before any is read.
      assertCanWrite: () => void,
      write: (rows: Record<string, unknown>[]) => void | Promise<void>,
    ): Promise<ExportResult> => {
      assertCanWrite();
      if (!allPages) {
        await write(data);
        return { rows: data.length, truncated: false };
      }
      const controller = new AbortController();
      reads.current.add(controller);
      return fetchAll(controller.signal)
        .then(async ({ rows, truncated }) => {
          if (controller.signal.aborted) {
            throw new DOMException('The export was aborted.', 'AbortError');
          }
          await write(rows);
          return { rows: rows.length, truncated };
        })
        .finally(() => reads.current.delete(controller));
    },
    [data, fetchAll],
  );

  const exportCsv = useCallback(
    (allPages?: boolean) =>
      withRows(allPages, assertCanDownload, (rows) => {
        const { fields: exportFields, headers } = getExportFields();
        const csv = rowsToCsv(
          rows,
          exportFields,
          headers,
          exportConfig?.formatters,
        );
        const filename = `${exportConfig?.filename ?? table}-export.csv`;
        triggerDownload(csv, filename, 'text/csv;charset=utf-8;');
      }),
    [withRows, getExportFields, exportConfig, table],
  );

  const exportExcel = useCallback(
    (allPages?: boolean) =>
      withRows(allPages, assertCanDownload, (rows) => {
        const { fields: exportFields, headers } = getExportFields();
        const tsv = rowsToTsv(
          rows,
          exportFields,
          headers,
          exportConfig?.formatters,
        );
        const filename = `${exportConfig?.filename ?? table}-export.xls`;
        triggerDownload(tsv, filename, 'application/vnd.ms-excel');
      }),
    [withRows, getExportFields, exportConfig, table],
  );

  const exportJson = useCallback(
    (allPages?: boolean) =>
      withRows(allPages, assertCanDownload, (rows) => {
        const { fields: exportFields } = getExportFields();
        const json = rowsToJson(rows, exportFields, exportConfig?.formatters);
        const filename = `${exportConfig?.filename ?? table}-export.json`;
        triggerDownload(json, filename, 'application/json');
      }),
    [withRows, getExportFields, exportConfig, table],
  );

  const copyToClipboard = useCallback(
    (allPages?: boolean): Promise<ExportResult> => {
      return withRows(allPages, assertCanCopy, (rows) => {
        const { fields: exportFields, headers } = getExportFields();
        const tsv = rowsToTsv(
          rows,
          exportFields,
          headers,
          exportConfig?.formatters,
        );
        return navigator.clipboard.writeText(tsv);
      });
    },
    [withRows, getExportFields, exportConfig],
  );

  const downloadFile = useCallback(
    (format: ExportFormat, allPages?: boolean): Promise<ExportResult> => {
      switch (format) {
        case 'csv':
          return exportCsv(allPages);
        case 'excel':
          return exportExcel(allPages);
        case 'json':
          return exportJson(allPages);
      }
    },
    [exportCsv, exportExcel, exportJson],
  );

  return {
    exportCsv,
    exportExcel,
    exportJson,
    copyToClipboard,
    downloadFile,
    fetchAll,
  };
}
