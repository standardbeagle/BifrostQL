/**
 * Decoders for the dba-* responses (spec 3.4). Each one checks the shape the host sent
 * against `types.ts` and throws a `DbaWireError` naming the path on a mismatch, so a host
 * that drifted shows "The host sent an unexpected answer" instead of a crash deep in a view.
 *
 * Every field is required (the host writes nulls); unknown fields are ignored, so a
 * contract may only grow. `obj<T>` demands a decoder for every key of `T`, so `types.ts`
 * and this file cannot drift apart without a type error.
 */
import type * as T from './types';

export class DbaWireError extends Error {
  constructor(public readonly path: string, expected: string) {
    super(`The host sent an unexpected answer (${path}: expected ${expected}).`);
    this.name = 'DbaWireError';
  }
}

export type Decoder<V> = (value: unknown, path: string) => V;

export const str: Decoder<string> = (v, p) => {
  if (typeof v !== 'string') throw new DbaWireError(p, 'string');
  return v;
};

export const num: Decoder<number> = (v, p) => {
  if (typeof v !== 'number' || !Number.isFinite(v)) throw new DbaWireError(p, 'number');
  return v;
};

export const bool: Decoder<boolean> = (v, p) => {
  if (typeof v !== 'boolean') throw new DbaWireError(p, 'boolean');
  return v;
};

export const unknownValue: Decoder<unknown> = (v) => v;

export function oneOf<const L extends readonly string[]>(...allowed: L): Decoder<L[number]> {
  return (v, p) => {
    if (typeof v !== 'string' || !allowed.includes(v)) throw new DbaWireError(p, allowed.join('|'));
    return v as L[number];
  };
}

/** Present and null, or the value. An absent field is a drift, not a null. */
export function nullable<V>(inner: Decoder<V>): Decoder<V | null> {
  return (v, p) => (v === null ? null : inner(v, p));
}

export function arr<V>(item: Decoder<V>): Decoder<V[]> {
  return (v, p) => {
    if (!Array.isArray(v)) throw new DbaWireError(p, 'array');
    return v.map((x, i) => item(x, `${p}[${i}]`));
  };
}

export function record<V>(item: Decoder<V>): Decoder<Record<string, V>> {
  return (v, p) => {
    if (typeof v !== 'object' || v === null || Array.isArray(v)) throw new DbaWireError(p, 'object');
    const out: Record<string, V> = {};
    for (const [k, x] of Object.entries(v)) out[k] = item(x, `${p}.${k}`);
    return out;
  };
}

export function obj<V extends object>(fields: { [K in keyof V]-?: Decoder<V[K]> }): Decoder<V> {
  return (v, p) => {
    if (typeof v !== 'object' || v === null || Array.isArray(v)) throw new DbaWireError(p, 'object');
    const source = v as Record<string, unknown>;
    const out = {} as V;
    for (const key of Object.keys(fields) as (keyof V & string)[]) {
      if (!(key in source)) throw new DbaWireError(`${p}.${key}`, 'a field');
      out[key] = fields[key](source[key], `${p}.${key}`);
    }
    return out;
  };
}

/** A cell value: string, number, boolean or null. */
export const value: Decoder<T.DbaValue> = (v, p) => {
  if (v === null || typeof v === 'string' || typeof v === 'boolean' || (typeof v === 'number' && Number.isFinite(v))) return v;
  throw new DbaWireError(p, 'string|number|boolean|null');
};

// ---- sections and common --------------------------------------------------------------

export const unavailable: Decoder<T.DbaUnavailable> = obj<T.DbaUnavailable>({
  code: oneOf('permission', 'extensionMissing', 'featureOff', 'version', 'notApplicable', 'buildOption', 'timeout', 'notImplemented', 'readOnly'),
  sentence: str,
  remedy: nullable(str),
  feature: nullable(str),
});

