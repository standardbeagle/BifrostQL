/**
 * One typed function per Metadata-pane bridge kind (`MetadataBridgeHandlers.cs`), over
 * `sendBridgeRequest`, which reaches the Photino bridge or the `--enable-http-bridge` mirror.
 * Answers are decoded here, so a malformed one fails with a message instead of a render crash.
 */
import { sendBridgeRequest } from '../lib/native-bridge';
import type { ToolDefinition } from './tool-diff';

/** A profile in the bundled `.bifrost.json` format. */
export interface ProfileDefinition {
  name: string;
  label?: string | null;
  modules?: string[] | null;
  metadata?: string[] | null;
  requireRole?: string | null;
  allowWidening?: boolean;
}

export interface MetadataColumn { name: string; graphQlName: string; dataType: string; isKey: boolean }
export interface MetadataTable { schema: string; name: string; graphQlName: string; columns: MetadataColumn[] }

export interface ProfileState {
  /** The user's own profiles for this database. */
  profiles: ProfileDefinition[];
  /** The profiles that ship with a quickstart database (read-only). */
  bundled: ProfileDefinition[];
  source: 'user' | 'bundled' | 'none';
  /** Names bound right now (what the Data pane's profile picker offers). */
  applied: string[];
  tables: MetadataTable[];
}

export interface ValidationProblem {
  /** The 0-based rule the problem belongs to, or null for the profile as a whole. */
  ruleIndex: number | null;
  message: string;
}

const TIMEOUT_MS = 60_000;

const isObject = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

function bad(kind: string): never {
  throw new Error(`The ${kind} answer was not in the expected shape.`);
}

const strings = (value: unknown): string[] | null =>
  Array.isArray(value) && value.every((v) => typeof v === 'string') ? (value as string[]) : null;

function decodeProfile(value: unknown, kind: string): ProfileDefinition {
  if (!isObject(value) || typeof value.name !== 'string') bad(kind);
  return {
    name: value.name,
    label: typeof value.label === 'string' ? value.label : null,
    modules: strings(value.modules),
    metadata: strings(value.metadata) ?? [],
    requireRole: typeof value.requireRole === 'string' ? value.requireRole : null,
    allowWidening: value.allowWidening === true,
  };
}

function decodeTable(value: unknown, kind: string): MetadataTable {
  if (!isObject(value) || typeof value.name !== 'string' || typeof value.schema !== 'string' || !Array.isArray(value.columns)) bad(kind);
  return {
    schema: value.schema,
    name: value.name,
    graphQlName: typeof value.graphQlName === 'string' ? value.graphQlName : value.name,
    columns: value.columns.map((column) => {
      if (!isObject(column) || typeof column.name !== 'string') bad(kind);
      return {
        name: column.name,
        graphQlName: typeof column.graphQlName === 'string' ? column.graphQlName : column.name,
        dataType: typeof column.dataType === 'string' ? column.dataType : '',
        isKey: column.isKey === true,
      };
    }),
  };
}

export async function getProfiles(): Promise<ProfileState> {
  const kind = 'metadata-profile-get';
  const raw = await sendBridgeRequest<unknown>(kind, {}, { timeoutMs: TIMEOUT_MS });
  if (!isObject(raw) || !Array.isArray(raw.profiles) || !Array.isArray(raw.bundled) || !Array.isArray(raw.tables)) bad(kind);
  const source = raw.source === 'user' || raw.source === 'bundled' ? raw.source : 'none';
  return {
    profiles: raw.profiles.map((p) => decodeProfile(p, kind)),
    bundled: raw.bundled.map((p) => decodeProfile(p, kind)),
    source,
    applied: strings(raw.applied) ?? [],
    tables: raw.tables.map((t) => decodeTable(t, kind)),
  };
}

export async function validateProfile(profile: ProfileDefinition): Promise<ValidationProblem[]> {
  const kind = 'metadata-validate';
  const raw = await sendBridgeRequest<unknown>(kind, { profile }, { timeoutMs: TIMEOUT_MS });
  if (!isObject(raw) || !Array.isArray(raw.problems)) bad(kind);
  return raw.problems.map((problem) => {
    if (!isObject(problem) || typeof problem.message !== 'string') bad(kind);
    return { ruleIndex: typeof problem.ruleIndex === 'number' ? problem.ruleIndex : null, message: problem.message };
  });
}

export async function saveProfile(profile: ProfileDefinition): Promise<void> {
  await sendBridgeRequest<unknown>('metadata-profile-save', { profile }, { timeoutMs: TIMEOUT_MS });
}

export async function applyProfile(profileName: string): Promise<void> {
  await sendBridgeRequest<unknown>('metadata-apply', { profileName }, { timeoutMs: TIMEOUT_MS });
}

/** The tools the assistant gets: for an applied profile by name, or for an unsaved draft. */
export async function previewTools(request: { profileName: string } | { profile: ProfileDefinition }): Promise<ToolDefinition[]> {
  const kind = 'assistant-tools-preview';
  const raw = await sendBridgeRequest<unknown>(kind, request, { timeoutMs: TIMEOUT_MS });
  if (!isObject(raw) || !Array.isArray(raw.tools)) bad(kind);
  return raw.tools.map((tool) => {
    if (!isObject(tool) || typeof tool.name !== 'string') bad(kind);
    return { name: tool.name, description: typeof tool.description === 'string' ? tool.description : '', inputSchema: tool.inputSchema };
  });
}
