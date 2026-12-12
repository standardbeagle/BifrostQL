/**
 * One typed function per dba-* bridge kind (spec 3.4), over `sendBridgeRequest`. Each
 * decodes its answer with `wire.ts`, waits the host's own timeout plus 15 s (so the host's
 * timeout, with its plain sentence, normally wins), and takes an optional `AbortSignal`
 * that cancels the request on the host too.
 *
 * Slices add kinds here only in a separate `dba(contract):` commit.
 */
import { sendBridgeRequest } from '../lib/native-bridge';
import type * as T from './types';
import * as W from './wire';

/** Server-side timeouts in seconds, mirroring `DbaBridgeHandlers.Timeouts`. */
export const SERVER_TIMEOUT_S = {
  capabilities: 15,
  tree: 30,
  exactCount: 120,
  space: 60,
  indexHealth: { quick: 60, sampled: 180, detailed: 600 } as Record<T.DbaScanMode, number>,
  queries: 30,
  plan: 30,
  actualPlan: 300,
  recording: 30,
  recordingPoll: 15,
  recordingList: 5,
  monitor: 10,
  suggestions: 120,
  preview: 30,
  apply: 3600,
  columnSearch: 30,
  viewDiff: 60,
  finders: 120,
  profile: 120,
  search: 30,
} as const;

/** The client waits the host's timeout plus this much. */
export const CLIENT_GRACE_MS = 15_000;

export interface DbaCallOptions {
  signal?: AbortSignal;
}

async function call<K extends W.DbaKind>(
  kind: K,
  payload: unknown,
  serverTimeoutS: number,
  options?: DbaCallOptions,
): Promise<ReturnType<(typeof W.KIND_DECODERS)[K]>> {
  const raw = await sendBridgeRequest<unknown>(kind, payload, {
    timeoutMs: serverTimeoutS * 1000 + CLIENT_GRACE_MS,
    signal: options?.signal,
  });
  return W.KIND_DECODERS[kind](raw, kind) as ReturnType<(typeof W.KIND_DECODERS)[K]>;
}

export const dbaCapabilities = (req: { refresh?: boolean } = {}, o?: DbaCallOptions) =>
  call('dba-capabilities', req, SERVER_TIMEOUT_S.capabilities, o);

export const dbaTreeChildren = (req: { parent?: T.DbaNodeRef | null; offset?: number; limit?: number } = {}, o?: DbaCallOptions) =>
  call('dba-tree-children', req, SERVER_TIMEOUT_S.tree, o);

export const dbaNodeDetail = (req: { node: T.DbaNodeRef }, o?: DbaCallOptions) =>
  call('dba-node-detail', req, SERVER_TIMEOUT_S.tree, o);

export const dbaExactCount = (req: { node: T.DbaNodeRef }, o?: DbaCallOptions) =>
  call('dba-exact-count', req, SERVER_TIMEOUT_S.exactCount, o);

export const dbaSpace = (req: { root?: T.DbaNodeRef | null; depth?: number } = {}, o?: DbaCallOptions) =>
  call('dba-space', req, SERVER_TIMEOUT_S.space, o);

export const dbaIndexHealth = (
  req: { scope?: T.DbaNodeRef | null; mode?: T.DbaScanMode; include?: T.DbaIndexHealthPart[] } = {},
  o?: DbaCallOptions,
) => call('dba-index-health', req, SERVER_TIMEOUT_S.indexHealth[req.mode ?? 'quick'], o);

export const dbaTopQueries = (
  req: {
    source: T.DbaTopQuerySource;
    orderBy?: T.DbaTopQueryOrder;
    perExecution?: boolean;
    window?: T.DbaTopQueryWindow;
    limit?: number;
    recordingId?: string;
  },
  o?: DbaCallOptions,
) => call('dba-top-queries', req, SERVER_TIMEOUT_S.queries, o);

export const dbaQueryDetail = (req: { queryRef: string }, o?: DbaCallOptions) =>
  call('dba-query-detail', req, SERVER_TIMEOUT_S.queries, o);

/** Exactly one of `planRef` or `statement`. `mode: 'actual'` runs the statement. */
export const dbaPlan = (
  req: { planRef?: string; statement?: string; mode?: 'estimated' | 'actual'; confirmExecute?: boolean },
  o?: DbaCallOptions,
) => call('dba-plan', req, req.mode === 'actual' ? SERVER_TIMEOUT_S.actualPlan : SERVER_TIMEOUT_S.plan, o);

