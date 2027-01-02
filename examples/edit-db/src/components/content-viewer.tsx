import { detectContentKind, truncateForCell, formatBinaryPreview, type ContentKind } from '@/lib/content-detect';
import { reformatJsonText } from '@/lib/json-text';
import {
    HoverCard,
    HoverCardContent,
    HoverCardTrigger,
} from '@/components/ui/hover-card';
import { Braces, Code, FileText, Binary, Database, Expand } from 'lucide-react';
import { EmptyValue } from './empty-value';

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
    'php-serialized': 'PHP',
    binary: 'Binary',
    longtext: 'Text',
    text: 'Text',
};

interface ContentViewerProps {
    value: unknown;
    dbType?: string;
    onExpand?: () => void;
    /**
     * True when the column's value is deliberately NOT selected by the grid query
     * (large-value/LOB columns, fetched on demand). A missing value then means
     * "not fetched", which must not render as NULL — that would misreport real
     * content as absent. Expanding fetches the actual value.
     */
    deferred?: boolean;
    /** A null that is JSON `null`, not SQL NULL (useNullProbe). */
    jsonNull?: boolean;
}

function formatForPreview(value: string, kind: ContentKind): string {
    if (kind === 'json') {
        return reformatJsonText(value, 2) ?? value;
    }
    return value;
}

export function ContentViewer({ value, dbType, onExpand, deferred, jsonNull }: ContentViewerProps) {
    if (value === undefined && deferred) {
        // Unfetched large value: show a neutral "content lives here" affordance,
        // never a NULL badge (the row may well have content — it wasn't selected).
        return (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground">
                <FileText className="size-3.5" />
                <span className="text-xs italic">content</span>
                {onExpand && <ExpandContentButton onExpand={onExpand} />}
            </span>
        );
    }
    // A jsonb 'null' read as NULL, and an edit then wrote SQL NULL over it (H-34).
    if (value === null && jsonNull) {
        return <span className="font-mono text-xs" title="JSON null (the column is not SQL NULL)">null</span>;
    }
    if (value === null || value === undefined) return <EmptyValue kind="null" />;
    // Native JSON columns arrive already parsed (object/array) from the GraphQL
    // JSON scalar; serialize so detection + preview operate on JSON text rather
    // than "[object Object]".
    const str = typeof value === 'object' ? JSON.stringify(value) : String(value);
    if (str === '') return <EmptyValue kind="empty" />;

    const kind = detectContentKind(str, dbType);

    if (kind === 'text') {
        if (!onExpand) return <span>{str}</span>;
        // Short enough to be plain text, but the column can still cut it.
        return (
            <span className="inline-flex items-center gap-1.5 max-w-full">
                <span className="truncate min-w-0">{str}</span>
                <ExpandContentButton onExpand={onExpand} />
            </span>
        );
    }

    if (kind === 'binary') {
        return (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground">
                <Binary className="size-3.5" />
                <span className="text-xs font-mono">{formatBinaryPreview(str)}</span>
                {onExpand && <ExpandContentButton onExpand={onExpand} />}
            </span>
        );
    }

    const Icon = kindIcons[kind];
    const truncated = truncateForCell(str);
    const needsPreview = str.length > 80 || kind === 'json' || kind === 'xml' || kind === 'php-serialized';

    if (!needsPreview) {
        return (
            <span className="inline-flex items-center gap-1.5">
                <Icon className="size-3 text-muted-foreground shrink-0" />
                <span className="font-mono text-xs">{str}</span>
                {onExpand && <ExpandContentButton onExpand={onExpand} />}
            </span>
        );
    }

    // The expand affordance is a SIBLING of the hover-card trigger, not a child.
    // It used to be a <span role="button" tabIndex={0}> nested inside the <button>
    // that `HoverCardTrigger asChild` renders: interactive content inside a button
    // is invalid HTML, leaves the inner control unreliably exposed to assistive
    // tech, and needed a hand-rolled key handler that covered Enter but not Space
    // — which role="button" requires. A real sibling <button> gets both keys, and
    // correct semantics, from the platform.
    return (
        <span className="inline-flex items-center gap-1.5 max-w-full">
        <HoverCard openDelay={300} closeDelay={200} dismissOnPress={false}>
            <HoverCardTrigger asChild>
                <button
                    type="button"
                    className="inline-flex items-center gap-1.5 text-left hover:text-primary transition-colors min-w-0"
                >
                    <Icon className="size-3 text-muted-foreground shrink-0" />
                    <span className="font-mono text-xs truncate">{truncated}</span>
                </button>
            </HoverCardTrigger>
            <HoverCardContent
                side="bottom"
                align="start"
                // A portal, but its clicks still bubble to the grid row in React.
                onClick={(e) => e.stopPropagation()}
                className="w-[420px] max-h-[320px] p-0"
            >
                <div className="flex items-center gap-1.5 px-3 py-1.5 border-b border-border bg-muted/30">
                    <Icon className="size-3.5 text-muted-foreground" />
                    <span className="text-xs font-medium text-muted-foreground">{kindLabels[kind]}</span>
                    <span className="text-xs text-muted-foreground ml-auto">{str.length} chars</span>
                </div>
                <pre className="p-3 text-xs font-mono overflow-auto max-h-[280px] whitespace-pre-wrap break-all">
                    {formatForPreview(str, kind)}
                </pre>
            </HoverCardContent>
        </HoverCard>
        {onExpand && <ExpandContentButton onExpand={onExpand} />}
        </span>
    );
}

/**
 * The expander beside a cell's content. An action, not data: it is hidden on
 * paper (data-print="hide") with the grid's other controls (R2-10).
 */
function ExpandContentButton({ onExpand }: { onExpand: () => void }) {
    return (
        <button
            type="button"
            data-print="hide"
            className="shrink-0 opacity-40 hover:opacity-100 transition-opacity"
            onClick={(e) => { e.stopPropagation(); onExpand(); }}
            aria-label="Expand content"
        >
            <Expand className="size-3" />
        </button>
    );
}
