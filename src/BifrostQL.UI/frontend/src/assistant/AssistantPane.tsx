import { useCallback, useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import type { GraphQLFetcher, SavedObjectsClient } from "@standardbeagle/edit-db";
import type { ChatClient, ChatView } from "@bifrostql/react/chat";
import { fetchHealth, type Health } from "../lib/health";
import { canReloadSchema, reloadSchema, useSchemaReloaded } from "../lib/schema-reload";
import { bridgeErrorText } from "../lib/native-bridge";
import { PANE_SCHEMA_QUERY, toPaneTables, type PaneTable } from "../lib/pane-schema";
import { usePaneReturn } from "../PaneDeck";
import { dashboardStore } from "../dashboards/dashboard-store";
import type { ChartDefinitionV2, ChartDrillFilter } from "../charts/chart-model";
import type { PivotDefinition } from "../pivot/pivot-model";
import { CheckIcon, KeyIcon, SendIcon, SparklesIcon, StopIcon, TableIcon, WarningIcon } from "../lib/icons";
import { assistantChatClient, profileFetcher } from "./assistant-fetcher";
import { useAssistantChat, viewsById, type Turn, type TurnItem, type TurnNotice } from "./use-assistant-chat";
import { AssistantCards, PinCard, ViewCard, type AssistantCardContext } from "./ViewCards";
import { ConfirmationCard } from "./ConfirmationCard";
import "./assistant.css";

export interface AssistantPaneProps {
  /** The panes' GraphQL fetcher (the selected transport and profile path); null while it is rebuilt. */
  fetcher: GraphQLFetcher | null;
  /** The profile the picker selected, as the server names it; null/undefined is the raw database. */
  serverProfile?: string | null;
  /** The profile as the picker shows it ("Database (raw)", "Sales assistant"). */
  profileLabel: string;
  /** The connection's name, shown until `/api/health` names the database. */
  connectionName?: string;
  store?: SavedObjectsClient;
  /** For tests: the chat client (default: same-origin `/_chat` with the profile header). */
  client?: ChatClient;
  onOpenTable?: (table: string, filters?: ChartDrillFilter[]) => void;
  /** Opens a chart card's spec in the Charts pane, under the card's title. */
  onOpenChart?: (definition: ChartDefinitionV2, title?: string) => void;
  /** Opens a pivot card's spec in the Pivot pane, under the card's title. */
  onOpenPivot?: (definition: PivotDefinition, title?: string) => void;
  /** Opens the Dashboards pane on the dashboard a card was saved or pinned to. */
  onOpenDashboards?: (dashboardId?: string) => void;
  onOpenMetadata?: () => void;
}

type Readiness = { state: "checking" } | { state: "ready"; health: Health } | { state: "no-key" } | { state: "no-tables"; problems: string[] } | { state: "unreachable"; error: string };

/** What the server says about the chat for this profile: ready, or what it needs. */
export function useChatReadiness(serverProfile: string | null | undefined) {
  const [readiness, setReadiness] = useState<Readiness>({ state: "checking" });
  const [token, setToken] = useState(0);
  const recheck = useCallback(() => setToken((value) => value + 1), []);
  useEffect(() => {
    let live = true;
    setReadiness((current) => current.state === "ready" ? current : { state: "checking" });
    fetchHealth(serverProfile ?? null).then((health) => {
      if (!live) return;
      setReadiness(health.chat === "ready" ? { state: "ready", health } : health.chat === "no-tables" ? { state: "no-tables", problems: chatProblems(health) } : { state: "no-key" });
    }).catch((reason) => { if (live) setReadiness({ state: "unreachable", error: reason instanceof Error ? reason.message : String(reason) }); });
    return () => { live = false; };
  }, [serverProfile, token]);
  // Kept mounted across pane switches: a key or tables added meanwhile show on return.
  usePaneReturn(recheck);
  // A reload from another pane (the SQL pane after a CREATE TABLE) may have brought the chat tables.
  useSchemaReloaded(recheck);
  // "Check again" on missing chat tables: tables made since the connect (in the SQL pane) are not
  // in the schema the server holds, so a recheck alone would answer "no tables" forever. Read the
  // schema again first when this window can (the desktop bridge); the reload's event rechecks.
  const [reloadError, setReloadError] = useState<string | null>(null);
  const reloadAndRecheck = useCallback(async () => {
    setReloadError(null);
    if (!canReloadSchema()) { recheck(); return; }
    setReadiness({ state: "checking" });
    try {
      await reloadSchema();
    } catch (reason) {
      setReloadError(bridgeErrorText(reason));
      recheck();
    }
  }, [recheck]);
  return { readiness, recheck, reloadAndRecheck, reloadError };
}

export function AssistantPane({ fetcher, serverProfile, profileLabel, connectionName, store = dashboardStore, client: givenClient, onOpenTable, onOpenChart, onOpenPivot, onOpenDashboards, onOpenMetadata }: AssistantPaneProps) {
  const { readiness, recheck, reloadAndRecheck, reloadError } = useChatReadiness(serverProfile);
  const database = (readiness.state === "ready" ? readiness.health.database : null) ?? connectionName ?? "this database";
  const unresolvedId = useId();
  return <section className="assistant-pane" aria-labelledby="assistant-pane-title">
    <header className="assistant-pane__header">
      <span className="assistant-pane__mark"><SparklesIcon size={18} /></span>
      <div>
        <h2 id="assistant-pane-title">Assistant</h2>
        <p className="assistant-pane__scope">Answers from <strong>{database}</strong>, as <strong>{profileLabel}</strong></p>
      </div>
    </header>
    {readiness.state === "checking" ? <p className="assistant-pane__checking" role="status">Checking the assistant…</p>
      : readiness.state === "no-key" ? <NotReady icon={<KeyIcon size={22} />} title="The assistant needs an API key">
        <p>Start bifrostui with <code>ANTHROPIC_API_KEY</code> set in its environment, then reopen this pane.</p>
        <pre className="assistant-notready__code">ANTHROPIC_API_KEY=sk-ant-… bifrostui</pre>
        <p className="assistant-notready__fine">The key stays in the bifrostui process: it is never sent to this window. The assistant is served to this computer only, and is never served with <code>--expose</code>.</p>
        <button type="button" className="bifrost-btn" onClick={recheck}>Check again</button>
      </NotReady>
      : readiness.state === "no-tables" ? <NotReady icon={<TableIcon size={22} />} title={`${profileLabel} has no chat tables`}>
        {readiness.problems.length > 0 && <>
          <p id={unresolvedId}>Still unresolved:</p>
          <ul className="assistant-notready__problems" aria-labelledby={unresolvedId}>
            {readiness.problems.map((problem) => <li key={problem}>{problem}</li>)}
          </ul>
        </>}
        <ChatChecklist open={readiness.problems.length === 0} />
        <p>Add them to a profile in the Metadata pane, or choose a profile that has them in the Profile picker.</p>
        {reloadError && <p role="alert">The schema could not be reloaded: {reloadError}</p>}
        <div className="assistant-notready__actions">
          {onOpenMetadata && <button type="button" className="bifrost-btn bifrost-btn--primary" onClick={onOpenMetadata}>Open Metadata</button>}
          <button type="button" className="bifrost-btn" onClick={() => void reloadAndRecheck()}
            title="Reads the database's tables again, then checks the assistant.">Check again</button>
        </div>
      </NotReady>
      : readiness.state === "unreachable" ? <NotReady icon={<WarningIcon size={22} />} title="The assistant could not be checked" alert>
        <p role="alert">The server did not answer: {readiness.error}</p>
        <button type="button" className="bifrost-btn" onClick={recheck}>Try again</button>
      </NotReady>
      : fetcher ? <Conversation key={serverProfile ?? ""} fetcher={fetcher} serverProfile={serverProfile} profileLabel={profileLabel} database={database} store={store} givenClient={givenClient} onUnavailable={recheck} onOpenTable={onOpenTable} onOpenChart={onOpenChart} onOpenPivot={onOpenPivot} onOpenDashboards={onOpenDashboards} />
      : <p className="assistant-pane__checking" role="status">Connecting…</p>}
  </section>;
}

/** The host's list of unresolved chat prerequisites: strings only, blanks dropped. */
function chatProblems(health: Health): string[] {
  return Array.isArray(health.chatProblems)
    ? health.chatProblems.filter((problem): problem is string => typeof problem === "string" && problem.trim() !== "")
    : [];
}

/**
 * What any chat profile needs. Open when the host named nothing specific (an older host); folded
 * under the specific problems otherwise, so the specific ones are what the author reads first.
 */
function ChatChecklist({ open }: { open: boolean }) {
  const list = <>
    <p>The assistant keeps its conversations in this database. A profile it can answer from needs:</p>
    <ul>
      <li>a conversations table marked <code>chat-conversations: enabled</code>,</li>
      <li>a messages table marked <code>chat-messages: enabled</code> with its role, content and conversation columns, and</li>
      <li>at least one table exposed with <code>chat-connector: explore</code>: the only tables the assistant can read.</li>
    </ul>
  </>;
  return open ? list : <details className="assistant-notready__checklist"><summary>What a chat profile needs</summary>{list}</details>;
}

function NotReady({ icon, title, alert, children }: { icon: ReactNode; title: string; alert?: boolean; children: ReactNode }) {
  const titleId = useId();
  return <section className={`assistant-notready${alert ? " assistant-notready--alert" : ""}`} aria-labelledby={titleId}>
    <span className="assistant-notready__icon">{icon}</span>
    <h3 id={titleId}>{title}</h3>
    {children}
  </section>;
}

const SUGGESTIONS = [
  "What can you tell me about this database?",
  "Chart the biggest groups in the table you know best.",
  "Build me a dashboard of the key numbers.",
];

function Conversation({ fetcher: panesFetcher, serverProfile, profileLabel, database, store, givenClient, onUnavailable, onOpenTable, onOpenChart, onOpenPivot, onOpenDashboards }: { fetcher: GraphQLFetcher; serverProfile?: string | null; profileLabel: string; database: string; store: SavedObjectsClient; givenClient?: ChatClient; onUnavailable: () => void; onOpenTable?: AssistantPaneProps["onOpenTable"]; onOpenChart?: AssistantPaneProps["onOpenChart"]; onOpenPivot?: AssistantPaneProps["onOpenPivot"]; onOpenDashboards?: AssistantPaneProps["onOpenDashboards"] }) {
  const client = useMemo(() => givenClient ?? assistantChatClient(serverProfile), [givenClient, serverProfile]);
  const fetcher = useMemo(() => profileFetcher(panesFetcher, serverProfile), [panesFetcher, serverProfile]);
  const { turns, streaming, send, cancel, decide, reset } = useAssistantChat(client, onUnavailable);
  const [tables, setTables] = useState<PaneTable[] | null>(null);
  useEffect(() => {
    let live = true;
    setTables(null);
    // The cards name columns by their labels and FK categories by their rows' labels; without
    // the schema they still render, with GraphQL names.
    fetcher.query<{ _maxQueryRows?: number; _dbSchema: Parameters<typeof toPaneTables>[0] }>(PANE_SCHEMA_QUERY)
      .then((result) => { if (live) setTables(toPaneTables(result._dbSchema ?? [], result._maxQueryRows)); })
      .catch(() => { if (live) setTables([]); });
    return () => { live = false; };
  }, [fetcher]);
  const cards = useMemo<AssistantCardContext>(() => ({ fetcher, tables, database, profileLabel, cacheScope: `assistant:${serverProfile ?? ""}`, store, onOpenTable, onOpenChart, onOpenPivot, onOpenDashboards }), [fetcher, tables, database, profileLabel, serverProfile, store, onOpenTable, onOpenChart, onOpenPivot, onOpenDashboards]);
  const views = useMemo(() => viewsById(turns), [turns]);

  const [draft, setDraft] = useState("");
  const input = useRef<HTMLTextAreaElement>(null);
  const end = useRef<HTMLDivElement>(null);
  const submit = (text = draft) => {
    if (!text.trim() || streaming) return;
    setDraft("");
    void send(text);
    input.current?.focus();
  };
  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) { event.preventDefault(); submit(); }
  };
  const lastTurn = turns[turns.length - 1];
  useEffect(() => { end.current?.scrollIntoView?.({ block: "end" }); }, [turns.length, lastTurn?.items.length, lastTurn?.status]);

  return <AssistantCards.Provider value={cards}>
    <div className="assistant-conversation">
      <div className="assistant-transcript" role="log" aria-label="Conversation" aria-busy={streaming}>
        {turns.length === 0 ? <div className="assistant-welcome">
          <span className="assistant-welcome__mark"><SparklesIcon size={28} /></span>
          <h3>Ask about {database}</h3>
          <p>The assistant answers with live tables, charts and dashboards. It reads only what the <strong>{profileLabel}</strong> profile exposes, and every view below re-reads its rows from the database, under that profile, as you look at it.</p>
          <ul className="assistant-welcome__suggestions" aria-label="Suggestions">
            {SUGGESTIONS.map((text) => <li key={text}><button type="button" className="bifrost-btn" onClick={() => submit(text)}>{text}</button></li>)}
          </ul>
        </div> : turns.map((turn) => <TurnView key={turn.id} turn={turn} views={views} onDecide={decide} />)}
        <div ref={end} />
      </div>
      <p className="bifrost-sr-only" role="status">{streaming ? "The assistant is answering." : lastTurn?.status === "done" ? "The answer is complete." : ""}</p>
      <form className="assistant-composer" onSubmit={(event) => { event.preventDefault(); submit(); }}>
        <label htmlFor="assistant-input" className="bifrost-sr-only">Ask the assistant</label>
        <textarea id="assistant-input" ref={input} rows={2} value={draft} onChange={(event) => setDraft(event.target.value)} onKeyDown={onKeyDown} placeholder={`Ask about ${database}…`} />
        <div className="assistant-composer__actions">
          {turns.length > 0 && !streaming && <button type="button" className="bifrost-btn" onClick={() => { reset(); input.current?.focus(); }}>New conversation</button>}
          {streaming
            ? <button type="button" className="bifrost-btn assistant-button--stop" onClick={cancel}><StopIcon size={14} />Stop</button>
            : <button type="submit" className="bifrost-btn bifrost-btn--primary" disabled={!draft.trim()}><SendIcon size={14} />Send</button>}
        </div>
        <p className="assistant-composer__hint">Enter sends, Shift+Enter starts a new line.</p>
      </form>
    </div>
  </AssistantCards.Provider>;
}

