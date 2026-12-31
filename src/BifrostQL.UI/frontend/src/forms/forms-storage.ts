/**
 * Reads form definitions an older build saved to this WebView's localStorage,
 * for the one-time import in forms-migration.ts. Nothing writes here any more:
 * FormBuilderPane saves to the server's saved-object store (type `form`), which
 * follows `bifrostui --vault` and is what the form runner lists.
 *
 * A tolerant load that drops anything that no longer parses; the definition
 * parser is shared with the saved-object path.
 */

import type { FormControlType, FormDefinition, FormField, FormSubform } from "./form-state";

const FORMS_KEY = "bifrostql_saved_forms";
const MAX_LAYOUT_COLUMNS = 4;
const FORM_CONTROLS = new Set<FormControlType>([
  "text",
  "textarea",
  "number",
  "checkbox",
  "date",
  "datetime",
  "select",
]);

/** A persisted form: its definition plus list/identity metadata. */
export interface SavedForm {
  id: string;
  name: string;
  /** ISO timestamp of the last save. */
  updatedAt: string;
  definition: FormDefinition;
}

function parseSavedForm(v: unknown): SavedForm | null {
  if (typeof v !== "object" || v === null) return null;
  const f = v as Record<string, unknown>;
  if (
    typeof f.id !== "string" ||
    typeof f.name !== "string" ||
    typeof f.updatedAt !== "string"
  ) {
    return null;
  }

  const definition = parseFormDefinition(f.definition);
  if (!definition) return null;

  return {
    id: f.id,
    name: f.name,
    updatedAt: f.updatedAt,
    definition,
  };
}

export function loadForms(): SavedForm[] {
  if (typeof localStorage === "undefined") return [];
  try {
    const stored = localStorage.getItem(FORMS_KEY);
    if (!stored) return [];
    const parsed: unknown = JSON.parse(stored);
    if (!Array.isArray(parsed)) return [];
    return parsed
      .map(parseSavedForm)
      .filter((form): form is SavedForm => form !== null);
  } catch (error) {
    console.warn("Failed to load saved forms:", error);
    return [];
  }
}

export function parseFormDefinition(value: unknown): FormDefinition | null {
  if (typeof value !== "object" || value === null) return null;

  const def = value as Record<string, unknown>;
  if (
    typeof def.table !== "string" ||
    typeof def.title !== "string" ||
    !Array.isArray(def.fields)
  ) {
    return null;
  }

  const fields = def.fields
    .map(parseFormField)
    .filter((field): field is FormField => field !== null);

  // Unknown fields ride along, so a save writes them back.
  const definition: FormDefinition = {
    ...def,
    table: def.table,
    title: def.title,
    columns: parseLayoutColumns(def.columns),
    fields,
  };
  delete definition.subforms;
  if (Array.isArray(def.subforms)) {
    definition.subforms = def.subforms
      .map(parseSubform)
      .filter((subform): subform is FormSubform => subform !== null);
  }
  return definition;
}

/**
 * A subform binds parent columns to child columns pairwise, so an entry whose
 * column lists are missing, empty, non-string or of different lengths is dropped
 * rather than repaired: a guessed binding would filter the child grid wrongly.
 */
function parseSubform(value: unknown): FormSubform | null {
  if (typeof value !== "object" || value === null) return null;

  const s = value as Record<string, unknown>;
  if (typeof s.relationship !== "string" || typeof s.childTable !== "string") return null;
  const parentColumns = parseColumnList(s.parentColumns);
  const childColumns = parseColumnList(s.childColumns);
  if (!parentColumns || !childColumns || parentColumns.length !== childColumns.length) return null;

  return {
    ...s,
    relationship: s.relationship,
    childTable: s.childTable,
    parentColumns,
    childColumns,
    label: typeof s.label === "string" ? s.label : s.childTable,
    mode: s.mode === "stacked" ? "stacked" : "grid",
  };
}

function parseColumnList(value: unknown): string[] | null {
  if (!Array.isArray(value) || value.length === 0) return null;
  return value.every((c): c is string => typeof c === "string") ? value : null;
}

function parseFormField(value: unknown): FormField | null {
  if (typeof value !== "object" || value === null) return null;

  const field = value as Record<string, unknown>;
  if (typeof field.column !== "string") return null;

  return {
    ...field,
    column: field.column,
    label: typeof field.label === "string" ? field.label : field.column,
    control: parseControl(field.control),
    readOnly: field.readOnly === true,
    required: field.required === true,
    include: field.include !== false,
  };
}

function parseLayoutColumns(value: unknown): number {
  if (typeof value !== "number" || !Number.isFinite(value)) return 1;
  return Math.min(MAX_LAYOUT_COLUMNS, Math.max(1, Math.trunc(value)));
}

function parseControl(value: unknown): FormControlType {
  return typeof value === "string" && FORM_CONTROLS.has(value as FormControlType)
    ? (value as FormControlType)
    : "text";
}