export function section<V>(data: Decoder<V>): Decoder<T.DbaSection<V>> {
  const shape = obj<T.DbaSection<V>>({
    status: oneOf('ok', 'partial', 'unavailable'),
    data: nullable(data),
    unavailable: nullable(unavailable),
    partial: arr(unavailable),
  });
  return (v, p) => {
    const s = shape(v, p);
    if (s.status === 'unavailable' && s.unavailable === null) throw new DbaWireError(`${p}.unavailable`, 'a reason when unavailable');
    return s;
  };
}

export const flag: Decoder<T.DbaFlag> = section(unknownValue);

export const nodeRef: Decoder<T.DbaNodeRef> = obj<T.DbaNodeRef>({
  kind: oneOf('server', 'database', 'filegroup', 'tablespace', 'file', 'schema', 'table', 'view', 'index', 'partition', 'statistic'),
  id: str,
});

export const unit = oneOf('bytes', 'count', 'ms', 'µs', 'pct', 'text', 'time');

export const columnSpec: Decoder<T.DbaColumnSpec> = obj<T.DbaColumnSpec>({
  key: str,
  label: str,
  unit,
  estimated: nullable(bool),
});

export const row: Decoder<T.DbaRow> = obj<T.DbaRow>({ ref: nullable(nodeRef), values: record(value) });

export const property: Decoder<T.DbaProperty> = obj<T.DbaProperty>({ label: str, value: nullable(str), unit: nullable(unit) });

export const tableName: Decoder<T.DbaTableName> = obj<T.DbaTableName>({ schema: str, name: str });

// ---- capabilities --------------------------------------------------------------------

export const capabilities: Decoder<T.DbaCapabilitiesResponse> = obj<T.DbaCapabilitiesResponse>({
  engine: str,
  version: str,
  edition: nullable(str),
  features: record(flag),
  canWriteDdl: oneOf('yes', 'no', 'unknown'),
  readOnlyReason: nullable(str),
  recording: obj<T.DbaRecordingCapabilities>({ serverCapture: flag, mysqlHistoryLongLeftOn: nullable(bool) }),
});

// ---- tree / space --------------------------------------------------------------------

export const nodeMetrics: Decoder<T.DbaNodeMetrics> = obj<T.DbaNodeMetrics>({
  rows: nullable(num),
  rowsEstimated: bool,
  reservedBytes: nullable(num),
  usedBytes: nullable(num),
  dataBytes: nullable(num),
  indexBytes: nullable(num),
  lobBytes: nullable(num),
  freeBytes: nullable(num),
  fragmentationPct: nullable(num),
  compression: nullable(str),
  lastUsed: nullable(str),
});

export const node: Decoder<T.DbaNode> = obj<T.DbaNode>({
  ref: nodeRef,
  name: str,
  hasChildren: bool,
  metrics: nodeMetrics,
  badges: arr(str),
  disabledReason: nullable(str),
});

export const treePage: Decoder<T.DbaTreePage> = obj<T.DbaTreePage>({
  nodes: arr(node),
  columns: arr(columnSpec),
  truncated: bool,
  nextOffset: nullable(num),
});

export const nodeDetail: Decoder<T.DbaNodeDetail> = obj<T.DbaNodeDetail>({
  properties: arr(property),
  ddl: nullable(str),
  openTable: nullable(tableName),
  children: arr(columnSpec),
});

export const exactCount: Decoder<T.DbaSection<T.DbaExactCountResponse>> = section(
  obj<T.DbaExactCountResponse>({ rows: num, elapsedMs: num }),
);

export const spaceNode: Decoder<T.DbaSpaceNode> = (v, p) =>
  obj<T.DbaSpaceNode>({
    ref: nullable(nodeRef),
    name: str,
    kind: str,
    reservedBytes: num,
    usedBytes: num,
    fragmentationPct: nullable(num),
    unusedPct: nullable(num),
    children: arr(spaceNode),
  })(v, p);

export const space: Decoder<T.DbaSpace> = obj<T.DbaSpace>({ tree: spaceNode });

