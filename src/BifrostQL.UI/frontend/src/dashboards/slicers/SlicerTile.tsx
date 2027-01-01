import { useEffect, useId, useRef, useState } from "react";
import type { GraphQLFetcher } from "@standardbeagle/edit-db";
import { formatNumberForDisplay } from "@bifrostql/react";
import { foreignLabelOf, paneColumnLabel, resolveForeignLabels, type PaneTable } from "../../lib/pane-schema";
import { filterValueFor, isTextColumn } from "../../lib/filter-value";
import { NULL_CATEGORY_LABEL } from "../../charts/chart-model";
import { groupKeyLabel } from "../../lib/group-key";
import type { FilterValue } from "../filter-context";
import type { SlicerTileConfig } from "../dashboard-model";
import { buildSlicerValuesQuery, DATE_PRESETS, datePresetRange, dateRangeValues, dayOf, MAX_SLICER_VALUES, type DatePreset } from "./slicer-model";
import { cutAtCeiling } from "../../lib/row-ceiling";

export type SlicerValue = (FilterValue & { labels?: string[] }) | null;
interface SlicerProps { fetcher: GraphQLFetcher; config: SlicerTileConfig; table?: PaneTable; contextFilter?: Record<string, unknown>; orderByCount: boolean; onChange: (value: SlicerValue) => void }

/** A slicer tile's control: a date range, a dropdown of the column's values, or a text search. */
export function SlicerTile(props: SlicerProps) {
  if (props.config.control === "date-range") return <DateRangeSlicer {...props} />;
  if (props.config.control === "search") return <SearchSlicer {...props} />;
  return <DropdownSlicer {...props} />;
}

function DateRangeSlicer({ config, table, onChange }: SlicerProps) {
  const column = table?.columns.find((item) => item.graphQlName === config.target.column);
  const name = paneColumnLabel(table, config.target.column);
  const held = config.default?.op === "_between" ? config.default.values : [];
  const from = dayOf(held[0]);
  const to = dayOf(held[1]);
  const set = (nextFrom: string, nextTo: string) => {
    if (!nextFrom && !nextTo) { onChange(null); return; }
    onChange({ op: "_between", values: dateRangeValues(column, nextFrom, nextTo), labels: [nextFrom || "the start", nextTo || "the end"] });
  };
  const preset = (value: string) => {
    if (!value) { onChange(null); return; }
    const [start, end] = datePresetRange(value as DatePreset, new Date());
    set(start, end);
  };
  return <div className="bifrost-slicer bifrost-slicer--dates" role="group" aria-label={`${name} range`}>
    <label>From <input type="date" aria-label={`${name} from`} value={from} max={to || undefined} onChange={(event) => set(event.target.value, to)} /></label>
    <label>To <input type="date" aria-label={`${name} to`} value={to} min={from || undefined} onChange={(event) => set(from, event.target.value)} /></label>
    <label>Period <select aria-label={`${name} period`} value="" onChange={(event) => preset(event.target.value)}><option value="">{from || to ? "Custom" : "All dates"}</option>{DATE_PRESETS.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}{(from || to) && <option value="">All dates</option>}</select></label>
  </div>;
}

function SearchSlicer({ config, table, onChange }: SlicerProps) {
  const name = paneColumnLabel(table, config.target.column);
  const held = config.default?.op === "_contains" ? String(config.default.values[0] ?? "") : "";
  const [text, setText] = useState(held);
  const sent = useRef(held);
  const change = useRef(onChange);
  change.current = onChange;
  // The filter follows the typing after a 300 ms pause: every tile re-queries on a change.
  useEffect(() => {
    if (text === sent.current) return;
    const timer = window.setTimeout(() => { sent.current = text; change.current(text ? { op: "_contains", values: [text], labels: [text] } : null); }, 300);
    return () => window.clearTimeout(timer);
  }, [text]);
  // Cleared elsewhere (Clear all): the box empties too.
  useEffect(() => { if (held !== sent.current) { sent.current = held; setText(held); } }, [held]);
  return <div className="bifrost-slicer" role="search" aria-label={`Search ${name}`}>
    <label>{name} contains <input type="search" aria-label={`${name} contains`} value={text} onChange={(event) => setText(event.target.value)} /></label>
  </div>;
}

interface Option { value: unknown; label: string; count: number }

