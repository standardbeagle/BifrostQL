import { useCallback, useEffect, useMemo, useState } from 'react';
import { useDialogs } from '../lib/dialogs';
import { useReportUnsavedWork } from '../lib/unsaved-work';
import { reloadSchema, useSchemaReloaded } from '../lib/schema-reload';
import { useDesignStatus } from '../lib/design-status';
import {
  applyProfile, getProfiles, previewTools, saveProfile, validateProfile,
  type MetadataTable, type ProfileDefinition, type ProfileState, type ValidationProblem,
} from './metadata-bridge';
import {
  exposesExplore, findColumn, findTable, formToRules, parseRuleLines, rulesToForm,
  selectorNameProblem, updateColumn, updateTable, valueProblem, withExplore, type ProfileForm,
} from './rules';
import { diffRules, diffTools, type ToolDefinition, type ToolDiff } from './tool-diff';
import { serverSnippet } from './server-snippet';
import './metadata.css';

export interface MetadataPaneProps {
  /** Called after a profile is applied, so the shell can refresh its profile list and select it. */
  onApplied?: (profileName: string) => void;
}

interface Draft {
  name: string;
  label: string;
  form: ProfileForm;
  /** The profile as last saved; null for one never saved. */
  saved: ProfileDefinition | null;
}

const errorText = (reason: unknown) => (reason instanceof Error ? reason.message : String(reason));

const newDraft = (from?: ProfileDefinition, name = ''): Draft => ({
  name,
  // A copy keeps the original's rules but not its label: the profile picker lists profiles by
  // label, and the server refuses a second profile that shows the same one.
  label: from ? `${from.label || from.name} (copy)` : '',
  form: rulesToForm(from?.metadata ?? []),
  saved: null,
});

const draftOf = (profile: ProfileDefinition): Draft => ({
  name: profile.name,
  label: profile.label ?? '',
  form: rulesToForm(profile.metadata ?? []),
  saved: profile,
});

function definitionOf(draft: Draft): ProfileDefinition {
  return {
    name: draft.name.trim(),
    label: draft.label.trim() || null,
    modules: draft.saved?.modules ?? null,
    requireRole: draft.saved?.requireRole ?? null,
    allowWidening: draft.saved?.allowWidening ?? false,
    metadata: formToRules(draft.form),
  };
}

/** The draft with nothing hidden: what the assistant would see of the same tables without the hiding rules. */
function unhidden(form: ProfileForm): ProfileForm {
  return { ...form, tables: form.tables.map((t) => ({ ...t, hidden: false, columns: t.columns.map((c) => ({ ...c, hidden: false })) })) };
}

/** Problems the form can name before the server sees the rules (a value the grammar cannot carry). */
function formProblems(form: ProfileForm): string[] {
  const problems: string[] = [];
  for (const table of form.tables) {
    for (const [field, value] of [['title', table.title], ['label', table.label], ['description', table.description]] as const) {
      const problem = valueProblem(value);
      if (problem) problems.push(`${table.name} ${field}: ${problem}.`);
    }
    for (const column of table.columns) {
      for (const [field, value] of [['label', column.label], ['description', column.description]] as const) {
        const problem = valueProblem(value);
        if (problem) problems.push(`${table.name}.${column.name} ${field}: ${problem}.`);
      }
    }
  }
  return problems;
}

/**
 * The Metadata pane: author a named profile (a metadata overlay over the connected database),
 * validate it with the runtime's own loader, see the chat tools it gives the assistant, apply it,
 * and copy it for a BifrostQL.Host server. Profiles live in the user's own `.bifrost.json` file for
 * this database (LLM spec D7); applying never touches the database.
 */