// ---- index health --------------------------------------------------------------------

export const rowSet: Decoder<T.DbaRowSet> = obj<T.DbaRowSet>({ rows: arr(row), truncated: bool });

export const overlapGroup: Decoder<T.DbaOverlapGroup> = obj<T.DbaOverlapGroup>({
  kind: str,
  table: nodeRef,
  indexes: arr(nodeRef),
  indexNames: arr(str),
  suggestion: str,
});

export const indexHealth: Decoder<T.DbaIndexHealthResponse> = obj<T.DbaIndexHealthResponse>({
  physical: section(rowSet),
  usage: section(rowSet),
  overlap: section(arr(overlapGroup)),
  countersSince: nullable(str),
  columns: arr(columnSpec),
});

// ---- queries / plans -----------------------------------------------------------------

export const choice: Decoder<T.DbaChoice> = obj<T.DbaChoice>({ key: str, label: str });

export const topQueries: Decoder<T.DbaSection<T.DbaTopQueries>> = section(
  obj<T.DbaTopQueries>({
    rows: arr(obj<T.DbaQueryStat>({ queryRef: str, textPreview: str, database: nullable(str), values: record(value) })),
    columns: arr(columnSpec),
    since: nullable(str),
    truncated: bool,
    source: str,
    sources: arr(choice),
    orders: arr(choice),
  }),
);

export const queryDetail: Decoder<T.DbaSection<T.DbaQueryDetail>> = section(
  obj<T.DbaQueryDetail>({
    text: str,
    stats: record(value),
    statColumns: arr(columnSpec),
    plans: arr(obj<T.DbaPlanListItem>({ planRef: str, label: str, forced: nullable(bool) })),
    runtimeSeries: nullable(arr(obj<T.DbaRuntimeSeries>({
      planRef: str,
      metric: str,
      points: arr(obj<T.DbaSeriesPoint>({ at: str, value: num })),
    }))),
  }),
);

export const planObject: Decoder<T.DbaPlanObject> = obj<T.DbaPlanObject>({
  database: nullable(str),
  schema: nullable(str),
  table: nullable(str),
  index: nullable(str),
});

export const planNode: Decoder<T.DbaPlanNode> = (v, p) =>
  obj<T.DbaPlanNode>({
    id: str,
    operator: str,
    logicalOperator: nullable(str),
    object: nullable(planObject),
    estimatedRows: nullable(num),
    actualRows: nullable(num),
    actualExecutions: nullable(num),
    estimatedSubtreeCost: nullable(num),
    selfCostPct: nullable(num),
    actualTimeMs: nullable(num),
    predicates: arr(obj<T.DbaPlanPredicate>({ kind: str, text: str })),
    outputColumns: arr(str),
    warnings: arr(str),
    properties: record(str),
    children: arr(planNode),
  })(v, p);

export const plan: Decoder<T.DbaSection<T.DbaPlanResult>> = section(
  obj<T.DbaPlanResult>({
    plan: obj<T.DbaPlan>({
      root: planNode,
      hasCostModel: bool,
      isActual: bool,
      warnings: arr(str),
      missingIndexes: arr(obj<T.DbaMissingIndexHint>({
        table: planObject,
        equalityColumns: arr(str),
        inequalityColumns: arr(str),
        includeColumns: arr(str),
        impact: nullable(num),
      })),
    }),
    raw: str,
    rawFormat: str,
  }),
);

// ---- recording -----------------------------------------------------------------------

const recordingState = oneOf('running', 'stopped');

export const capturedStatement: Decoder<T.DbaCapturedStatement> = obj<T.DbaCapturedStatement>({
  seq: num,
  at: str,
  source: str,
  durationUs: num,
  text: str,
  textTruncated: bool,
  cpuUs: nullable(num),
  logicalReads: nullable(num),
  physicalReads: nullable(num),
  writes: nullable(num),
  rows: nullable(num),
  database: nullable(str),
  user: nullable(str),
  app: nullable(str),
  sessionId: nullable(str),
  fingerprint: nullable(str),
  graphQlPath: nullable(str),
  error: nullable(str),
  sampled: nullable(bool),
  correlatedSeq: nullable(num),
  rowsExamined: nullable(num),
  noIndexUsed: nullable(bool),
});

