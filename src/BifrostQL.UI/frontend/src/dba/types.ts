/**
 * The dba-* wire shapes (spec 3.4), mirroring `src/BifrostQL.Dba/Contracts/*.cs`. The host
 * serializes camelCase and always writes nulls, so every field is present: optional C#
 * values are `T | null` here, never `?:`. `wire.ts` decodes each shape and
 * `wire.test.ts` decodes the fixtures `WireContractTests.cs` writes, so a drift on either
 * side fails a test. Contracts are additive only while the slices run in parallel.
 */

// ---- sections ------------------------------------------------------------------------

export type DbaStatus = 'ok' | 'partial' | 'unavailable';

export type DbaReasonCode =
  | 'permission'
  | 'extensionMissing'
  | 'featureOff'
  | 'version'
  | 'notApplicable'
  | 'buildOption'
  | 'timeout'
  | 'notImplemented'
  | 'readOnly';

/** Why a section has no data: a plain sentence, and what to do about it when known. */
export interface DbaUnavailable {
  code: DbaReasonCode;
  sentence: string;
  remedy: string | null;
  feature: string | null;
}

/** A missing permission, extension or feature is data, not an error (spec 3.2). */
export interface DbaSection<T> {
  status: DbaStatus;
  data: T | null;
  unavailable: DbaUnavailable | null;
  partial: DbaUnavailable[];
}

/** A section whose only content is its status (capability flags). */
export type DbaFlag = DbaSection<unknown>;

// ---- common --------------------------------------------------------------------------

export type DbaNodeKind =
  | 'server'
  | 'database'
  | 'filegroup'
  | 'tablespace'
  | 'file'
  | 'schema'
  | 'table'
  | 'view'
  | 'index'
  | 'partition'
  | 'statistic';

/** An opaque, host-issued handle to a catalog object. Never build or parse `id` client-side. */
export interface DbaNodeRef {
  kind: DbaNodeKind;
  id: string;
}

export type DbaUnit = 'bytes' | 'count' | 'ms' | 'µs' | 'pct' | 'text' | 'time';

export interface DbaColumnSpec {
  key: string;
  label: string;
  unit: DbaUnit;
  estimated: boolean | null;
}

export type DbaValue = string | number | boolean | null;

export interface DbaRow {
  ref: DbaNodeRef | null;
  values: Record<string, DbaValue>;
}

export interface DbaProperty {
  label: string;
  value: string | null;
  unit: DbaUnit | null;
}

export interface DbaTableName {
  schema: string;
  name: string;
}

// ---- dba-capabilities ----------------------------------------------------------------

export type DbaWriteAbility = 'yes' | 'no' | 'unknown';

export interface DbaRecordingCapabilities {
  serverCapture: DbaFlag;
  mysqlHistoryLongLeftOn: boolean | null;
}

export interface DbaCapabilitiesResponse {
  engine: string;
  version: string;
  edition: string | null;
  features: Record<string, DbaFlag>;
  canWriteDdl: DbaWriteAbility;
  readOnlyReason: string | null;
  recording: DbaRecordingCapabilities;
}

// ---- tree / space --------------------------------------------------------------------

export interface DbaNodeMetrics {
  rows: number | null;
  rowsEstimated: boolean;
  reservedBytes: number | null;
  usedBytes: number | null;
  dataBytes: number | null;
  indexBytes: number | null;
  lobBytes: number | null;
  freeBytes: number | null;
  fragmentationPct: number | null;
  compression: string | null;
  lastUsed: string | null;
}

export interface DbaNode {
  ref: DbaNodeRef;
  name: string;
  hasChildren: boolean;
  metrics: DbaNodeMetrics;
  badges: string[];
  disabledReason: string | null;
}

export interface DbaTreePage {
  nodes: DbaNode[];
  columns: DbaColumnSpec[];
  truncated: boolean;
  nextOffset: number | null;
}

export interface DbaNodeDetail {
  properties: DbaProperty[];
  ddl: string | null;
  openTable: DbaTableName | null;
  children: DbaColumnSpec[];
}