export function MetadataPane({ onApplied }: MetadataPaneProps) {
  const { confirm, dialogs } = useDialogs();
  const [state, setState] = useState<ProfileState | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [tab, setTab] = useState<'tables' | 'rules'>('tables');
  const [rulesText, setRulesText] = useState('');
  const [selectedTable, setSelectedTable] = useState<string | null>(null);
  const [problems, setProblems] = useState<ValidationProblem[] | null>(null);
  const [localProblems, setLocalProblems] = useState<string[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [preview, setPreview] = useState<{ diff: ToolDiff[]; baseline: string } | null>(null);
  const [previewError, setPreviewError] = useState<string | null>(null);
  const [snippet, setSnippet] = useState<string | null>(null);

  const reload = useCallback(async () => {
    try {
      setState(await getProfiles());
      setLoadError(null);
    } catch (reason) {
      setLoadError(errorText(reason));
    }
  }, []);
  useEffect(() => { void reload(); }, [reload]);
  // A reload from any pane (the SQL pane after a CREATE TABLE) changes the tables listed here.
  useSchemaReloaded(useCallback(() => { void reload(); }, [reload]));
  const [reloadingSchema, setReloadingSchema] = useState(false);
  const reloadDatabaseSchema = async () => {
    setReloadingSchema(true);
    setError(null);
    try {
      const { tables } = await reloadSchema();
      setStatus(`Schema reloaded: ${tables} table${tables === 1 ? '' : 's'}.`);
    } catch (reason) {
      setError(`The schema could not be reloaded: ${errorText(reason)}`);
    } finally {
      setReloadingSchema(false);
    }
  };

  const rules = useMemo(() => (draft ? formToRules(draft.form) : []), [draft]);
  const dirty = !!draft && (draft.saved
    ? JSON.stringify(rules) !== JSON.stringify(draft.saved.metadata ?? []) || draft.label.trim() !== (draft.saved.label ?? '')
    : draft.name.trim() !== '' || rules.length > 0);
  useReportUnsavedWork('An unsaved metadata profile', dirty);
  const [status, setStatus] = useDesignStatus<string>(draft && [draft.name, draft.label, tab === 'rules' ? rulesText : rules.join('\n')]);

  const columnNames = useMemo(() => new Set((state?.tables ?? []).flatMap((t) => t.columns.map((c) => c.graphQlName))), [state]);

  const open = (next: Draft) => {
    setDraft(next);
    setTab('tables');
    setSelectedTable(null);
    setProblems(null);
    setLocalProblems([]);
    setPreview(null);
    setPreviewError(null);
    setSnippet(null);
    setError(null);
    setStatus(null);
  };

  const openSaved = async (profile: ProfileDefinition) => {
    if (dirty && !(await confirm({ title: 'Discard unsaved changes?', description: 'The profile you are editing has changes that are not saved.', confirmLabel: 'Discard', destructive: true }))) return;
    open(draftOf(profile));
  };
  const openNew = async (from?: ProfileDefinition) => {
    if (dirty && !(await confirm({ title: 'Discard unsaved changes?', description: 'The profile you are editing has changes that are not saved.', confirmLabel: 'Discard', destructive: true }))) return;
    open(newDraft(from, from ? `${from.name}-copy` : ''));
  };

  const setForm = (form: ProfileForm) => {
    setDraft((d) => (d ? { ...d, form } : d));
    setProblems(null);
  };

  const commitRulesText = () => {
    if (!draft) return;
    const form = rulesToForm(parseRuleLines(rulesText));
    setForm(form);
    setRulesText(formToRules(form).join('\n'));
  };

  const showTab = (next: 'tables' | 'rules') => {
    if (next === tab) return;
    if (next === 'tables') commitRulesText();
    else setRulesText(rules.join('\n'));
    setTab(next);
  };

  const refreshPreview = async (definition: ProfileDefinition, current: Draft) => {
    try {
      const appliedByName = !!current.saved && !!state?.applied.some((n) => n.toLowerCase() === current.saved!.name.toLowerCase());
      const [baselineTools, draftTools]: [ToolDefinition[], ToolDefinition[]] = await Promise.all([
        appliedByName
          ? previewTools({ profileName: current.saved!.name })
          : previewTools({ profile: { ...definition, metadata: formToRules(unhidden(current.form)) } }),
        previewTools({ profile: definition }),
      ]);
      setPreview({
        diff: diffTools(baselineTools, draftTools, columnNames),
        baseline: appliedByName ? 'the applied version of this profile' : 'this profile with nothing hidden',
      });
      setPreviewError(null);
    } catch (reason) {
      setPreview(null);
      setPreviewError(errorText(reason));
    }
  };

  /** Validates the draft; true when the runtime accepts it. */
  const validate = async (): Promise<boolean> => {
    if (!draft) return false;
    const local = formProblems(draft.form);
    setLocalProblems(local);
    if (local.length) { setProblems(null); return false; }
    const definition = definitionOf(draft);
    setBusy(true);
    setError(null);
    try {
      const found = await validateProfile(definition);
      setProblems(found);
      if (found.length === 0) {
        setStatus('The profile is valid.');
        await refreshPreview(definition, draft);
        return true;
      }
      setStatus(`${found.length} problem${found.length === 1 ? '' : 's'} found.`);
      return false;
    } catch (reason) {
      setError(errorText(reason));
      return false;
    } finally {
      setBusy(false);
    }
  };

  const save = async (): Promise<ProfileDefinition | null> => {
    if (!draft || !(await validate())) return null;
    const definition = definitionOf(draft);
    setBusy(true);
    try {
      await saveProfile(definition);
      setDraft((d) => (d ? { ...d, name: definition.name, saved: definition } : d));
      await reload();
      setStatus(`Saved "${definition.label ?? definition.name}".`);
      return definition;
    } catch (reason) {
      setError(errorText(reason));
      return null;
    } finally {
      setBusy(false);
    }
  };

  const apply = async () => {
    if (!draft) return;
    const before = draft.saved?.metadata ?? [];
    const { added, removed } = diffRules(before, rules);
    const changes = [
      added.length ? `Adds ${added.length} rule${added.length === 1 ? '' : 's'}: ${added.join(' | ')}.` : '',
      removed.length ? `Removes ${removed.length} rule${removed.length === 1 ? '' : 's'}: ${removed.join(' | ')}.` : '',
    ].filter(Boolean).join(' ');
    const ok = await confirm({
      title: 'Apply this profile?',
      description: `${changes || 'No rule changes since the last save.'} Every pane using this profile reloads its schema. The database is not changed.`,
      confirmLabel: 'Apply',
    });
    if (!ok) return;
    const saved = await save();
    if (!saved) return;
    setBusy(true);
    try {
      await applyProfile(saved.name);
      await reload();
      setStatus(`Applied "${saved.label ?? saved.name}". The profile picker offers it, and every pane under it reads the new rules.`);
      onApplied?.(saved.name);
    } catch (reason) {
      setError(errorText(reason));
    } finally {
      setBusy(false);
    }
  };

  const copyForServer = async () => {
    if (!draft) return;
    const text = serverSnippet(definitionOf(draft));
    setSnippet(text);
    try {
      await navigator.clipboard.writeText(text);
      setStatus('The BifrostQL.Host settings are on the clipboard.');
    } catch {
      setStatus('Copy the BifrostQL.Host settings from the box below.');
    }
  };

  if (loadError) {
    return <div className="bifrost-metadata-pane bifrost-split"><div className="bifrost-metadata-pane__main bifrost-split__main">
      <p role="alert" className="bifrost-pane-error">Profiles could not be read: {loadError}</p>
      <button type="button" className="bifrost-btn" onClick={() => void reload()}>Try again</button>
    </div></div>;
  }

  const tables = state?.tables ?? [];
  const selected = tables.find((t) => `${t.schema}.${t.name}` === selectedTable) ?? null;

  return <div className="bifrost-metadata-pane bifrost-split">
    {dialogs}
    <nav aria-label="Metadata profiles" className="bifrost-pane-sidebar bifrost-split__side">
      <h2>Profiles</h2>
      <button type="button" className="bifrost-btn bifrost-btn--primary" onClick={() => void openNew()}>New profile</button>
      {!state && <p className="bifrost-pane-empty">Loading…</p>}
      {state && state.profiles.length === 0 && <p className="bifrost-pane-empty">No profiles of your own yet.</p>}
      {state?.profiles.map((profile) => (
        <button type="button" key={profile.name} className="bifrost-pane-sidebar__item"
          aria-pressed={draft?.saved?.name === profile.name} onClick={() => void openSaved(profile)}>
          {profile.label || profile.name}
        </button>
      ))}
      {state && state.bundled.length > 0 && <>
        <h2>Ships with this database</h2>
        {state.bundled.map((profile) => (
          <button type="button" key={profile.name} className="bifrost-pane-sidebar__item" onClick={() => void openNew(profile)}>
            Copy {profile.label || profile.name}
          </button>
        ))}
      </>}
      <h2>Database</h2>
      <button type="button" className="bifrost-btn" disabled={reloadingSchema} onClick={() => void reloadDatabaseSchema()}
        title="Reads the database's tables and columns again, so tables made or changed since you connected are listed.">
        {reloadingSchema ? 'Reloading…' : 'Reload schema'}
      </button>
    </nav>
    <div className="bifrost-metadata-pane__main bifrost-split__main">
      {error && <p role="alert" className="bifrost-pane-error">{error}</p>}
      <p role="status" className="bifrost-metadata-pane__status">{status}</p>
      {!draft ? (
        <p className="bifrost-pane-empty">Choose a profile, or make one with New profile. A profile is a named shape of this database: the tables and columns it shows, their labels, and what the assistant can see.</p>
      ) : (
        <form aria-label="Profile editor" className="bifrost-metadata-editor" onSubmit={(e) => { e.preventDefault(); void validate(); }}>
          <div className="bifrost-pane-toolbar">
            <label>Profile name
              <input value={draft.name} readOnly={!!draft.saved} aria-describedby="bifrost-metadata-name-hint"
                onChange={(e) => setDraft({ ...draft, name: e.target.value })} />
            </label>
            <label>Label <input value={draft.label} onChange={(e) => setDraft({ ...draft, label: e.target.value })} /></label>
          </div>
          <p id="bifrost-metadata-name-hint" className="bifrost-pane-hint">
            {draft.saved ? 'A saved profile keeps its name.' : 'Letters, digits, - and _. The label is what the profile picker shows.'}
          </p>
          <div className="bifrost-pane-toolbar">
            <button type="submit" className="bifrost-btn" disabled={busy}>Validate</button>
            <button type="button" className="bifrost-btn" disabled={busy} onClick={() => void save()}>Save</button>
            <button type="button" className="bifrost-btn bifrost-btn--primary" disabled={busy} onClick={() => void apply()}>Apply</button>
            <button type="button" className="bifrost-btn" onClick={() => void copyForServer()}>Copy for server</button>
          </div>
          {(localProblems.length > 0 || (problems && problems.length > 0)) && (
            <div role="alert" className="bifrost-metadata-problems">
              <h3>Problems</h3>
              <ul>
                {localProblems.map((p) => <li key={p}>{p}</li>)}
                {problems?.map((p, i) => (
                  <li key={i}>
                    {p.ruleIndex !== null && <><strong>Rule {p.ruleIndex + 1}</strong> <code>{rules[p.ruleIndex]}</code>: </>}
                    {p.message}
                  </li>
                ))}
              </ul>
            </div>
          )}
          {snippet && <label className="bifrost-metadata-snippet">BifrostQL.Host settings (appsettings.json)
            <textarea readOnly value={snippet} rows={Math.min(16, snippet.split('\n').length)} />
          </label>}
          <div className="bifrost-metadata-tabs" role="tablist" aria-label="Profile view"
            onKeyDown={(e) => {
              // One Tab stop; the arrow keys move between the two tabs, as a tab list does.
              if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(e.key)) return;
              e.preventDefault();
              const next = tab === 'tables' ? 'rules' : 'tables';
              showTab(e.key === 'Home' ? 'tables' : e.key === 'End' ? 'rules' : next);
              document.getElementById(`bifrost-metadata-tab-${e.key === 'Home' ? 'tables' : e.key === 'End' ? 'rules' : next}`)?.focus();
            }}>
            <button type="button" role="tab" id="bifrost-metadata-tab-tables" aria-controls="bifrost-metadata-panel"
              aria-selected={tab === 'tables'} tabIndex={tab === 'tables' ? 0 : -1}
              onClick={() => showTab('tables')}>Tables</button>
            <button type="button" role="tab" id="bifrost-metadata-tab-rules" aria-controls="bifrost-metadata-panel"
              aria-selected={tab === 'rules'} tabIndex={tab === 'rules' ? 0 : -1}
              onClick={() => showTab('rules')}>Rules</button>
          </div>
          <div id="bifrost-metadata-panel" role="tabpanel" aria-labelledby={`bifrost-metadata-tab-${tab}`} className="bifrost-metadata-panel">
            {tab === 'rules' ? (
              <label className="bifrost-metadata-rules">Rules, one per line
                <textarea value={rulesText} spellCheck={false} rows={Math.max(6, rulesText.split('\n').length + 1)}
                  onChange={(e) => setRulesText(e.target.value)} onBlur={commitRulesText} />
              </label>
            ) : (
              <TablesEditor tables={tables} form={draft.form} onChange={setForm} selected={selected}
                onSelect={(t) => setSelectedTable(`${t.schema}.${t.name}`)} />
            )}
          </div>
        </form>
      )}
    </div>
    {draft && (
      <section aria-labelledby="bifrost-metadata-assistant-heading" className="bifrost-metadata-assistant bifrost-split__side bifrost-split__side--end">
        <h2 id="bifrost-metadata-assistant-heading">What the assistant sees</h2>
        <button type="button" className="bifrost-btn" disabled={busy} onClick={() => void validate()}>Refresh preview</button>
        {previewError && <p className="bifrost-pane-error">{previewError}</p>}
        {!preview && !previewError && <p className="bifrost-pane-hint">Validate the profile to see the chat tools it gives the assistant.</p>}
        {preview && <ToolPreview diff={preview.diff} baseline={preview.baseline} />}
      </section>
    )}
  </div>;
}

