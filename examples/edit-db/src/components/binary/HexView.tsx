import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react';
import { Button } from '@/components/ui/button';
import { TableWindowSpacer } from '@/components/ui/table';
import { useRowWindow } from '@/hooks/useRowWindow';
import { detectFormat } from '../../lib/binary-diagnose';
import type { BinarySource } from './binary-source';

/** One request's worth of bytes. */
export const HEX_PAGE = 64 * 1024;
export const BYTES_PER_ROW = 16;
/** One dump row's height in CSS pixels (text-xs, leading-5); every row is exactly this tall. */
export const HEX_ROW_PX = 20;

export interface HexRow {
    offset: number;
    /** "00000000" */
    offsetText: string;
    /** Sixteen two-digit hex cells (fewer on the last row). */
    hex: string[];
    /** The printable ASCII rendering; '.' for anything else. */
    ascii: string;
}

const hex2 = (b: number) => b.toString(16).padStart(2, '0');

/** Lays out row `index` of `bytes` (its 16 bytes from `index * 16`) as offset | hex | ASCII. Pure. */
export function hexRow(bytes: Uint8Array, index: number, base = 0): HexRow {
    const start = index * BYTES_PER_ROW;
    const slice = bytes.subarray(start, start + BYTES_PER_ROW);
    return {
        offset: base + start,
        offsetText: (base + start).toString(16).padStart(8, '0'),
        hex: Array.from(slice, hex2),
        ascii: Array.from(slice, (b) => (b >= 0x20 && b < 0x7f ? String.fromCharCode(b) : '.')).join(''),
    };
}

/** Lays bytes out as offset | 16 hex bytes | ASCII rows, starting at `base`. Pure. */
export function hexRows(bytes: Uint8Array, base = 0): HexRow[] {
    return Array.from({ length: Math.ceil(bytes.length / BYTES_PER_ROW) }, (_, i) => hexRow(bytes, i, base));
}

/**
 * Parses a search: hex digits ("ff d8", "FFD8", "0xff 0xd8") when the text is only that, else the
 * text's UTF-8 bytes. Null for an empty search.
 */
export function parseNeedle(text: string, mode: 'hex' | 'text'): Uint8Array | null {
    if (text.length === 0) return null;
    if (mode === 'text') return new TextEncoder().encode(text);
    const digits = text.replace(/0x/gi, '').replace(/[\s,]/g, '');
    if (digits.length === 0 || digits.length % 2 !== 0 || /[^0-9a-f]/i.test(digits)) return null;
    const out = new Uint8Array(digits.length / 2);
    for (let i = 0; i < out.length; i++) out[i] = parseInt(digits.slice(i * 2, i * 2 + 2), 16);
    return out;
}

/** Every offset at which `needle` occurs in `hay`. */
export function findAll(hay: Uint8Array, needle: Uint8Array, cap = 1000): number[] {
    const hits: number[] = [];
    outer: for (let i = 0; i + needle.length <= hay.length; i++) {
        for (let j = 0; j < needle.length; j++) if (hay[i + j] !== needle[j]) continue outer;
        hits.push(i);
        if (hits.length >= cap) break;
    }
    return hits;
}

export function formatBytes(n: number): string {
    if (n < 1024) return `${n} bytes`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
    return `${(n / (1024 * 1024)).toFixed(1)} MB`;
}

export interface HexViewProps {
    source: BinarySource;
    /** The accessible name for the dump ("photo of order 17"). */
    label: string;
}

/**
 * A hex dump that reads 64 KiB per request ("Load next 64 KiB"), with a header summary (format
 * by magic bytes, total length) and a find over the loaded pages, by hex or by text.
 *
 * Only the rows in view (plus an overscan) are formatted and in the DOM, whatever has been
 * loaded: the data grid's row window (`useRowWindow`), with every row HEX_ROW_PX tall and
 * spacers for the rows above and below. The table's aria-rowcount and each row's
 * aria-rowindex give screen readers the whole dump's size; the scroll region keeps its focus
 * and native keyboard scrolling.
 */