export const recordingStart: Decoder<T.DbaRecordingStartResponse> = obj<T.DbaRecordingStartResponse>({
  recordingId: str,
  serverCapture: flag,
  startedAt: str,
});

export const recordingPoll: Decoder<T.DbaRecordingPollResponse> = obj<T.DbaRecordingPollResponse>({
  events: arr(capturedStatement),
  aggregates: arr(obj<T.DbaAggregateDelta>({
    at: str,
    fingerprint: str,
    text: str,
    calls: num,
    totalTimeUs: num,
    rows: nullable(num),
    blocksHit: nullable(num),
    blocksRead: nullable(num),
    database: nullable(str),
  })),
  nextSeq: num,
  state: recordingState,
  stopReason: nullable(oneOf('user', 'lease', 'connection-changed', 'max-duration', 'shutdown', 'error')),
  dropped: num,
  warnings: arr(unavailable),
});

export const recordingStop: Decoder<T.DbaRecordingStopResponse> = obj<T.DbaRecordingStopResponse>({
  stopped: bool,
  cleanup: oneOf('dropped', 'nothing-to-drop', 'failed'),
  cleanupDetail: nullable(str),
});

export const recordingList: Decoder<T.DbaRecordingListResponse> = obj<T.DbaRecordingListResponse>({
  recordings: arr(obj<T.DbaRecordingSummary>({ recordingId: str, state: recordingState, startedAt: str, eventCount: num })),
});

// ---- monitor -------------------------------------------------------------------------

export const monitorSnapshot: Decoder<T.DbaMonitorSnapshot> = obj<T.DbaMonitorSnapshot>({
  sampledAt: str,
  sections: record(section(obj<T.DbaMonitorData>({ columns: arr(columnSpec), rows: arr(row), counters: record(num) }))),
});

// ---- advisor -------------------------------------------------------------------------

export const indexSuggestions: Decoder<T.DbaSection<T.DbaIndexSuggestions>> = section(
  obj<T.DbaIndexSuggestions>({
    suggestions: arr(obj<T.DbaIndexSuggestion>({
      id: str,
      level: num,
      table: nodeRef,
      tableName: str,
      keyColumns: arr(obj<T.DbaIndexKeyColumn>({ column: str, desc: bool })),
      includeColumns: arr(str),
      filter: nullable(obj<T.DbaIndexFilter>({ column: str, isNotNull: bool })),
      unique: bool,
      basis: str,
      benefit: obj<T.DbaSuggestionBenefit>({
        score: num,
        readsSavedPerHour: nullable(num),
        costBefore: nullable(num),
        costAfter: nullable(num),
        queries: arr(str),
      }),
      cost: obj<T.DbaSuggestionCost>({ estSizeBytes: num, writeAmplificationPerHour: nullable(num), buildClass: str }),
      supersedes: arr(nodeRef),
      ddlPreviewable: bool,
      indexName: str,
      rationale: arr(str),
      keyOnly: bool,
      readsSaved: num,
      extraWrites: num,
    })),
    dropCandidates: arr(obj<T.DbaDropCandidate>({ index: nodeRef, indexName: str, reason: str, supersededBy: nullable(str) })),
    notes: arr(str),
    summary: nullable(obj<T.DbaAdvisorSummary>({
      readMostly: bool,
      readMostlyReason: str,
      statementsAnalyzed: num,
      statementsServed: num,
      statementsAlreadyServed: num,
      writeShare: nullable(num),
      totalSizeBytes: num,
      tablesBytes: nullable(num),
      readsSaved: num,
      extraWrites: num,
    })),
  }),
);

