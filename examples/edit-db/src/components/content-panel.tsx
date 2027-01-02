import { useState, useCallback, useEffect, useMemo, useRef } from 'react';
import { useToast } from '../hooks/useToast';
import { ConfirmDialog } from './confirm-dialog';
import { StaleRowNotice } from './stale-row-notice';
import { isStaleRowError, type ReadRow } from '../lib/concurrency-token';
import { binaryDataUrl, detectContentKind, formatBinaryPreview, isJsonDbType, sniffBinaryContent, type ContentKind } from '@/lib/content-detect';
import { BinaryViewer } from './binary/BinaryViewer';
import { base64Source } from './binary/binary-source';
import { AddressImage } from './address-image';
import { imageHost } from '../lib/image-address';
import { useSaveFile } from '../hooks/useSaveFile';
import { contentDownloadName } from '../lib/content-download';
import { jsonTextProblem, reformatJsonText } from '../lib/json-text';
import { cn } from '@/lib/utils';
import { Button } from '@/components/ui/button';
import {
    Sheet,
    SheetContent,
    SheetHeader,
    SheetTitle,
    SheetDescription,
} from '@/components/ui/sheet';
import {
    Braces,
    Code,
    Database,
    FileText,
    Binary,
    Maximize2,
    Minimize2,
    Copy,
    Check,
    Download,
    Pencil,
    ChevronUp,
    ChevronDown,
    WrapText,
    Loader2,
} from 'lucide-react';

const kindIcons: Record<ContentKind, typeof Braces> = {
    json: Braces,
    xml: Code,
    'php-serialized': Database,
    binary: Binary,
    longtext: FileText,
    text: FileText,
};

const kindLabels: Record<ContentKind, string> = {
    json: 'JSON',
    xml: 'XML',
    'php-serialized': 'PHP Serialized',
    binary: 'Binary',
    longtext: 'Text',
    text: 'Text',
};

function formatContent(value: string, kind: ContentKind): string {
    if (kind === 'json') {
        // Token-preserving: a parse/stringify round-trip rounds integers past
        // 2^53 and rewrites `1.50` as `1.5`, and the editor is seeded from this.
        return reformatJsonText(value, 2) ?? value;
    }
    if (kind === 'xml') {
        return value.replace(/>\s*</g, '>\n<').trim();
    }
    return value;
}

export interface ContentPanelTarget {
    value: string;
    columnName: string;
    columnLabel: string;
    dbType: string;
    /** Stable identity of the shown row — its encoded PK route (or an index
     *  fallback for PK-less tables). Edit state resets when this changes, so a
     *  refetch that merely moves the row within the page keeps an open edit. */
    rowKey: string;
    isReadOnly: boolean;
    /** The value is SQL NULL, not an empty string or zero bytes. */
    isNull?: boolean;
    /** The column takes JSON only (native json/jsonb, or the JSON scalar). */
    jsonOnly?: boolean;
    /** The value is still being fetched: `value` holds nothing yet. */
    loading?: boolean;
    /** Which row this is, as a person reads it ("invoice.pdf", "Order ID 7"). */
    rowLabel?: string;
    /** The row's stored file name, when its table keeps one; names the download. */
    fileName?: unknown;
    /** The row `value` was read with. */
    read?: ReadRow;
    /** The value is a picture's address: the panel shows the picture above it. */
    imageAddress?: string | null;
}

interface ContentPanelProps {
    target: ContentPanelTarget | null;
    onClose: () => void;
    onNavigate: (direction: 'prev' | 'next') => void;
    /** Saves the edited text. `read` is the target's row when the edit began. */
    onSave?: (value: string, read?: ReadRow) => void | Promise<void>;
    /** Reads the shown row again, for a save refused because the row changed. */
    onReload?: () => Promise<void>;
    canNavigatePrev: boolean;
    canNavigateNext: boolean;
}