export interface DbaExactCountResponse {
  rows: number;
  elapsedMs: number;
}

export interface DbaSpaceNode {
  ref: DbaNodeRef | null;
  name: string;
  kind: string;
  reservedBytes: number;
  usedBytes: number;
  fragmentationPct: number | null;
  unusedPct: number | null;
  children: DbaSpaceNode[];
}

export interface DbaSpace {
  tree: DbaSpaceNode;
}

// ---- index health --------------------------------------------------------------------

export interface DbaOverlapGroup {
  kind: string;
  table: DbaNodeRef;
  indexes: DbaNodeRef[];
  indexNames: string[];
  suggestion: string;
}

export interface DbaRowSet {
  rows: DbaRow[];
  truncated: boolean;
}

export interface DbaIndexHealthResponse {
  physical: DbaSection<DbaRowSet>;
  usage: DbaSection<DbaRowSet>;
  overlap: DbaSection<DbaOverlapGroup[]>;
  countersSince: string | null;
  columns: DbaColumnSpec[];
}

// ---- queries / plans -----------------------------------------------------------------

export interface DbaQueryStat {
  queryRef: string;
  textPreview: string;
  database: string | null;
  values: Record<string, DbaValue>;
}

/** A choice the server offers (top-query source or sort order), labelled for this engine. */
export interface DbaChoice {
  key: string;
  label: string;
}

export interface DbaTopQueries {
  rows: DbaQueryStat[];
  columns: DbaColumnSpec[];
  since: string | null;
  truncated: boolean;
  /** The source that answered. */
  source: string;
  /** The sources and sort orders this engine offers. */
  sources: DbaChoice[];
  orders: DbaChoice[];
}

export interface DbaPlanListItem {
  planRef: string;
  label: string;
  forced: boolean | null;
}

export interface DbaSeriesPoint {
  at: string;
  value: number;
}

export interface DbaRuntimeSeries {
  planRef: string;
  metric: string;
  points: DbaSeriesPoint[];
}

export interface DbaQueryDetail {
  text: string;
  stats: Record<string, DbaValue>;
  statColumns: DbaColumnSpec[];
  plans: DbaPlanListItem[];
  runtimeSeries: DbaRuntimeSeries[] | null;
}

export interface DbaPlanObject {
  database: string | null;
  schema: string | null;
  table: string | null;
  index: string | null;
}

export interface DbaPlanPredicate {
  kind: string;
  text: string;
}

export interface DbaPlanNode {
  id: string;
  operator: string;
  logicalOperator: string | null;
  object: DbaPlanObject | null;
  estimatedRows: number | null;
  actualRows: number | null;
  actualExecutions: number | null;
  estimatedSubtreeCost: number | null;
  selfCostPct: number | null;
  actualTimeMs: number | null;
  predicates: DbaPlanPredicate[];
  outputColumns: string[];
  warnings: string[];
  properties: Record<string, string>;
  children: DbaPlanNode[];
}

export interface DbaMissingIndexHint {
  table: DbaPlanObject;
  equalityColumns: string[];
  inequalityColumns: string[];
  includeColumns: string[];
  impact: number | null;
}

export interface DbaPlan {
  root: DbaPlanNode;
  hasCostModel: boolean;
  isActual: boolean;
  warnings: string[];
  missingIndexes: DbaMissingIndexHint[];
}

export interface DbaPlanResult {
  plan: DbaPlan;
  raw: string;
  rawFormat: string;
}

// ---- recording -----------------------------------------------------------------------

export interface DbaCapturedStatement {
  seq: number;
  at: string;
  source: string;
  durationUs: number;
  text: string;
  textTruncated: boolean;
  cpuUs: number | null;
  logicalReads: number | null;
  physicalReads: number | null;
  writes: number | null;
  rows: number | null;
  database: string | null;
  user: string | null;
  app: string | null;
  sessionId: string | null;
  fingerprint: string | null;
  graphQlPath: string | null;
  error: string | null;
  sampled: boolean | null;
  /** The seq of the other half of an own-source/server pair (the UI merges the two into one row). */
  correlatedSeq: number | null;
  rowsExamined: number | null;
  noIndexUsed: boolean | null;
}