/**
 * What the profile editor calls a table: its database name, qualified with its
 * schema only when another schema has a table of the same name. Two
 * `Customer` rows (dbo and sales) both read "Visible: Customer" to a screen
 * reader and on screen (H-25).
 */
export function metadataTableName(table: MetadataTable, tables: readonly MetadataTable[]): string {
  const shared = tables.some((other) => other !== table && other.name.toLowerCase() === table.name.toLowerCase());
  return shared && table.schema ? `${table.schema}.${table.name}` : table.name;
}

function TablesEditor({ tables, form, onChange, selected, onSelect }: {
  tables: MetadataTable[];
  form: ProfileForm;
  onChange: (form: ProfileForm) => void;
  selected: MetadataTable | null;
  onSelect: (table: MetadataTable) => void;
}) {
  if (tables.length === 0) return <p className="bifrost-pane-empty">This database has no tables.</p>;
  return <>
    <table className="bifrost-metadata-grid">
      <caption>Tables</caption>
      <thead><tr><th scope="col">Table</th><th scope="col">Visible</th><th scope="col">Expose to assistant</th><th scope="col"><span className="bifrost-sr-only">Columns</span></th></tr></thead>
      <tbody>
        {tables.map((table) => {
          const entry = findTable(form, table.schema, table.name);
          const unsupported = selectorNameProblem(table.name);
          const shown = metadataTableName(table, tables);
          return <tr key={`${table.schema}.${table.name}`} aria-current={selected === table ? 'true' : undefined}>
            <th scope="row">{shown}{entry?.title ? <span className="bifrost-metadata-sub"> ({entry.title})</span> : null}</th>
            <td><input type="checkbox" role="switch" aria-label={`Visible: ${shown}`} disabled={!!unsupported}
              title={unsupported ? `This name ${unsupported}, so a rule cannot name it.` : undefined}
              checked={!entry?.hidden}
              onChange={(e) => onChange(updateTable(form, table.schema, table.name, (t) => ({ ...t, hidden: !e.target.checked })))} /></td>
            <td><input type="checkbox" role="switch" aria-label={`Expose to assistant: ${shown}`} disabled={!!unsupported}
              checked={exposesExplore(entry?.chatConnector ?? '')}
              onChange={(e) => onChange(updateTable(form, table.schema, table.name, (t) => ({ ...t, chatConnector: withExplore(t.chatConnector, e.target.checked) })))} /></td>
            <td><button type="button" className="bifrost-btn" disabled={!!unsupported} aria-label={`Edit ${shown}`} onClick={() => onSelect(table)}>Edit</button></td>
          </tr>;
        })}
      </tbody>
    </table>
    {selected && <TableDetail table={selected} shown={metadataTableName(selected, tables)} form={form} onChange={onChange} />}
  </>;
}