function DropdownSlicer({ fetcher, config, table, contextFilter, orderByCount, onChange }: SlicerProps) {
  const column = table?.columns.find((item) => item.graphQlName === config.target.column);
  const name = paneColumnLabel(table, config.target.column);
  const [search, setSearch] = useState("");
  const [query, setQuery] = useState("");
  const [state, setState] = useState<{ options: Option[]; more: boolean; cap: number } | { error: string } | null>(null);
  const searchId = useId();
  useEffect(() => { const timer = window.setTimeout(() => setQuery(search), 300); return () => window.clearTimeout(timer); }, [search]);
  const contextKey = JSON.stringify(contextFilter ?? null);
  useEffect(() => {
    let live = true;
    const controller = new AbortController();
    void (async () => {
      const { query: text, variables } = buildSlicerValuesQuery(config, { filter: contextFilter, search: query || undefined, orderByCount });
      const result = await fetcher.query<Record<string, Array<Record<string, unknown>>>>(text, variables, { signal: controller.signal });
      const rows = result[`${config.target.table}Aggregate`] ?? [];
      // A list cut at the server's ceiling keeps one fewer than it, so "N+" stays true.
      const cut = cutAtCeiling(rows.length, MAX_SLICER_VALUES + 1, table?.maxQueryRows);
      const cap = cut ? table!.maxQueryRows! - 1 : MAX_SLICER_VALUES;
      const shown = rows.slice(0, cap);
      const labels = await resolveForeignLabels(fetcher, table, [config.target.column], () => shown.map((row) => row[config.target.column]), controller.signal);
      const options = shown.map((row) => {
        const value = row[config.target.column];
        // lib/group-key names the NULL option "(null)", the empty one "(empty)", and quotes a text that reads like either.
        const label = value === null || value === undefined ? NULL_CATEGORY_LABEL : foreignLabelOf(labels, config.target.column, value) ?? groupKeyLabel(value);
        return { value: value ?? null, label, count: Number(row._count ?? 0) };
      });
      if (live) setState({ options, more: rows.length > cap, cap });
    })().catch((reason) => { if (live) setState({ error: reason instanceof Error ? reason.message : String(reason) }); });
    return () => { live = false; controller.abort(); };
    // contextKey stands for contextFilter's content: a new object with the same filters is no change.
  }, [fetcher, config.target.table, config.target.column, contextKey, query, orderByCount, table]);
  const held = config.default && (config.default.op === "_eq" || config.default.op === "_null") ? config.default : undefined;
  const heldValue = held?.op === "_null" ? null : held?.values[0];
  const options = state && "options" in state ? state.options : [];
  const index = held ? options.findIndex((option) => option.value === null ? heldValue === null : String(option.value) === String(heldValue)) : -1;
  const choose = (value: string) => {
    if (value === "") { onChange(null); return; }
    if (value === "held") return;
    const option = options[Number(value)];
    if (!option) return;
    onChange(option.value === null ? { op: "_null", values: [true], labels: [NULL_CATEGORY_LABEL] } : { op: "_eq", values: [filterValueFor(column, option.value)], labels: [option.label] });
  };
  if (state && "error" in state) return <p className="bifrost-dashboard-error" role="alert">Slicer failed: {state.error}</p>;
  return <div className="bifrost-slicer" role="group" aria-label={`${name} slicer`}>
    <label>{name} <select aria-label={name} value={held ? (index >= 0 ? String(index) : "held") : ""} disabled={state === null} onChange={(event) => choose(event.target.value)}>
      <option value="">All</option>
      {held && index < 0 && <option value="held">{held.labels?.[0] ?? groupKeyLabel(heldValue)}</option>}
      {options.map((option, i) => <option key={i} value={i}>{option.label} ({formatNumberForDisplay(option.count)})</option>)}
    </select></label>
    {state === null && <p className="bifrost-slicer__note" role="status">Loading values…</p>}
    {state && "more" in state && (state.more || query) && (isTextColumn(column)
      ? <><p className="bifrost-slicer__note" id={searchId}>{state.more ? `${state.cap}+ values: type to search.` : `Values containing "${query}".`}</p><input type="search" aria-label={`Search ${name} values`} aria-describedby={searchId} value={search} onChange={(event) => setSearch(event.target.value)} /></>
      : <p className="bifrost-slicer__note">{state.cap}+ values: showing the {state.cap} {orderByCount ? "most frequent" : "first"}. Other filters narrow the list.</p>)}
  </div>;
}