export function ContentPanel({
    target,
    onClose,
    onNavigate,
    onSave,
    onReload,
    canNavigatePrev,
    canNavigateNext,
}: ContentPanelProps) {
    const { toast } = useToast();
    const [fullScreen, setFullScreen] = useState(false);
    const [editing, setEditing] = useState(false);
    const [editValue, setEditValue] = useState('');
    const [copied, setCopied] = useState(false);
    const [saving, setSaving] = useState(false);
    const [editedRead, setEditedRead] = useState<ReadRow | undefined>();
    const [isStale, setIsStale] = useState(false);
    const textareaRef = useRef<HTMLTextAreaElement>(null);
    // Why the edited text is not JSON, and which button found out.
    const [jsonProblem, setJsonProblem] = useState<{ reason: string; from: 'format' | 'save' } | null>(null);
    const fullScreenToggle = useRef<HTMLButtonElement>(null);
    // Leaving full screen by Escape or a click outside keeps the panel open, so
    // focus goes to the toggle that entered it, wherever it was in the viewer.
    // The control that opened the panel (a grid cell's Expand content). The panel
    // has no Radix trigger, and Radix's modal dialog returns focus only to its
    // trigger, so without this focus fell to the page when the panel closed.
    const openerRef = useRef<HTMLElement | null>(null);
    const exitFullScreen = useCallback(() => {
        setFullScreen(false);
        fullScreenToggle.current?.focus();
    }, []);

    const value = target?.value ?? '';
    const dbType = target?.dbType;
    // Memoized on the value: detection, formatting and sniffing each walk the
    // whole (possibly multi-MB) value, and every editor keystroke re-renders.
    const { kind, formatted, sniffed } = useMemo(() => {
        const k = detectContentKind(value, dbType);
        return {
            kind: k,
            formatted: formatContent(value, k),
            // Binary values sniff to what they actually ARE (magic bytes, never a
            // column name): an image renders inline, a PDF or unknown blob gets a
            // size card — either way the value is downloadable as a real file.
            sniffed: k === 'binary' && value ? sniffBinaryContent(value) : null,
        };
    }, [value, dbType]);
    const Icon = kindIcons[kind];
    const binarySource = useMemo(() => (sniffed ? base64Source(value) : null), [sniffed, value]);
    // Through the editor's save seam, so a desktop host's save dialog takes it.
    const saveFile = useSaveFile();
    const handleDownload = useCallback(() => {
        if (!target || !sniffed) return;
        const name = contentDownloadName({ fileName: target.fileName, rowLabel: target.rowLabel, columnName: target.columnName, extension: sniffed.extension });
        saveFile(name, value, sniffed.mime, 'base64')
            .catch((e: unknown) => toast(`Download failed: ${e instanceof Error ? e.message : String(e)}`, 'error'));
    }, [target, sniffed, value, saveFile, toast]);

    // Reset edit state when the target ROW (by PK identity, not grid position)
    // or column changes. Adjusted during render rather than in an effect so
    // the stale edit state never paints for the new cell.
    const [cellKey, setCellKey] = useState<[unknown, unknown]>([target?.rowKey, target?.columnName]);
    if (cellKey[0] !== target?.rowKey || cellKey[1] !== target?.columnName) {
        setCellKey([target?.rowKey, target?.columnName]);
        setEditing(false);
        setEditValue('');
        setJsonProblem(null);
        setCopied(false);
        setSaving(false);
        setIsStale(false);
        // A closed panel reopens at its normal size.
        if (!target) setFullScreen(false);
    }

    // An address names any server, so only a picture the reader asked for loads:
    // the one the panel was opened on, then each one its button loads. Moving to
    // another row asks for nothing. `awaiting` is the opened row while its value
    // is still on the way.
    const [pictures, setPictures] = useState<{ awaiting: string | null; asked: readonly string[] } | null>(null);
    if (!target) {
        if (pictures) setPictures(null);
    } else if (!pictures) {
        setPictures({ awaiting: target.rowKey, asked: [] });
    } else if (pictures.awaiting !== null && (pictures.awaiting !== target.rowKey || !target.loading)) {
        const opened = pictures.awaiting === target.rowKey ? target.imageAddress : null;
        setPictures({ awaiting: null, asked: opened ? [...pictures.asked, opened] : pictures.asked });
    }
    const imageAddress = target?.imageAddress;

    // Keyboard navigation
    useEffect(() => {
        if (!target) return;
        const handler = (e: KeyboardEvent) => {
            if (editing) return;
            if (e.key === 'ArrowUp' && canNavigatePrev) {
                e.preventDefault();
                onNavigate('prev');
            } else if (e.key === 'ArrowDown' && canNavigateNext) {
                e.preventDefault();
                onNavigate('next');
            }
        };
        window.addEventListener('keydown', handler);
        return () => window.removeEventListener('keydown', handler);
    }, [target, editing, canNavigatePrev, canNavigateNext, onNavigate]);

    // Tracks the pending "Copied" reset so it can be cancelled on unmount — an
    // uncleared timer fires after the panel closes and sets state on a gone
    // component. Also lets a second copy restart the window instead of inheriting
    // the first one's remaining time.
    const copiedTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
    useEffect(() => () => { if (copiedTimer.current) clearTimeout(copiedTimer.current); }, []);

    const handleCopy = useCallback(async () => {
        // writeText is async and REJECTS when the clipboard is unavailable or
        // permission is denied (insecure origin, unfocused document). Flipping the
        // label to "Copied" unconditionally told the user their data was on the
        // clipboard when it was not, and left the rejection unhandled.
        try {
            await navigator.clipboard.writeText(value);
        } catch (e) {
            toast(`Copy failed: ${e instanceof Error ? e.message : String(e)}`, 'error');
            return;
        }
        setCopied(true);
        if (copiedTimer.current) clearTimeout(copiedTimer.current);
        copiedTimer.current = setTimeout(() => setCopied(false), 1500);
    }, [value, toast]);

    const handleStartEdit = useCallback(() => {
        setEditValue(formatted);
        setEditedRead(target?.read);
        setIsStale(false);
        setJsonProblem(null);
        setEditing(true);
        requestAnimationFrame(() => textareaRef.current?.focus());
    }, [formatted, target?.read]);

    const handleCancelEdit = useCallback(() => {
        setEditing(false);
        setEditValue('');
    }, []);

    const jsonOnly = !!target?.jsonOnly || (!!dbType && isJsonDbType(dbType));

    const saveEdit = useCallback(async () => {
        // Compare against the formatted text the editor was seeded with, so an
        // untouched Save doesn't rewrite the row with reformatted content.
        if (editValue === formatted) {
            setEditing(false);
            return;
        }
        // No save handler right now (e.g. data is refetching) — keep the editor
        // open rather than silently discarding the edit.
        if (!onSave || saving) return;
        setSaving(true);
        setIsStale(false);
        try {
            await onSave(editValue, editedRead);
            setEditing(false);
        } catch (e) {
            setIsStale(isStaleRowError(e));
            // Save failed (error surfaced by the caller) — keep the editor open so
            // the user's edit isn't lost.
        } finally {
            setSaving(false);
        }
    }, [onSave, editValue, editedRead, formatted, saving]);

    const handleSaveEdit = useCallback(() => {
        // A value that was JSON and no longer parses is not stored unasked. Text
        // columns may hold it on purpose; emptying one is such a purpose.
        if (kind === 'json' && editValue !== formatted && (jsonOnly || editValue.trim() !== '')) {
            const reason = jsonTextProblem(editValue);
            if (reason !== null) {
                setJsonProblem({ reason, from: 'save' });
                return;
            }
        }
        void saveEdit();
    }, [kind, editValue, formatted, jsonOnly, saveEdit]);

    const handleFormat = useCallback(() => {
        if (kind === 'json') {
            const reformatted = reformatJsonText(editValue, 2);
            if (reformatted !== null) setEditValue(reformatted);
            const reason = reformatted === null ? jsonTextProblem(editValue) : null;
            setJsonProblem(reason === null ? null : { reason, from: 'format' });
        } else if (kind === 'xml') {
            setEditValue(editValue.replace(/>\s*</g, '>\n<').trim());
        }
    }, [editValue, kind]);

    const canFormat = kind === 'json' || kind === 'xml';
    // Only offer editing when a save handler is actually wired — otherwise the
    // Save button would silently discard the edit.
    // Never on binary, NULL or empty included: the editor is a textarea, and
    // its text saved into varbinary/bytea as UTF-16 bytes (H-36).
    const loading = !!target?.loading;
    const canEdit = !!onSave && !loading && !target?.isReadOnly && kind !== 'binary';
    const isNull = !!target?.isNull;

    const headerContent = (
        <div className="flex items-center gap-2 min-w-0">
            <Icon className="size-4 text-muted-foreground shrink-0" />
            <span className="truncate font-semibold text-sm">{target?.columnLabel}</span>
            <span className="text-xs text-muted-foreground shrink-0">
                {sniffed ? (sniffed.kind === 'image' ? sniffed.mime.replace('image/', '').toUpperCase() + ' image' : sniffed.kind === 'pdf' ? 'PDF document' : kindLabels[kind]) : kindLabels[kind]}
            </span>
            {!loading && (
                <span className="text-xs text-muted-foreground shrink-0">
                    {isNull ? 'NULL' : kind === 'binary' ? formatBinaryPreview(value) : `${value.length} chars`}
                </span>
            )}
            {target?.rowLabel && (
                // Which row: after Next row the header named only the column (H-41).
                <span data-testid="content-panel-row" className="truncate text-xs text-muted-foreground min-w-0">
                    · {target.rowLabel}
                </span>
            )}
        </div>
    );

    const toolbarContent = (
        <div className="flex items-center gap-1 px-4 pb-2">
            {!loading && (
                <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    className="h-7 text-xs px-2"
                    onClick={handleCopy}
                >
                    {copied ? <Check className="size-3" /> : <Copy className="size-3" />}
                    {copied ? 'Copied' : 'Copy'}
                </Button>
            )}
            {sniffed && (
                <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    className="h-7 text-xs px-2"
                    onClick={handleDownload}
                >
                    <Download className="size-3" />
                    Download
                </Button>
            )}
            {canEdit && !editing && (
                <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    className="h-7 text-xs px-2"
                    onClick={handleStartEdit}
                >
                    <Pencil className="size-3" />
                    Edit
                </Button>
            )}
            {editing && canFormat && (
                <Button
                    type="button"
                    variant="ghost"
                    size="sm"
                    className="h-7 text-xs px-2"
                    onClick={handleFormat}
                >
                    <WrapText className="size-3" />
                    Format
                </Button>
            )}
            <div className="flex items-center gap-1 ml-auto">
                <Button
                    type="button"
                    variant="ghost"
                    size="icon-sm"
                    onClick={() => onNavigate('prev')}
                    disabled={!canNavigatePrev}
                    aria-label="Previous row"
                    title="Previous row"
                >
                    <ChevronUp className="size-4" />
                </Button>
                <Button
                    type="button"
                    variant="ghost"
                    size="icon-sm"
                    onClick={() => onNavigate('next')}
                    disabled={!canNavigateNext}
                    aria-label="Next row"
                    title="Next row"
                >
                    <ChevronDown className="size-4" />
                </Button>
                <Button
                    ref={fullScreenToggle}
                    type="button"
                    variant="ghost"
                    size="icon-sm"
                    onClick={() => setFullScreen((f) => !f)}
                    aria-label={fullScreen ? 'Exit full screen' : 'Full screen'}
                    title={fullScreen ? 'Exit full screen' : 'Full screen'}
                >
                    {fullScreen ? <Minimize2 className="size-4" /> : <Maximize2 className="size-4" />}
                </Button>
            </div>
        </div>
    );

    const bodyContent = (
        <div className="flex-1 min-h-0 overflow-auto px-4 pb-4">
            {loading ? (
                <p role="status" className="flex items-center gap-2 text-sm text-muted-foreground">
                    <Loader2 className="size-4 animate-spin" />
                    Loading content…
                </p>
            ) : editing ? (
                <div className="flex flex-col gap-2 h-full">
                    <textarea
                        ref={textareaRef}
                        aria-label={`Edit ${target?.columnName ?? 'content'}`}
                        value={editValue}
                        onChange={(e) => { setEditValue(e.target.value); setJsonProblem(null); }}
                        className={cn(
                            'flex-1 w-full rounded-md border border-input bg-background px-3 py-2',
                            'text-xs font-mono leading-relaxed',
                            'ring-offset-background focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2',
                            'resize-none min-h-[200px]',
                        )}
                    />
                    {jsonProblem && (
                        <div className="flex items-center gap-2">
                            <p role="alert" className="text-xs text-destructive">
                                {jsonProblem.from === 'format'
                                    ? `Can't format: not valid JSON. ${jsonProblem.reason}.`
                                    : jsonOnly
                                        ? `Not saved: not valid JSON. ${jsonProblem.reason}. This column holds JSON only.`
                                        : `Not valid JSON: ${jsonProblem.reason}. Fix it, or save it as it is.`}
                            </p>
                            {jsonProblem.from === 'save' && !jsonOnly && (
                                <Button type="button" variant="outline" size="sm" className="ml-auto shrink-0" onClick={saveEdit} disabled={saving}>
                                    Save as is
                                </Button>
                            )}
                        </div>
                    )}
                    {isStale && onReload && (
                        <StaleRowNotice onLoad={async () => { await onReload(); handleCancelEdit(); }} />
                    )}
                    <div className="flex items-center gap-2 justify-end">
                        <Button type="button" variant="ghost" size="sm" onClick={handleCancelEdit} disabled={saving}>
                            Cancel
                        </Button>
                        <Button type="button" size="sm" onClick={handleSaveEdit} disabled={saving}>
                            {saving ? 'Saving…' : 'Save'}
                        </Button>
                    </div>
                </div>
            ) : sniffed ? (
                // The one binary viewer (spec G3): image by magic bytes with the broken-image
                // diagnosis, PDF through pdf.js, Hex view on every value, Download.
                <BinaryViewer
                    source={binarySource!}
                    label={target?.columnLabel ?? 'Image content'}
                    imageUrl={sniffed.kind === 'image' ? binaryDataUrl(value, sniffed.mime) : null}
                    columnType={dbType ?? null}
                    onDownload={handleDownload}
                    showDownload={false}
                />
            ) : isNull || (kind === 'binary' && value === '') ? (
                <p data-testid="content-panel-empty" className="text-xs italic text-muted-foreground">
                    {isNull ? 'NULL' : 'Empty (0 bytes)'}
                </p>
            ) : (
                <div className="flex flex-col gap-3">
                    {imageAddress && (pictures?.asked.includes(imageAddress) ? <AddressImage address={imageAddress} /> : (
                        <Button
                            type="button"
                            variant="outline"
                            size="sm"
                            className="self-start"
                            onClick={() => setPictures({ awaiting: null, asked: [...(pictures?.asked ?? []), imageAddress] })}
                        >
                            Show picture from {imageHost(imageAddress)}
                        </Button>
                    ))}
                    <pre className="text-xs font-mono leading-relaxed whitespace-pre-wrap break-all">
                        {formatted}
                    </pre>
                </div>
            )}
        </div>
    );

    const isOpen = !!target;
    // Closing the panel (Escape, overlay click, the X) over an unsaved edit
    // asks first, as the record dialog does; it dropped the edit silently
    // (UI-003's sibling).
    const [confirmDiscard, setConfirmDiscard] = useState(false);
    const requestClose = () => {
        if (editing && editValue !== formatted) setConfirmDiscard(true);
        else onClose();
    };

    return (
        <>
            {/* One dialog for both sizes. Full screen used to swap this sheet for a second
                dialog: each swap closed one focus scope and opened another, so Escape out
                of full screen returned focus to a toggle that had unmounted with the first
                and it fell to the page behind (A-07). Now the toggle stays mounted, Escape
                in full screen only shrinks the panel and puts focus back on it, and the
                next Escape closes the panel, returning focus to its opener (openerRef). */}
            <Sheet open={isOpen} onOpenChange={(open) => { if (!open) requestClose(); }}>
                <SheetContent
                    side="right"
                    data-full-screen={fullScreen ? 'true' : undefined}
                    className={fullScreen
                        ? 'inset-0 m-auto h-[90vh] w-[90vw] max-w-[90vw] rounded-lg border'
                        : 'w-[480px] max-w-[90vw]'}
                    onOpenAutoFocus={() => {
                        // Runs as the panel takes focus, before it moves: the opener still has it.
                        const active = document.activeElement;
                        openerRef.current = active instanceof HTMLElement && active !== document.body ? active : null;
                    }}
                    onCloseAutoFocus={(e) => {
                        const opener = openerRef.current;
                        openerRef.current = null;
                        if (opener?.isConnected) {
                            e.preventDefault();
                            opener.focus();
                        }
                    }}
                    onEscapeKeyDown={(e) => {
                        if (!fullScreen) return;
                        e.preventDefault();
                        exitFullScreen();
                    }}
                    onPointerDownOutside={(e) => {
                        if (!fullScreen) return;
                        e.preventDefault();
                        exitFullScreen();
                    }}
                >
                    <SheetHeader>
                        <SheetTitle>{headerContent}</SheetTitle>
                        <SheetDescription className="sr-only">
                            {fullScreen ? 'Content viewer full screen' : 'Content viewer panel'}
                        </SheetDescription>
                    </SheetHeader>
                    {toolbarContent}
                    {bodyContent}
                </SheetContent>
            </Sheet>
            <ConfirmDialog
                open={confirmDiscard}
                onOpenChange={setConfirmDiscard}
                title="Discard unsaved changes?"
                description={<p>Your edit to {target?.columnLabel ?? 'this value'} is not saved. Closing discards it.</p>}
                confirmLabel="Discard"
                cancelLabel="Keep editing"
                variant="destructive"
                onConfirm={() => { setConfirmDiscard(false); onClose(); }}
            />
        </>
    );
}