function TableDetail({ table, shown, form, onChange }: { table: MetadataTable; shown: string; form: ProfileForm; onChange: (form: ProfileForm) => void }) {
  const entry = findTable(form, table.schema, table.name);
  const setTable = (change: Partial<{ title: string; label: string; description: string; softDelete: string }>) =>
    onChange(updateTable(form, table.schema, table.name, (t) => ({ ...t, ...change })));
  const oneLine = (value: string) => value.replace(/[\r\n]+/g, ' ');
  return <fieldset className="bifrost-metadata-detail">
    <legend>{shown}{entry?.title ? <span className="bifrost-metadata-sub"> ({entry.title})</span> : null}</legend>
    <div className="bifrost-pane-toolbar">
      <label>Table title <input value={entry?.title ?? ''} onChange={(e) => setTable({ title: oneLine(e.target.value) })} /></label>
      <label>Column that labels a row <input value={entry?.label ?? ''} onChange={(e) => setTable({ label: oneLine(e.target.value) })} /></label>
      <label className="bifrost-metadata-wide">Table description <input value={entry?.description ?? ''} onChange={(e) => setTable({ description: oneLine(e.target.value) })} /></label>
      <label>Soft-delete column
        <select value={entry?.softDelete ?? ''} onChange={(e) => setTable({ softDelete: e.target.value })}>
          <option value="">None</option>
          {table.columns.filter((c) => !c.isKey && !selectorNameProblem(c.name)).map((c) => <option key={c.name} value={c.name}>{c.name}</option>)}
        </select>
      </label>
    </div>
    <table className="bifrost-metadata-grid">
      <caption>Columns of {shown}</caption>
      <thead><tr><th scope="col">Column</th><th scope="col">Visible</th><th scope="col">Label</th><th scope="col">Description</th></tr></thead>
      <tbody>
        {table.columns.map((column) => {
          const col = findColumn(entry, column.name);
          const unsupported = selectorNameProblem(column.name);
          const set = (change: Partial<{ hidden: boolean; label: string; description: string }>) =>
            onChange(updateColumn(form, table.schema, table.name, column.name, (c) => ({ ...c, ...change })));
          return <tr key={column.name}>
            <th scope="row">{column.name} <span className="bifrost-metadata-sub">{column.dataType}{column.isKey ? ', key' : ''}</span></th>
            <td><input type="checkbox" role="switch" aria-label={`Visible: ${shown}.${column.name}`} disabled={!!unsupported}
              checked={!col?.hidden} onChange={(e) => set({ hidden: !e.target.checked })} /></td>
            <td><input aria-label={`Label: ${shown}.${column.name}`} disabled={!!unsupported} value={col?.label ?? ''}
              onChange={(e) => set({ label: oneLine(e.target.value) })} /></td>
            <td><input aria-label={`Description: ${shown}.${column.name}`} disabled={!!unsupported} value={col?.description ?? ''}
              onChange={(e) => set({ description: oneLine(e.target.value) })} /></td>
          </tr>;
        })}
      </tbody>
    </table>
  </fieldset>;
}