export function HexView({ source, label }: HexViewProps) {
    const [loaded, setLoaded] = useState<Uint8Array>(new Uint8Array(0));
    const [total, setTotal] = useState<number | null>(null);
    const [loading, setLoading] = useState(true);
    const [error, setError] = useState<string | null>(null);
    const [query, setQuery] = useState('');
    const [mode, setMode] = useState<'hex' | 'text'>('hex');
    const [hitIndex, setHitIndex] = useState(0);
    const controller = useRef<AbortController | null>(null);
    const viewport = useRef<HTMLDivElement>(null);
    const bodyStart = useRef<HTMLTableSectionElement>(null);
    const findId = useId();
    // A new value starts over: reset during render; the effect below reads its first page.
    const [shownSource, setShownSource] = useState(source);
    if (shownSource !== source) {
        setShownSource(source);
        setLoaded(new Uint8Array(0));
        setTotal(null);
        setError(null);
        setLoading(true);
    }

    /** Reads a page; state changes only once the read answers (the caller marks loading). */
    const readPage = useCallback((from: number, reset: boolean) => {
        controller.current?.abort();
        const mine = new AbortController();
        controller.current = mine;
        source.read(from, HEX_PAGE, mine.signal).then(
            (chunk) => {
                if (mine.signal.aborted) return;
                setTotal(chunk.total);
                setLoaded((prev) => {
                    const base = reset ? new Uint8Array(0) : prev;
                    const next = new Uint8Array(base.length + chunk.bytes.length);
                    next.set(base);
                    next.set(chunk.bytes, base.length);
                    return next;
                });
                setLoading(false);
            },
            (e: unknown) => {
                if (mine.signal.aborted) return;
                setError(e instanceof Error ? e.message : String(e));
                setLoading(false);
            },
        );
    }, [source]);

    const loadMore = useCallback((from: number) => {
        setLoading(true);
        setError(null);
        readPage(from, false);
    }, [readPage]);

    useEffect(() => {
        if (viewport.current) viewport.current.scrollTop = 0;
        readPage(0, true);
        return () => controller.current?.abort();
    }, [readPage]);

    const rowCount = Math.ceil(loaded.length / BYTES_PER_ROW);
    const { window: { start: first, end }, revealRow } = useRowWindow(bodyStart, rowCount, HEX_ROW_PX);
    const needle = useMemo(() => parseNeedle(query, mode), [query, mode]);
    const hits = useMemo(() => (needle ? findAll(loaded, needle) : []), [loaded, needle]);
    const activeHit = hits.length > 0 ? hits[Math.min(hitIndex, hits.length - 1)] : null;
    const format = loaded.length > 0 ? detectFormat(loaded.subarray(0, 64)) : null;
    const more = total === null ? loaded.length > 0 && loaded.length % HEX_PAGE === 0 : loaded.length < total;

    // A match's row is rendered and scrolled to the middle of the dump.
    useEffect(() => {
        if (activeHit !== null) revealRow(Math.floor(activeHit / BYTES_PER_ROW));
    }, [activeHit, revealRow]);

    const inHit = (offset: number) => activeHit !== null && needle !== null && offset >= activeHit && offset < activeHit + needle.length;

    return (
        <div className="flex flex-col gap-2 text-sm" data-testid="hex-view">
            <p className="text-muted-foreground" role="status">
                {format ? `${format.label}` : loading ? 'Loading…' : 'Empty value'}
                {total !== null && ` · ${formatBytes(total)}`}
                {loaded.length > 0 && total !== null && loaded.length < total && ` · ${formatBytes(loaded.length)} loaded`}
            </p>
            <div className="flex flex-wrap items-end gap-2">
                <label className="flex flex-col text-xs" htmlFor={`${findId}-q`}>
                    Find in loaded bytes
                    <input
                        id={`${findId}-q`}
                        className="rounded-md border border-input bg-background px-2 py-1 font-mono text-xs"
                        value={query}
                        onChange={(e) => { setQuery(e.target.value); setHitIndex(0); }}
                        placeholder={mode === 'hex' ? 'ff d8 ff' : 'IEND'}
                    />
                </label>
                <label className="flex flex-col text-xs" htmlFor={`${findId}-m`}>
                    As
                    <select id={`${findId}-m`} className="rounded-md border border-input bg-background px-2 py-1 text-xs"
                        value={mode} onChange={(e) => { setMode(e.target.value as 'hex' | 'text'); setHitIndex(0); }}>
                        <option value="hex">Hex bytes</option>
                        <option value="text">Text</option>
                    </select>
                </label>
                <Button type="button" variant="outline" size="sm" disabled={hits.length < 2}
                    onClick={() => setHitIndex((i) => (i + 1) % hits.length)}>Next match</Button>
                <span className="text-xs text-muted-foreground" aria-live="polite">
                    {query === '' ? '' : needle === null ? 'Not a hex byte sequence.'
                        : hits.length === 0 ? 'No match in the loaded bytes.'
                            : `Match ${Math.min(hitIndex, hits.length - 1) + 1} of ${hits.length}${hits.length >= 1000 ? '+' : ''} at offset 0x${activeHit!.toString(16)}`}
                </span>
            </div>
            {error && <p role="alert" className="text-destructive">{error}</p>}
            <div ref={viewport} className="max-h-[50vh] overflow-auto rounded-md border border-input" tabIndex={0} role="region"
                aria-label={`Hex dump of ${label}`}>
                <table className="w-full border-collapse font-mono text-xs leading-5" aria-rowcount={rowCount + 1}>
                    <thead className="sticky top-0 bg-background">
                        <tr aria-rowindex={1} style={{ height: HEX_ROW_PX }}>
                            <th scope="col" className="px-2 text-left font-normal text-muted-foreground">Offset</th>
                            <th scope="col" className="px-2 text-left font-normal text-muted-foreground">Bytes</th>
                            <th scope="col" className="px-2 text-left font-normal text-muted-foreground">ASCII</th>
                        </tr>
                    </thead>
                    <TableWindowSpacer ref={bodyStart} rows={first} colSpan={3} rowHeight={HEX_ROW_PX} />
                    <tbody>
                        {Array.from({ length: end - first }, (_, i) => hexRow(loaded, first + i)).map((row) => (
                            <tr key={row.offset} aria-rowindex={row.offset / BYTES_PER_ROW + 2} style={{ height: HEX_ROW_PX }}>
                                <td className="px-2 text-muted-foreground">{row.offsetText}</td>
                                <td className="whitespace-pre px-2">
                                    {row.hex.map((h, i) => (
                                        <span key={i} className={inHit(row.offset + i) ? 'bg-accent text-accent-foreground' : undefined}>
                                            {h}{i === 7 ? '  ' : ' '}
                                        </span>
                                    ))}
                                </td>
                                <td className="whitespace-pre px-2">{row.ascii}</td>
                            </tr>
                        ))}
                    </tbody>
                    {end < rowCount && <TableWindowSpacer rows={rowCount - end} colSpan={3} rowHeight={HEX_ROW_PX} />}
                </table>
            </div>
            {more && (
                <Button type="button" variant="outline" size="sm" className="self-start" disabled={loading}
                    onClick={() => loadMore(loaded.length)}>
                    {loading ? 'Loading…' : 'Load next 64 KiB'}
                </Button>
            )}
        </div>
    );
}