export const dbaRecordingStart = (
  req: {
    minDurationMs?: number;
    databaseScope?: 'current' | 'all';
    includeServer?: boolean;
    includeOwn?: boolean;
    sampleIntervalMs?: number;
  } = {},
  o?: DbaCallOptions,
) => call('dba-recording-start', req, SERVER_TIMEOUT_S.recording, o);

export const dbaRecordingPoll = (req: { recordingId: string; afterSeq?: number; max?: number }, o?: DbaCallOptions) =>
  call('dba-recording-poll', req, SERVER_TIMEOUT_S.recordingPoll, o);

export const dbaRecordingStop = (req: { recordingId: string }, o?: DbaCallOptions) =>
  call('dba-recording-stop', req, SERVER_TIMEOUT_S.recording, o);

export const dbaRecordingList = (o?: DbaCallOptions) =>
  call('dba-recording-list', {}, SERVER_TIMEOUT_S.recordingList, o);

export const dbaMonitorSnapshot = (req: { include?: T.DbaMonitorPart[] } = {}, o?: DbaCallOptions) =>
  call('dba-monitor-snapshot', req, SERVER_TIMEOUT_S.monitor, o);

export const dbaIndexSuggestions = (
  req: { level?: 1 | 2 | 3; scope?: T.DbaNodeRef | null; recordingId?: string; topQueries?: boolean; readMostly?: boolean } = {},
  o?: DbaCallOptions,
) => call('dba-index-suggestions', req, SERVER_TIMEOUT_S.suggestions, o);

export const dbaDdlPreview = (
  req: { action: T.DbaDdlAction; target: T.DbaNodeRef | T.DbaNodeRef[]; suggestionId?: string; options?: T.DbaDdlOptions },
  o?: DbaCallOptions,
) => call('dba-ddl-preview', req, SERVER_TIMEOUT_S.preview, o);

/** Previews cancelling a session's statement or ending the session: the session goes in options, not a node. */
export const dbaSessionPreview = (action: T.DbaSessionAction, sessionId: number, o?: DbaCallOptions) =>
  call('dba-ddl-preview', { action, options: { sessionId } }, SERVER_TIMEOUT_S.preview, o);

export const dbaDdlApply = (req: { previewToken: string }, o?: DbaCallOptions) =>
  call('dba-ddl-apply', { previewToken: req.previewToken, confirm: true }, SERVER_TIMEOUT_S.apply, o);

// ---- data tools (slice G) ---------------------------------------------------------------

export const dbaColumnSearch = (
  req: {
    term: string;
    match?: T.DbaColumnMatch;
    typeFamilies?: T.DbaTypeFamily[];
    scope?: { schema?: string };
    includeHidden?: boolean;
    limit?: number;
  },
  o?: DbaCallOptions,
) => call('dba-column-search', req, SERVER_TIMEOUT_S.columnSearch, o);

export const dbaViewDiff = (
  req: { schema: string; table: string; profile?: string; limit?: number; offset?: number },
  o?: DbaCallOptions,
) => call('dba-view-diff', req, SERVER_TIMEOUT_S.viewDiff, o);

export const dbaFindOrphans = (
  req: { schema: string; table?: string; include?: 'constraints' | 'inferred' | 'both'; includeEnforced?: boolean; limit?: number },
  o?: DbaCallOptions,
) => call('dba-find-orphans', req, SERVER_TIMEOUT_S.finders, o);

export const dbaFindDuplicates = (
  req: { schema: string; table: string; columns: string[]; nullsEqual?: boolean; limit?: number },
  o?: DbaCallOptions,
) => call('dba-find-duplicates', req, SERVER_TIMEOUT_S.finders, o);

export const dbaProfileColumns = (
  req: { schema: string; table: string; columns?: string[]; sample?: 'auto' | 'full'; limit?: number },
  o?: DbaCallOptions,
) => call('dba-profile-columns', req, SERVER_TIMEOUT_S.profile, o);

/** The whole-database search; `payload` is `toPayload(parseQuery(box).request, limit)` from `search/search-query.ts`. */
export const dbaSearch = (payload: Record<string, unknown>, o?: DbaCallOptions) =>
  call('dba-search', payload, SERVER_TIMEOUT_S.search, o);
