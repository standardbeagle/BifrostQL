import { useId, useMemo, useRef, useState } from 'react';
import { useSchema } from './hooks/useSchema';
import { useColumnNav } from './hooks/useColumnNav';
import { useEditorConfig } from './hooks/useEditorConfig';
import { QUICK_SEARCH_INPUT_ATTR } from './hooks/useFilterChipSources';
import { NARROW_QUERY, useMediaQuery } from './hooks/useMediaQuery';
import { pickDefaultSearchColumn, quickSearchRefusal, quickSearchUrl } from './lib/search-column';
import { useNavigate, useNavigation, useParams, useSearchParams } from './hooks/usePath';
import { Table, Column } from './types/schema';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import {
    Select,
    SelectContent,
    SelectItem,
    SelectTrigger,
    SelectValue,
} from '@/components/ui/select';
import { ChevronLeft, Filter, Plus, Search, X, Loader2, Home } from 'lucide-react';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { humanizeTableName } from '@bifrostql/react';
import { isNumericScalar, isStringScalar } from './lib/scalar-types';
import { tableWriteAccess } from './lib/table-access';

interface HeaderRouteParams {
    table?: string;
    [key: string]: string | undefined;
}

/**
 * A quick-search hint or refusal: a bubble under the search box, laid over
 * the content below rather than in the header's flow.
 */
const QUICK_SEARCH_MESSAGE_CLASS =
    'absolute left-0 right-0 top-full z-30 mt-1 rounded-md border border-border bg-popover px-2 py-1 text-xs shadow-sm';

interface ColumnOption {
    key: string;
    value: string;
    label: string;
}