function TurnView({ turn, views, onDecide }: { turn: Turn; views: Map<string, ChatView>; onDecide: (id: string, approve: boolean, reason?: string) => Promise<void> }) {
  const tools = turn.items.filter((item): item is Extract<TurnItem, { kind: "tool" }> => item.kind === "tool");
  return <div className="assistant-turn">
    <div className="assistant-message assistant-message--user"><span className="bifrost-sr-only">You: </span>{turn.question}</div>
    <div className="assistant-message assistant-message--assistant">
      <span className="bifrost-sr-only">Assistant: </span>
      {tools.length > 0 && <ul className="assistant-chips" aria-label="Tools the assistant used">{tools.map((item) => <ToolChip key={item.key} item={item} />)}</ul>}
      {turn.items.map((item) => {
        switch (item.kind) {
          case "text": return <p key={item.key} className="assistant-text">{item.text}{turn.status === "streaming" && item === turn.items[turn.items.length - 1] && <span className="assistant-caret" aria-hidden="true" />}</p>;
          case "view": return <ViewCard key={item.key} view={item.view} />;
          case "pin": return <PinCard key={item.key} pin={item.pin} view={views.get(item.pin.viewId)} />;
          case "confirmation": return <ConfirmationCard key={item.key} request={item.request} resolved={item.resolved} onDecide={(approve, reason) => onDecide(item.request.confirmationId, approve, reason)} />;
          default: return null;
        }
      })}
      {turn.status === "streaming" && !turn.items.some((item) => item.kind === "text") && <p className="assistant-thinking"><span className="assistant-dots" aria-hidden="true"><span /><span /><span /></span>Thinking…</p>}
      {turn.notice && <Notice notice={turn.notice} />}
    </div>
  </div>;
}