export interface DbaAggregateDelta {
  at: string;
  fingerprint: string;
  text: string;
  calls: number;
  totalTimeUs: number;
  rows: number | null;
  blocksHit: number | null;
  blocksRead: number | null;
  database: string | null;
}

export type DbaRecordingState = 'running' | 'stopped';
export type DbaStopReason = 'user' | 'lease' | 'connection-changed' | 'max-duration' | 'shutdown' | 'error';
export type DbaCleanupOutcome = 'dropped' | 'nothing-to-drop' | 'failed';

export interface DbaRecordingStartResponse {
  recordingId: string;
  serverCapture: DbaFlag;
  startedAt: string;
}

export interface DbaRecordingPollResponse {
  events: DbaCapturedStatement[];
  aggregates: DbaAggregateDelta[];
  nextSeq: number;
  state: DbaRecordingState;
  stopReason: DbaStopReason | null;
  dropped: number;
  warnings: DbaUnavailable[];
}

export interface DbaRecordingStopResponse {
  stopped: boolean;
  cleanup: DbaCleanupOutcome;
  cleanupDetail: string | null;
}

export interface DbaRecordingSummary {
  recordingId: string;
  state: DbaRecordingState;
  startedAt: string;
  eventCount: number;
}

export interface DbaRecordingListResponse {
  recordings: DbaRecordingSummary[];
}

// ---- monitor -------------------------------------------------------------------------

export interface DbaMonitorData {
  columns: DbaColumnSpec[];
  rows: DbaRow[];
  counters: Record<string, number>;
}

export interface DbaMonitorSnapshot {
  sampledAt: string;
  sections: Record<string, DbaSection<DbaMonitorData>>;
}

// ---- advisor -------------------------------------------------------------------------

export interface DbaIndexKeyColumn {
  column: string;
  desc: boolean;
}

export interface DbaIndexFilter {
  column: string;
  isNotNull: boolean;
}

export interface DbaSuggestionBenefit {
  score: number;
  readsSavedPerHour: number | null;
  costBefore: number | null;
  costAfter: number | null;
  queries: string[];
}

export interface DbaSuggestionCost {
  estSizeBytes: number;
  writeAmplificationPerHour: number | null;
  buildClass: string;
}

export interface DbaIndexSuggestion {
  id: string;
  level: number;
  table: DbaNodeRef;
  tableName: string;
  keyColumns: DbaIndexKeyColumn[];
  includeColumns: string[];
  filter: DbaIndexFilter | null;
  unique: boolean;
  basis: string;
  benefit: DbaSuggestionBenefit;
  cost: DbaSuggestionCost;
  supersedes: DbaNodeRef[];
  ddlPreviewable: boolean;
  /** The generated name the DDL uses. */
  indexName: string;
  /** Why, in sentences. */
  rationale: string[];
  /** Deliberately not covering (writes, width or type limits). */
  keyOnly: boolean;
  /** Estimated page reads saved per run of the analysed workload. */
  readsSaved: number;
  /** Estimated page writes added per run of the analysed workload. */
  extraWrites: number;
}

export interface DbaAdvisorSummary {
  readMostly: boolean;
  readMostlyReason: string;
  statementsAnalyzed: number;
  statementsServed: number;
  statementsAlreadyServed: number;
  writeShare: number | null;
  totalSizeBytes: number;
  tablesBytes: number | null;
  readsSaved: number;
  extraWrites: number;
}

export interface DbaDropCandidate {
  index: DbaNodeRef;
  indexName: string;
  reason: string;
  supersededBy: string | null;
}

export interface DbaIndexSuggestions {
  suggestions: DbaIndexSuggestion[];
  dropCandidates: DbaDropCandidate[];
  notes: string[];
  summary: DbaAdvisorSummary | null;
}

// ---- DDL -----------------------------------------------------------------------------

export type DbaDdlAction =
  | 'create-index'
  | 'drop-index'
  | 'rebuild'
  | 'reorganize'
  | 'update-statistics'
  | 'reindex'
  | 'vacuum'
  | 'analyze'
  | 'optimize'
  | 'mysql-history-long-on'
  | 'mysql-history-long-restore'
  | DbaSessionAction;