export function Header() {
    const tableData = useParams<HeaderRouteParams>();
    const { loading, error, data: schema } = useSchema();
    const { columns, focusedIndex, focusColumn, closeColumn } = useColumnNav();
    const [searchVal, setSearchVal] = useState("");
    const navigate = useNavigate();
    const { search } = useSearchParams();
    const hasFilter = !!search.get('filter');
    const { back, hasBack } = useNavigation();
    const tableName = tableData?.table;
    const hasOpenColumns = columns.length > 0;
    const tableSchema = useMemo(() => schema?.find((t: Table) => t.graphQlName === tableName || t.name === tableName), [schema, tableName]);
    const access = useMemo(() => (tableSchema ? tableWriteAccess(tableSchema) : null), [tableSchema]);
    const addReasonId = useId();
    // Quick search only supports the text/number operators built below, so limit
    // the column picker to String and the numeric scalars. DateTime and Boolean
    // still filter via the per-column grid header filters; offering them here would
    // silently no-op.
    const options: ColumnOption[] | undefined = useMemo(
        () => tableSchema?.columns
            ?.filter((c: Column) => isStringScalar(c.paramType) || isNumericScalar(c.paramType))
            .map((c: Column) => ({ key: c.name, value: `${c.name},${c.paramType}`, label: c.label })),
        [tableSchema]
    );
    // The host can name the column a table's quick-search starts on (a business
    // key people navigate by); otherwise the first searchable column, as before.
    const { defaultSearchColumns } = useEditorConfig();
    const configuredSearchColumn = tableName ? defaultSearchColumns?.[tableName] : undefined;
    const labelColumn = tableSchema?.labelColumn;
    const [column, setColumn] = useState(() => pickDefaultSearchColumn(options, configuredSearchColumn, labelColumn));
    // Why the last search did not run (UI-012): input the column cannot take was
    // ignored and the previous filter stayed on screen without a word.
    const [searchError, setSearchError] = useState<string | null>(null);
    // What Filter needs when the box is empty (R2-23: the button was disabled
    // then, with no word on why).
    const [searchHint, setSearchHint] = useState<string | null>(null);
    const searchInputRef = useRef<HTMLInputElement>(null);
    // Reset the search box when the searchable columns change (table switch),
    // adjusted while rendering so the old table's column never paints.
    const [searchScope, setSearchScope] = useState({ options, configuredSearchColumn });
    if (searchScope.options !== options || searchScope.configuredSearchColumn !== configuredSearchColumn) {
        setSearchScope({ options, configuredSearchColumn });
        setSearchVal("");
        setSearchError(null);
        setSearchHint(null);
        setColumn(pickDefaultSearchColumn(options, configuredSearchColumn, labelColumn));
    }
    const columnLabel = options?.find((o) => o.value === column)?.label ?? 'this column';
    // On a narrow window the box is ~120 px: "Search Full Name, then Enter" was
    // cut to "Search Fu" (R2-24). The placeholder is "Search": the column picker
    // beside it shows the column, the box's name keeps it, and the Filter button
    // and its hint carry the Enter.
    const narrow = useMediaQuery(NARROW_QUERY);
    // The quick search can be removed outside this box (its filter chip, "Clear
    // all", history): empty the box then, so it never shows a term that no longer
    // filters anything.
    const [hadFilter, setHadFilter] = useState(hasFilter);
    if (hadFilter !== hasFilter) {
        setHadFilter(hasFilter);
        if (!hasFilter) setSearchVal("");
    }
    const filter = () => {
        // An empty box clears the search; with no search to clear, it says what to type.
        if (!searchVal) {
            if (hasFilter) clearFilter();
            else {
                setSearchHint(`Type a value to search ${columnLabel}, then press Enter or Filter.`);
                searchInputRef.current?.focus();
            }
            return;
        }
        setSearchHint(null);
        const [columnName, type] = column.split(",");
        // Every way a term can fail to search says so (quickSearchRefusal); none
        // returns in silence with the last search still on screen (R2-09).
        const url = type ? quickSearchUrl(search, columnName, type, searchVal) : null;
        if (!url) {
            setSearchError(quickSearchRefusal(type ? columnLabel : null, type ?? '', searchVal, hasFilter));
            return;
        }
        setSearchError(null);
        navigate(url);
    };
    // Clear only the header filter param, preserving the current table/route and
    // any column filters (cf). The adjacent "Clear" button below goes home instead.
    const clearFilter = () => {
        setSearchVal("");
        setSearchError(null);
        const params = new URLSearchParams(search.toString());
        params.delete('filter');
        const qs = params.toString();
        navigate(qs ? `?${qs}` : '?');
    };
    if (loading) return (
        <div className="flex items-center gap-2 p-2.5">
            <Loader2 className="size-4 animate-spin text-muted-foreground" />
            <span className="text-sm text-muted-foreground">Loading...</span>
        </div>
    );
    if (error) return (
        <Alert variant="destructive" className="m-2">
            <AlertDescription>Error: {error.message}</AlertDescription>
        </Alert>
    );
    // The start page has no table: main-frame's "Select a Table" is its heading, so
    // the bar has nothing to show until there is history to go back to (it used to
    // read "(Select)" beside a disabled back chevron).
    if (!tableName && !hasOpenColumns && !hasBack) return null;
    // Below sm the search group and its messages come after Home/Add (order-1),
    // so the name and Home/Add share the first line and the search takes the
    // second, instead of three lines (R2-24).
    // A named section, not <header>: outside <main> a <header> is a banner
    // landmark, and the host page brings its own (axe landmark-no-duplicate-banner
    // on every grid screen of the desktop UI).
    return (
        <section aria-label="Table tools" className="flex flex-wrap items-center gap-x-3 gap-y-1.5 px-3 py-1.5 min-h-[2.5rem]">
            {/* Grows but never shrinks below its content: on a narrow window or
                at 200% zoom the search group wraps to its own line instead of
                squeezing the table name to "Cust". UI-059. */}
            <div className="flex items-center gap-1.5 overflow-x-auto min-w-0 max-w-full flex-[1_0_auto]">
                <Button
                    variant="ghost"
                    size="icon-sm"
                    onClick={() => hasBack && back()}
                    disabled={!hasBack}
                    aria-label="Go back"
                    title="Go back"
                    data-print="hide"
                    className="shrink-0"
                >
                    <ChevronLeft className="size-4" />
                </Button>
                {hasOpenColumns ? (
                    <div className="flex items-center gap-1 overflow-x-auto">
                        <button
                            type="button"
                            onClick={() => focusColumn(0)}
                            className={`flex items-center gap-1 px-2 py-0.5 rounded text-xs font-medium whitespace-nowrap transition-colors ${
                                focusedIndex === 0
                                    ? 'bg-primary-fill text-primary-foreground'
                                    : 'bg-muted/50 text-muted-foreground hover:bg-muted'
                            }`}
                        >
                            {tableSchema?.label ?? humanizeTableName(tableData?.table ?? '')}
                        </button>
                        {columns.map((col, i) => {
                            const colTable = schema?.find((t: Table) => t.graphQlName === col.panel.tableName);
                            const colLabel = colTable?.label ?? humanizeTableName(col.panel.tableName);
                            return (
                                <span
                                    key={`${col.panel.tableName}-${col.panel.filterId ?? i}`}
                                    className={`inline-flex items-center gap-1 pl-2 pr-1 py-0.5 rounded text-xs font-medium whitespace-nowrap transition-colors ${
                                        focusedIndex === i + 1
                                            ? 'bg-primary-fill text-primary-foreground'
                                            : 'bg-muted/50 text-muted-foreground hover:bg-muted'
                                    }`}
                                >
                                    <button
                                        type="button"
                                        onClick={() => focusColumn(i + 1)}
                                        className="whitespace-nowrap"
                                    >
                                        {colLabel}
                                    </button>
                                    <button
                                        type="button"
                                        onClick={(e) => { e.stopPropagation(); closeColumn(i + 1); }}
                                        className="inline-flex items-center justify-center size-6 -my-1 rounded-sm hover:bg-background/50"
                                        aria-label={`Close ${colLabel}`}
                                    >
                                        <X className="size-3" />
                                    </button>
                                </span>
                            );
                        })}
                    </div>
                ) : tableName ? (
                    <h2 className="text-sm font-semibold whitespace-nowrap">
                        {/* An unknown table is not dressed up as a humanized name (UI-022). */}
                        {tableSchema?.label ?? 'Table not found'}
                    </h2>
                ) : null}
            </div>
            {/* min-w-min: never narrower than its controls. With a fixed minimum the
                box shrank below the column select + input minimums, Filter and (with a
                quick search active) Clear, and overflow-hidden cut Clear off under Home
                or past the window's edge; now the group wraps to its own line. */}
            {/* The search group and its messages share one box: a message floats
                under the search, over the grid's top edge, instead of taking a
                line of the header. As a full-width line it wrapped Home/Add onto
                a third row and pushed the grid down ~60 px for one sentence (H-31). */}
            {options && options.length > 0 && (
                <div data-print="hide" data-testid="quick-search" className="relative flex-[2_2_16rem] min-w-min max-w-full max-sm:order-1">
                <div className="flex items-center border border-border rounded-md overflow-hidden w-full">
                    <Select value={column} onValueChange={setColumn}>
                        <SelectTrigger size="sm" aria-label="Search column" className="w-auto min-w-[6rem] max-w-[45%] shrink border-0 rounded-none border-r border-border h-8 text-xs">
                            <SelectValue />
                        </SelectTrigger>
                        <SelectContent>
                            {options.map((c: ColumnOption) => (
                                <SelectItem key={c.key} value={c.value}>{c.label}</SelectItem>
                            ))}
                        </SelectContent>
                    </Select>
                    <div className="relative flex-1 min-w-[7rem]">
                        <Search className="absolute left-3 top-1/2 -translate-y-1/2 size-3.5 text-muted-foreground pointer-events-none" />
                        <Input
                            type="search"
                            {...{ [QUICK_SEARCH_INPUT_ATTR]: '' }}
                            value={searchVal}
                            ref={searchInputRef}
                            onChange={(event) => { setSearchVal(event.target.value); setSearchError(null); setSearchHint(null); }}
                            onKeyDown={(e) => e.key === 'Enter' && filter()}
                            className="h-8 border-0 rounded-none focus-visible:ring-0 focus-visible:ring-offset-0"
                            style={{ paddingLeft: '2.25rem' }}
                            placeholder={narrow ? 'Search' : `Search ${columnLabel}, then Enter`}
                            aria-label={`Search ${columnLabel}`}
                            aria-invalid={searchError ? true : undefined}
                            aria-describedby={searchError ? 'quick-search-error' : searchHint ? 'quick-search-hint' : undefined}
                        />
                    </div>
                    <Button
                        variant="ghost"
                        size="sm"
                        onClick={filter}
                        title={`Show the rows whose ${columnLabel} matches the search (Enter does the same)`}
                        className="shrink-0 rounded-none border-l border-border h-8 px-3 text-xs"
                    >
                        <Filter className="size-3.5" />
                        <span className="max-sm:sr-only">Filter</span>
                    </Button>
                    {hasFilter && (
                        <Button
                            variant="ghost"
                            size="sm"
                            onClick={clearFilter}
                            title="Clear filter"
                            aria-label="Clear filter"
                            className="shrink-0 rounded-none border-l border-border h-8 px-2 text-xs text-muted-foreground"
                        >
                            <X className="size-3.5" />
                        </Button>
                    )}
                </div>
                {searchError && (
                    <p id="quick-search-error" role="alert" className={QUICK_SEARCH_MESSAGE_CLASS + ' text-destructive'}>
                        {searchError}
                    </p>
                )}
                {searchHint && !searchError && (
                    <p id="quick-search-hint" role="status" className={QUICK_SEARCH_MESSAGE_CLASS + ' text-muted-foreground'}>
                        {searchHint}
                    </p>
                )}
                </div>
            )}
            {tableSchema && (
                <div data-print="hide" className="flex items-center gap-px border border-border rounded-md overflow-hidden shrink-0">
                    <Button variant="ghost" size="sm" onClick={() => navigate("/")} title="Back to table list" className="text-muted-foreground text-xs h-8 px-3 rounded-none">
                        <Home className="size-3.5" />
                        <span className="max-sm:sr-only">Home</span>
                    </Button>
                    {access?.canCreate && (
                        <Button variant="default" size="sm" onClick={() => navigate(`edit/`)} className="h-8 text-xs px-4 rounded-none">
                            <Plus className="size-3.5" />
                            Add
                        </Button>
                    )}
                    {/* The login cannot insert: Add stays in place, focusable, and says why
                        (aria-disabled rather than disabled, so keyboard and screen-reader
                        users reach the reason too). */}
                    {tableSchema.isEditable && access && !access.canCreate && (
                        <>
                            <Button
                                variant="default"
                                size="sm"
                                aria-disabled="true"
                                aria-describedby={addReasonId}
                                title={access.reason.create ?? undefined}
                                onClick={(e) => e.preventDefault()}
                                className="h-8 text-xs px-4 rounded-none"
                            >
                                <Plus className="size-3.5" />
                                Add
                            </Button>
                            <span id={addReasonId} className="sr-only">{access.reason.create}</span>
                        </>
                    )}
                </div>
            )}
        </section>
    );
}
