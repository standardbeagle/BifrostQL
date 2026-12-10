/**
 * The SQL console's binary cell viewer (spec G3): the same edit-db BinaryViewer the grid's
 * content panel uses, over a byte[] cell the bridge sent as base64. Decoded client-side; no
 * new read path.
 */
import { useEffect, useId, useMemo, useRef, useState } from "react";
import { BinaryViewer, base64ToBytes, bytesSource, detectFormat } from "@standardbeagle/edit-db";
import "./lib/pdf-worker";
import { saveBlobFile } from "./lib/save-file";
import type { BinaryCell } from "./BinaryCellDialog.helpers";

export function BinaryCellDialog({ cell, onClose }: { cell: BinaryCell; onClose: () => void }) {
  const titleId = useId();
  const closeRef = useRef<HTMLButtonElement>(null);
  const returnFocus = useRef<Element | null>(null);
  const bytes = useMemo(() => base64ToBytes(cell.base64), [cell.base64]);
  // Decoded once: the viewer reads its ranges from these bytes, not from a second decode.
  const source = useMemo(() => bytesSource(bytes), [bytes]);
  const format = useMemo(() => detectFormat(bytes.subarray(0, 64)), [bytes]);
  const objectUrl = useMemo(() => URL.createObjectURL(new Blob([bytes as BlobPart], { type: format.mime })), [bytes, format.mime]);
  useEffect(() => () => URL.revokeObjectURL(objectUrl), [objectUrl]);

  useEffect(() => {
    returnFocus.current = document.activeElement;
    closeRef.current?.focus();
    return () => (returnFocus.current as HTMLElement | null)?.focus?.();
  }, []);

  // The desktop window's save dialog, else a browser download (lib/save-file).
  const [saveStatus, setSaveStatus] = useState<string | null>(null);
  const download = () => {
    const filename = `${cell.column || "value"}-row${cell.row + 1}${format.format === "unknown" ? ".bin" : `.${format.format === "jpeg" ? "jpg" : format.format}`}`;
    setSaveStatus(null);
    saveBlobFile(filename, new Blob([bytes as BlobPart], { type: format.mime }))
      .then((path) => setSaveStatus(path ? `Saved ${path}` : null))
      .catch((reason: unknown) => setSaveStatus(`Download failed: ${reason instanceof Error ? reason.message : String(reason)}`));
  };

  const label = `${cell.column || "value"} of row ${cell.row + 1}`;
  return (
    <div style={styles.backdrop} onMouseDown={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        style={styles.dialog}
        onKeyDown={(e) => {
          if (e.key === "Escape") {
            e.stopPropagation();
            onClose();
          }
        }}
      >
        <div style={styles.head}>
          <h2 id={titleId} style={styles.title}>{label} <span style={styles.type}>({cell.type})</span></h2>
          <button ref={closeRef} type="button" className="bifrost-btn" onClick={onClose}>Close</button>
        </div>
        <BinaryViewer source={source} label={label} imageUrl={objectUrl} columnType={cell.type} onDownload={download} />
        <p role="status" style={styles.status}>{saveStatus}</p>
      </div>
    </div>
  );
}

const styles: Record<string, React.CSSProperties> = {
  backdrop: {
    position: "fixed",
    inset: 0,
    zIndex: 60,
    display: "flex",
    alignItems: "flex-start",
    justifyContent: "center",
    paddingTop: "6vh",
    background: "color-mix(in srgb, var(--ui-foreground) 30%, transparent)",
  },
  dialog: {
    width: "min(960px, 94vw)",
    maxHeight: "86vh",
    overflow: "auto",
    padding: "12px 16px",
    borderRadius: 8,
    border: "1px solid var(--ui-border)",
    background: "var(--ui-card)",
    color: "var(--ui-card-foreground)",
  },
  head: { display: "flex", alignItems: "center", justifyContent: "space-between", gap: 8, marginBottom: 8 },
  title: { margin: 0, fontSize: 16 },
  type: { fontWeight: "normal", color: "var(--ui-muted-foreground)", fontSize: 13 },
  status: { margin: "6px 0 0", fontSize: 13 },
};