/** Cancel a session's statement, or end the session (the host refuses bifrostui's own). */
export type DbaSessionAction = 'session-cancel' | 'session-kill';

export interface DbaDdlEstimate {
  sizeBytes: number | null;
  buildClass: string;
}

export interface DbaDdlPreviewResponse {
  previewToken: string;
  statements: string[];
  runsInTransaction: boolean;
  warnings: string[];
  canApply: boolean;
  cannotApplyReason: string | null;
  estimate: DbaDdlEstimate;
}

export interface DbaDdlApplyResponse {
  elapsedMs: number;
  messages: string[];
  leftInvalid: DbaNodeRef | null;
}

// ---- requests ------------------------------------------------------------------------

export type DbaScanMode = 'quick' | 'sampled' | 'detailed';
export type DbaIndexHealthPart = 'physical' | 'usage' | 'overlap';
export type DbaTopQuerySource = 'cache' | 'querystore' | 'statements' | 'digest' | 'recording';
export type DbaTopQueryOrder = 'cpu' | 'duration' | 'reads' | 'physicalReads' | 'writes' | 'executions' | 'rows' | 'spills';
export type DbaTopQueryWindow = '1h' | '24h' | '7d';
/** `fkflow` (foreign-key edges with child row estimates) comes only when named; an empty include is every live tile. */
export type DbaMonitorPart = 'waits' | 'sessions' | 'blocking' | 'io' | 'cache' | 'throughput' | 'running' | 'fkflow';

export interface DbaDdlOptions {
  online?: boolean;
  fillFactor?: number;
  compression?: 'none' | 'row' | 'page';
  concurrently?: boolean;
  /** The session a session-cancel / session-kill acts on. */
  sessionId?: number;
}

// ---- data tools (slice G) ----------------------------------------------------------------

export type DbaTypeFamily = 'text' | 'number' | 'date' | 'binary' | 'bool' | 'json' | 'uuid' | 'other';
export type DbaColumnMatch = 'contains' | 'prefix' | 'exact';

export interface DbaColumnRef {
  schema: string;
  table: string;
  column: string;
}

export interface DbaColumnHit {
  schema: string;
  table: string;
  column: string;
  dataType: string;
  family: DbaTypeFamily;
  nullable: boolean;
  isPk: boolean;
  fkTo: DbaColumnRef | null;
  inModel: boolean;
  hiddenInApi: boolean;
  label: string | null;
  graphQlTable: string | null;
  isView: boolean;
}

export interface DbaColumnSearchResult {
  rows: DbaColumnHit[];
  truncated: boolean;
}

// ---- dba-search ---------------------------------------------------------------------------

export type DbaSearchKind =
  | 'schema' | 'table' | 'view' | 'column' | 'index' | 'constraint'
  | 'procedure' | 'function' | 'trigger' | 'sequence' | 'type';

export type DbaSearchMatchedIn = 'name' | 'definition' | 'comment' | 'detail' | 'scope';

export interface DbaSearchHit {
  kind: DbaSearchKind;
  subKind: string | null;
  schema: string;
  table: string | null;
  name: string;
  dataType: string | null;
  family: DbaTypeFamily | null;
  detail: string | null;
  matchedIn: DbaSearchMatchedIn;
  snippet: string | null;
  definition: string | null;
  hiddenInApi: boolean;
  graphQlTable: string | null;
}

export interface DbaContentKey {
  column: string;
  graphQlColumn: string;
  value: DbaValue;
}

export interface DbaContentHit {
  schema: string;
  table: string;
  column: string;
  family: DbaTypeFamily;
  snippet: string;
  keyText: string;
  key: DbaContentKey[];
  graphQlTable: string | null;
}

export interface DbaContentTable {
  schema: string;
  table: string;
  hits: number;
  more: boolean;
  note: string | null;
}

export type DbaSearchContentState = 'searched' | 'off' | 'no-terms' | 'too-large' | 'size-unknown';