// ---- DDL -----------------------------------------------------------------------------

export const ddlPreview: Decoder<T.DbaSection<T.DbaDdlPreviewResponse>> = section(
  obj<T.DbaDdlPreviewResponse>({
    previewToken: str,
    statements: arr(str),
    runsInTransaction: bool,
    warnings: arr(str),
    canApply: bool,
    cannotApplyReason: nullable(str),
    estimate: obj<T.DbaDdlEstimate>({ sizeBytes: nullable(num), buildClass: str }),
  }),
);

export const ddlApply: Decoder<T.DbaDdlApplyResponse> = obj<T.DbaDdlApplyResponse>({
  elapsedMs: num,
  messages: arr(str),
  leftInvalid: nullable(nodeRef),
});

/** The decoder for each dba-* kind's response, keyed like the wire fixtures. */
// ---- data tools (slice G) ---------------------------------------------------------------

const family = oneOf('text', 'number', 'date', 'binary', 'bool', 'json', 'uuid', 'other');

export const columnRef: Decoder<T.DbaColumnRef> = obj<T.DbaColumnRef>({ schema: str, table: str, column: str });

export const columnSearch: Decoder<T.DbaSection<T.DbaColumnSearchResult>> = section(obj<T.DbaColumnSearchResult>({
  rows: arr(obj<T.DbaColumnHit>({
    schema: str,
    table: str,
    column: str,
    dataType: str,
    family,
    nullable: bool,
    isPk: bool,
    fkTo: nullable(columnRef),
    inModel: bool,
    hiddenInApi: bool,
    label: nullable(str),
    graphQlTable: nullable(str),
    isView: bool,
  })),
  truncated: bool,
}));

const facets: Decoder<T.DbaSearchFacet[]> = arr(obj<T.DbaSearchFacet>({ value: str, count: num }));

export const search: Decoder<T.DbaSection<T.DbaSearchResult>> = section(obj<T.DbaSearchResult>({
  hits: arr(obj<T.DbaSearchHit>({
    kind: oneOf('schema', 'table', 'view', 'column', 'index', 'constraint', 'procedure', 'function', 'trigger', 'sequence', 'type'),
    subKind: nullable(str),
    schema: str,
    table: nullable(str),
    name: str,
    dataType: nullable(str),
    family: nullable(family),
    detail: nullable(str),
    matchedIn: oneOf('name', 'definition', 'comment', 'detail', 'scope'),
    snippet: nullable(str),
    definition: nullable(str),
    hiddenInApi: bool,
    graphQlTable: nullable(str),
  })),
  total: num,
  truncated: bool,
  facets: obj<T.DbaSearchFacets>({ kinds: facets, schemas: facets, tables: facets, families: facets }),
  content: obj<T.DbaSearchContent>({
    state: oneOf('searched', 'off', 'no-terms', 'too-large', 'size-unknown'),
    reason: nullable(str),
    databaseBytes: nullable(num),
    limitBytes: num,
    tablesSearched: num,
    tablesTotal: num,
    timedOut: bool,
    truncated: bool,
    hits: arr(obj<T.DbaContentHit>({
      schema: str,
      table: str,
      column: str,
      family,
      snippet: str,
      keyText: str,
      key: arr(obj<T.DbaContentKey>({ column: str, graphQlColumn: str, value })),
      graphQlTable: nullable(str),
    })),
    tables: arr(obj<T.DbaContentTable>({ schema: str, table: str, hits: num, more: bool, note: nullable(str) })),
  }),
}));

const diffTexts: Decoder<T.DbaViewDiffTexts> = obj<T.DbaViewDiffTexts>({ raw: str, api: str });