const TOOL_VERB: Record<string, string> = { show_chart: "Chart", show_grid: "Table", show_pivot: "Pivot", build_dashboard: "Dashboard", pin_to_dashboard: "Pin" };
/** `explore_orders` → "Explore orders"; a view tool by what it shows. */
function toolLabel(name: string): string {
  if (TOOL_VERB[name]) return TOOL_VERB[name];
  const match = /^(explore|aggregate|media|plan)_(.+)$/.exec(name);
  if (match) return `${match[1][0].toUpperCase()}${match[1].slice(1)} ${match[2]}`;
  return name;
}

function ToolChip({ item }: { item: Extract<TurnItem, { kind: "tool" }> }) {
  const done = item.phase === "result";
  return <li className={`assistant-chip${done ? " assistant-chip--done" : ""}`} title={item.summary}>
    {done ? <CheckIcon size={12} /> : <span className="assistant-spinner" aria-hidden="true" />}
    <span className="assistant-chip__name">{toolLabel(item.name)}</span>
    <code className="assistant-chip__tool">{item.name}</code>
    <span className="bifrost-sr-only">{done ? ", done" : ", running"}</span>
  </li>;
}

function Notice({ notice }: { notice: TurnNotice }) {
  const text = (() => {
    switch (notice.kind) {
      case "refusal": return `The model declined to answer${notice.category ? ` (${notice.category})` : ""}. Nothing was saved for this answer; your question was kept.`;
      case "tool-loop-limit": return "The assistant used its whole tool budget before it finished. Try a narrower question.";
      case "stream-error": return `The answer failed: ${notice.message}${notice.retryable ? " You can send it again." : ""}`;
      case "busy": return "An answer is still streaming in this conversation. Wait for it, or stop it, before sending again.";
      case "forbidden": return "This profile requires a role the desktop user does not have, so the assistant cannot answer under it.";
      case "unavailable": return "The assistant is no longer available for this profile.";
      case "send-failed": return `The question was not sent: ${notice.message} It may already be saved; start a new conversation before sending it again.`;
      case "cancelled": return "Stopped. Your question was kept; the partial answer was discarded.";
      case "truncated": return "The answer hit the length limit and was cut short.";
    }
  })();
  const quiet = notice.kind === "cancelled" || notice.kind === "truncated";
  return <p className={`assistant-notice${quiet ? "" : " assistant-notice--error"}`} role={quiet ? "status" : "alert"}>{text}</p>;
}