export interface DbaSearchContent {
  state: DbaSearchContentState;
  reason: string | null;
  databaseBytes: number | null;
  limitBytes: number;
  tablesSearched: number;
  tablesTotal: number;
  timedOut: boolean;
  truncated: boolean;
  hits: DbaContentHit[];
  tables: DbaContentTable[];
}

export interface DbaSearchFacet {
  value: string;
  count: number;
}

export interface DbaSearchFacets {
  kinds: DbaSearchFacet[];
  schemas: DbaSearchFacet[];
  tables: DbaSearchFacet[];
  families: DbaSearchFacet[];
}

export interface DbaSearchResult {
  hits: DbaSearchHit[];
  total: number;
  truncated: boolean;
  facets: DbaSearchFacets;
  content: DbaSearchContent;
}

export type DbaViewDiffColumnReason = 'hidden' | 'renamed' | 'label';
export type DbaViewDiffRowReason = 'soft-deleted' | 'tenant-filter' | 'policy-filter' | 'unknown';

export interface DbaViewDiffApiColumn {
  graphQlName: string;
  label: string | null;
}

export interface DbaViewDiffColumn {
  name: string;
  dataType: string;
  isKey: boolean;
  api: DbaViewDiffApiColumn | null;
  reason: DbaViewDiffColumnReason | null;
}

export interface DbaViewDiffRow {
  key: string;
  inRaw: boolean;
  inApi: boolean;
  reason: DbaViewDiffRowReason | null;
  diffCells: string[];
  raw: Record<string, DbaValue>;
  api: Record<string, DbaValue> | null;
}

export interface DbaViewDiffTexts {
  raw: string;
  api: string;
}

export interface DbaAppliedRule {
  key: string;
  value: string;
  effect: string;
}

export interface DbaViewDiff {
  table: DbaTableName;
  profile: string;
  columns: DbaViewDiffColumn[];
  rows: DbaViewDiffRow[];
  graphQl: DbaViewDiffTexts;
  sql: DbaViewDiffTexts;
  appliedRules: DbaAppliedRule[];
  apiRefusal: string | null;
  truncated: boolean;
}

export interface DbaOrphanValue {
  values: DbaValue[];
  count: number;
}

export type DbaLinkSource = 'constraint' | 'inferred';

export interface DbaOrphanLink {
  child: DbaTableName;
  parent: DbaTableName;
  childColumns: string[];
  parentColumns: string[];
  source: DbaLinkSource;
  enforced: boolean;
  skipped: string | null;
  orphanValues: DbaOrphanValue[];
  orphanRows: number;
  distinctValues: number;
  truncated: boolean;
}

export interface DbaOrphans {
  links: DbaOrphanLink[];
  linksChecked: number;
}

export interface DbaDuplicateGroup {
  values: DbaValue[];
  count: number;
  sampleKeys: string[];
}

export interface DbaDuplicates {
  table: DbaTableName;
  columns: string[];
  keyColumns: string[];
  groups: DbaDuplicateGroup[];
  totalGroups: number;
  totalRows: number;
  truncated: boolean;
}

export interface DbaTopValue {
  value: DbaValue;
  count: number;
}

export interface DbaColumnProfile {
  column: string;
  dataType: string;
  family: DbaTypeFamily;
  rows: number;
  nulls: number;
  distinct: number | null;
  distinctApprox: boolean;
  min: DbaValue;
  max: DbaValue;
  mean: number | null;
  stddev: number | null;
  p25: number | null;
  p50: number | null;
  p75: number | null;
  outliers: number | null;
  minLength: number | null;
  avgLength: number | null;
  maxLength: number | null;
  blanks: number | null;
  futureCount: number | null;
  /** Placeholder dates: on or before 1970-01-01 (0001-01-01 and 1900-01-01 sentinels count too). */
  epochZeroCount: number | null;
  topValues: DbaTopValue[];
  histogram: number[];
  note: string | null;
}

export interface DbaTableProfile {
  table: DbaTableName;
  rows: number;
  sampled: boolean;
  sampleNote: string | null;
  columns: DbaColumnProfile[];
  truncated: boolean;
}