export const viewDiff: Decoder<T.DbaSection<T.DbaViewDiff>> = section(obj<T.DbaViewDiff>({
  table: tableName,
  profile: str,
  columns: arr(obj<T.DbaViewDiffColumn>({
    name: str,
    dataType: str,
    isKey: bool,
    api: nullable(obj<T.DbaViewDiffApiColumn>({ graphQlName: str, label: nullable(str) })),
    reason: nullable(oneOf('hidden', 'renamed', 'label')),
  })),
  rows: arr(obj<T.DbaViewDiffRow>({
    key: str,
    inRaw: bool,
    inApi: bool,
    reason: nullable(oneOf('soft-deleted', 'tenant-filter', 'policy-filter', 'unknown')),
    diffCells: arr(str),
    raw: record(value),
    api: nullable(record(value)),
  })),
  graphQl: diffTexts,
  sql: diffTexts,
  appliedRules: arr(obj<T.DbaAppliedRule>({ key: str, value: str, effect: str })),
  apiRefusal: nullable(str),
  truncated: bool,
}));

export const orphans: Decoder<T.DbaSection<T.DbaOrphans>> = section(obj<T.DbaOrphans>({
  links: arr(obj<T.DbaOrphanLink>({
    child: tableName,
    parent: tableName,
    childColumns: arr(str),
    parentColumns: arr(str),
    source: oneOf('constraint', 'inferred'),
    enforced: bool,
    skipped: nullable(str),
    orphanValues: arr(obj<T.DbaOrphanValue>({ values: arr(value), count: num })),
    orphanRows: num,
    distinctValues: num,
    truncated: bool,
  })),
  linksChecked: num,
}));

export const duplicates: Decoder<T.DbaSection<T.DbaDuplicates>> = section(obj<T.DbaDuplicates>({
  table: tableName,
  columns: arr(str),
  keyColumns: arr(str),
  groups: arr(obj<T.DbaDuplicateGroup>({ values: arr(value), count: num, sampleKeys: arr(str) })),
  totalGroups: num,
  totalRows: num,
  truncated: bool,
}));

export const profileColumns: Decoder<T.DbaSection<T.DbaTableProfile>> = section(obj<T.DbaTableProfile>({
  table: tableName,
  rows: num,
  sampled: bool,
  sampleNote: nullable(str),
  columns: arr(obj<T.DbaColumnProfile>({
    column: str,
    dataType: str,
    family,
    rows: num,
    nulls: num,
    distinct: nullable(num),
    distinctApprox: bool,
    min: value,
    max: value,
    mean: nullable(num),
    stddev: nullable(num),
    p25: nullable(num),
    p50: nullable(num),
    p75: nullable(num),
    outliers: nullable(num),
    minLength: nullable(num),
    avgLength: nullable(num),
    maxLength: nullable(num),
    blanks: nullable(num),
    futureCount: nullable(num),
    epochZeroCount: nullable(num),
    topValues: arr(obj<T.DbaTopValue>({ value, count: num })),
    histogram: arr(num),
    note: nullable(str),
  })),
  truncated: bool,
}));

export const KIND_DECODERS = {
  'dba-capabilities': capabilities,
  'dba-tree-children': section(treePage),
  'dba-node-detail': section(nodeDetail),
  'dba-exact-count': exactCount,
  'dba-space': section(space),
  'dba-index-health': indexHealth,
  'dba-top-queries': topQueries,
  'dba-query-detail': queryDetail,
  'dba-plan': plan,
  'dba-recording-start': recordingStart,
  'dba-recording-poll': recordingPoll,
  'dba-recording-stop': recordingStop,
  'dba-recording-list': recordingList,
  'dba-monitor-snapshot': monitorSnapshot,
  'dba-index-suggestions': indexSuggestions,
  'dba-ddl-preview': ddlPreview,
  'dba-ddl-apply': ddlApply,
  'dba-column-search': columnSearch,
  'dba-view-diff': viewDiff,
  'dba-find-orphans': orphans,
  'dba-find-duplicates': duplicates,
  'dba-profile-columns': profileColumns,
  'dba-search': search,
} as const;

export type DbaKind = keyof typeof KIND_DECODERS;