const STATUS_TEXT = { added: 'new', removed: 'removed', same: '' } as const;

/** The draft's tools, each column marked against the baseline; a removed column is struck through in red. */
export function ToolPreview({ diff, baseline }: { diff: ToolDiff[]; baseline: string }) {
  if (diff.length === 0) return <p className="bifrost-pane-hint">No chat tools: switch on Expose to assistant for a table.</p>;
  return <>
    <p className="bifrost-pane-hint">Compared with {baseline}.</p>
    <ul className="bifrost-metadata-tools">
      {diff.map((tool) => (
        <li key={tool.name} className={`bifrost-metadata-tool bifrost-metadata-tool--${tool.status}`}>
          <code>{tool.name}</code>{tool.status !== 'same' && <span className="bifrost-metadata-badge"> {STATUS_TEXT[tool.status]}</span>}
          <p className="bifrost-metadata-tool__description">{tool.description}</p>
          {tool.columns.length > 0 && <ul aria-label={`Columns of ${tool.name}`} className="bifrost-metadata-columns">
            {tool.columns.map((column) => (
              <li key={column.name} className={`bifrost-metadata-column bifrost-metadata-column--${column.status}`}>
                {column.status === 'removed'
                  ? <del>{column.name}<span className="bifrost-sr-only"> (removed)</span></del>
                  : column.status === 'added'
                    ? <ins>{column.name}<span className="bifrost-sr-only"> (new)</span></ins>
                    : column.name}
              </li>
            ))}
          </ul>}
        </li>
      ))}
    </ul>
  </>;
}
