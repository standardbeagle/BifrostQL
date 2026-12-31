import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import CodeMirror, { type ReactCodeMirrorRef } from '@uiw/react-codemirror';
import { EditorView, keymap } from '@codemirror/view';
import { Prec } from '@codemirror/state';
import { sql } from '@codemirror/lang-sql';
import { HighlightStyle, syntaxHighlighting } from '@codemirror/language';
import { closeCompletion } from '@codemirror/autocomplete';
import { tags } from '@lezer/highlight';
import { notifyRowsChanged } from '@standardbeagle/edit-db';
import { BridgeError, bridgeErrorText } from './lib/native-bridge';
import { execSqlScript, isSqlBridgeAvailable, type SqlResult, type UncommittedTransaction } from './lib/sql-bridge';
import { usePanelSize } from './hooks/usePanelSize';
import { useResolvedTheme } from './hooks/useTheme';
import { getBuilderSchema, type BuilderSchema } from './lib/builder-bridge';
import { createSqlLanguageSupport } from './lib/sql-completion';
import { dialectForProvider } from './lib/sql-dialect';
import { splitSqlStatements } from './lib/sql-statements';
import { errorBufferLocation, runSqlStatements, type StatementOutcome } from './lib/sql-runner';
import { historyLabel, loadSqlHistory, recordSqlStatement, type SqlHistoryEntry } from './lib/sql-history';
import { ResultGrid } from './ResultGrid';
import { rowCount } from './lib/plural';
import { useReportUnsavedWork } from './lib/unsaved-work';
import type { Provider } from './connection/types';
import { PlanDialog, type PlanTarget } from './dba/plan/PlanDialog';
import { isSchemaChangingStatement, reloadSchema, useSchemaGeneration, useSchemaReloaded } from './lib/schema-reload';

/**
 * Raw SQL console backed by the Photino `exec-sql-script` bridge. Runs SQL against the host's
 * active connection (no GraphQL, no HTTP) with a CodeMirror 6 editor: dialect-correct
 * highlighting, schema-aware autocomplete (tables after FROM, columns after alias-dot),
 * and whole-buffer / selection execution split into per-statement result blocks. One Run is
 * one database session, which ends with the run.
 *
 * Full DML/DDL is intentionally allowed — this is a desktop-bridge-only, local-user
 * surface with no server-side arbitrary-SQL path. Non-query statements report an
 * affected-row count; errors are pinned to the failing statement.
 *
 * Only functional inside the desktop shell; in a plain browser the bridge is absent and
 * the console shows an explanatory notice instead of the editor.
 */

interface SqlConsoleProps {
  /**
   * Active connection provider, used to pick the SQL dialect for highlighting,
   * completion, and statement splitting. When the connection provider is not yet known
   * SQLite is used as a neutral parsing default — all four supported dialects delimit
   * statements with `;`, and completion still resolves against the fetched schema.
   */
  provider?: Provider;
}

// The editor's look mapped onto the shell's palette tokens, so it follows the light
// or dark theme with the surrounding chrome. Every colour is a var(--token); only
// CodeMirror's `dark` flag (which picks its built-in defaults for anything not
// styled here) has to be told which theme is on screen, so there is one per theme.
const sqlEditorStyles = {
  '&': {
    color: 'var(--text-primary)',
    backgroundColor: 'var(--void-surface)',
    fontSize: '13px',
    height: '100%',
    borderRadius: '6px',
    border: '1px solid var(--void-border)',
  },
  '.cm-content': {
    fontFamily: 'var(--font-mono, ui-monospace, monospace)',
    caretColor: 'var(--text-bright)',
  },
  '.cm-cursor, .cm-dropCursor': { borderLeftColor: 'var(--text-bright)' },
  '.cm-gutters': {
    backgroundColor: 'var(--void)',
    color: 'var(--text-muted)',
    border: 'none',
  },
  '.cm-activeLine': { backgroundColor: 'var(--void-highlight)' },
  '.cm-activeLineGutter': { backgroundColor: 'var(--void-highlight)' },
  '&.cm-focused > .cm-scroller > .cm-selectionLayer .cm-selectionBackground, .cm-selectionBackground, .cm-content ::selection':
    { backgroundColor: 'var(--void-elevated)' },
  '.cm-tooltip': {
    backgroundColor: 'var(--void-elevated)',
    border: '1px solid var(--void-border)',
    color: 'var(--text-primary)',
  },
  '.cm-tooltip-autocomplete ul li[aria-selected]': {
    backgroundColor: 'var(--accent-action-fill)',
    color: 'var(--text-on-fill)',
  },
};
export const sqlEditorThemes = {
  dark: EditorView.theme(sqlEditorStyles, { dark: true }),
  light: EditorView.theme(sqlEditorStyles, { dark: false }),
} as const;

/**
 * Token colours for the editor. Without one, basicSetup falls back to
 * CodeMirror's default style, drawn for a light page: keywords 1.49:1, numbers
 * 2.10:1, comments 2.22:1 on the dark editor surface (UI-036). Each --syntax-*
 * token (app.css) is at least 4.5:1 on --void-surface in both themes. `tags` must be the same
 * @lezer/highlight instance lang-sql tags its tokens with (the lockfile pins
 * both to one version), or no rule matches.
 */
export const sqlHighlightStyle = HighlightStyle.define([
  { tag: [tags.keyword, tags.operatorKeyword, tags.modifier], color: 'var(--syntax-keyword)' },
  { tag: [tags.string, tags.special(tags.string)], color: 'var(--syntax-string)' },
  { tag: [tags.number, tags.bool, tags.null], color: 'var(--syntax-number)' },
  { tag: [tags.lineComment, tags.blockComment, tags.comment], color: 'var(--syntax-comment)', fontStyle: 'italic' },
  { tag: [tags.typeName, tags.standard(tags.name)], color: 'var(--syntax-type)' },
  { tag: [tags.operator, tags.punctuation, tags.bracket], color: 'var(--syntax-punctuation)' },
  { tag: [tags.special(tags.name), tags.quote], color: 'var(--syntax-special)' },
]);

const TRANSACTION_NOTICE: Record<Exclude<UncommittedTransaction, 'none'>, string> = {
  rolledBack: 'The transaction was not committed when the run ended, so it was rolled back. None of its changes were saved.',
  unknown: 'The app could not check for an open transaction when the run ended. If there was one, the database rolls it back.',
};
const RUN_TIMED_OUT = 'The run took too long and was stopped. Statements that finished keep their changes, except in a transaction that was not committed: it is rolled back.';

/** The editor's accessible name: CodeMirror's content element has none of its own. */
const sqlEditorLabel = EditorView.contentAttributes.of({ 'aria-label': 'SQL editor' });

export function SqlConsole({ provider }: SqlConsoleProps) {
  // SQLite is the neutral parsing default until the connection provider is known.
  const activeProvider: Provider = provider ?? 'sqlite';
  const theme = useResolvedTheme();
  const editorHeight = usePanelSize({ key: 'sql-editor-height', initial: 240, min: 140, max: 700, axis: 'y' });
  const bridgeAvailable = isSqlBridgeAvailable();

  const cmRef = useRef<ReactCodeMirrorRef>(null);
  const [value, setValue] = useState('');
  // The console has no Save: text in the editor is the work a Disconnect drops.
  useReportUnsavedWork('SQL console text', value.trim().length > 0);
  const [schema, setSchema] = useState<BuilderSchema | null>(null);
  const [outcomes, setOutcomes] = useState<StatementOutcome[]>([]);
  // The buffer the outcomes ran from, so an error's offset reads as a line and column.
  const [ranSource, setRanSource] = useState('');
  const [skippedCount, setSkippedCount] = useState(0);
  const [transaction, setTransaction] = useState<UncommittedTransaction>('none');
  const [runError, setRunError] = useState<string | null>(null);
  const [running, setRunning] = useState(false);
  // Run on an empty buffer says what to do (R2-23 sibling: Run was disabled
  // with no word on why).
  const [emptyRun, setEmptyRun] = useState(false);
  // Statements already run (lib/sql-history, newest first), offered back by the
  // History picker. Re-read after each run.
  const [history, setHistory] = useState<SqlHistoryEntry[]>(() => loadSqlHistory());

  // Changes after every schema reload (this pane's or another's), so completion offers the new tables.
  const schemaGeneration = useSchemaGeneration();
  // A CREATE/ALTER/DROP/RENAME ran since the last reload: every other pane holds the old schema.
  const [schemaStale, setSchemaStale] = useState(false);
  const [reloading, setReloading] = useState(false);
  const [reloadStatus, setReloadStatus] = useState<{ ok: boolean; text: string } | null>(null);
  useSchemaReloaded(useCallback(() => setSchemaStale(false), []));

  // Fetch the active connection's schema for completion, again after each reload. A failure
  // here only disables autocomplete — the console still runs SQL — so it is not surfaced as an
  // error; the editor simply falls back to keyword-only completion.
  useEffect(() => {
    if (!bridgeAvailable) return;
    let cancelled = false;
    getBuilderSchema()
      .then((s) => !cancelled && setSchema(s))
      .catch(() => {
        /* completion is best-effort; execution does not depend on the schema */
      });
    return () => {
      cancelled = true;
    };
  }, [bridgeAvailable, schemaGeneration]);

  const reload = useCallback(async () => {
    setReloading(true);
    setReloadStatus(null);
    try {
      const { tables } = await reloadSchema();
      setReloadStatus({ ok: true, text: `Schema reloaded: ${tables} table${tables === 1 ? '' : 's'}.` });
    } catch (err) {
      setReloadStatus({ ok: false, text: `The schema could not be reloaded: ${bridgeErrorText(err)}` });
    } finally {
      setReloading(false);
    }
  }, []);

  // `run` is rebuilt on each relevant change; the editor keymap reaches it through a ref
  // so the Mod-Enter binding always calls the latest closure without reconfiguring the
  // editor's extensions on every keystroke.
  const runRef = useRef<() => void>(() => {});
  const [planTarget, setPlanTarget] = useState<PlanTarget | null>(null);
  const [explainHint, setExplainHint] = useState<string | null>(null);

  const run = useCallback(async () => {
    const view = cmRef.current?.view;
    if (!view || running) return;
    // Ctrl+Enter from inside an open completion list ran the query and left
    // the list floating over the results.
    closeCompletion(view);
    // Selection-execute: run only the selection when there is one, else the whole buffer.
    const sel = view.state.selection.main;
    const source = sel.empty
      ? view.state.doc.toString()
      : view.state.sliceDoc(sel.from, sel.to);

    // Offsets are reported against the whole buffer, not the selection.
    const statements = splitSqlStatements(source, activeProvider, sel.empty ? 0 : sel.from);
    if (statements.length === 0) {
      setEmptyRun(true);
      view.focus();
      return;
    }
    setEmptyRun(false);

    setRunning(true);
    setRunError(null);
    // With no answer from the host, which statements ran is not known: all are offered back.
    let ran = statements;
    let wrote = true;
    try {
      const batch = await runSqlStatements(statements, (sent) => execSqlScript(sent));
      setRanSource(view.state.doc.toString());
      setOutcomes(batch.outcomes);
      setSkippedCount(batch.skipped.length);
      setTransaction(batch.transaction);
      if (batch.outcomes.some((outcome) => !outcome.error && isSchemaChangingStatement(outcome.statement.text))) {
        setSchemaStale(true);
        setReloadStatus(null);
      }
      ran = batch.outcomes.map((outcome) => outcome.statement);
      wrote = batch.outcomes.some(({ result }) => result !== undefined && (result.columns.length === 0 || result.rowsAffected > 0));
    } catch (err) {
      // A throw here is a bridge-level failure (transport/timeout), not a per-statement
      // SQL error — those come back from runSqlStatements as outcomes.
      setOutcomes([]);
      setSkippedCount(0);
      setTransaction('none');
      setRunError(err instanceof BridgeError && err.kind === 'timeout' ? `${RUN_TIMED_OUT}\n${err.message}` : bridgeErrorText(err));
    } finally {
      let recorded = history;
      for (const statement of ran) recorded = recordSqlStatement(statement.text);
      setHistory(recorded);
      setRunning(false);
      // The data editor in the next pane still shows the rows it read before.
      if (wrote) notifyRowsChanged();
    }
  }, [running, activeProvider, history]);
  // Committed in an effect rather than assigned during render: a render can be
  // thrown away or replayed under concurrent rendering, and mutating a ref on
  // the way through makes that a side effect on state nobody rolled back.
  useEffect(() => {
    runRef.current = run;
  }, [run]);

  const extensions = useMemo(() => {
    const language = schema
      ? createSqlLanguageSupport(activeProvider, schema)
      : sql({ dialect: dialectForProvider(activeProvider), upperCaseKeywords: true });
    const runKeymap = Prec.highest(
      keymap.of([
        {
          key: 'Mod-Enter',
          preventDefault: true,
          run: () => {
            runRef.current();
            return true;
          },
        },
      ]),
    );
    return [language, sqlEditorThemes[theme], syntaxHighlighting(sqlHighlightStyle), sqlEditorLabel, runKeymap, EditorView.lineWrapping];
  }, [activeProvider, schema, theme]);

  if (!bridgeAvailable) {
    return (
      <div className="sql-console sql-console--unavailable">
        The raw SQL console is only available in the BifrostQL desktop app.
      </div>
    );
  }

  const canRun = !running;

  // Explain: the selection, or the buffer, must be exactly one statement.
  const explain = (mode: 'estimated' | 'actual') => {
    const view = cmRef.current?.view;
    if (!view) return;
    const sel = view.state.selection.main;
    const source = sel.empty ? view.state.doc.toString() : view.state.sliceDoc(sel.from, sel.to);
    const statements = splitSqlStatements(source, activeProvider, 0);
    if (statements.length !== 1) {
      setExplainHint(statements.length === 0
        ? 'Type a statement to explain, then press Explain.'
        : 'Explain one statement at a time: select the statement you want to explain.');
      view.focus();
      return;
    }
    setExplainHint(null);
    setPlanTarget({ statement: statements[0].text, mode });
  };

  return (
    <div className="sql-console">
      <div className="sql-console__editor" style={{ height: editorHeight.size }}>
        <CodeMirror
          ref={cmRef}
          value={value}
          onChange={(next) => { setValue(next); setEmptyRun(false); setExplainHint(null); }}
          extensions={extensions}
          theme="none"
          height="100%"
          basicSetup={{ lineNumbers: true, autocompletion: true, highlightActiveLine: true }}
          placeholder="SELECT * FROM …   (Ctrl+Enter to run; select text to run only the selection)"
        />
      </div>
      <div
        {...editorHeight.separatorProps}
        aria-label="Resize SQL editor"
        className="bifrost-resize-handle bifrost-resize-handle--row"
      />

      <div className="sql-console__toolbar">
        <button
          type="button"
          className="bifrost-btn bifrost-btn--primary"
          onClick={() => void run()}
          disabled={!canRun}
        >
          {running ? 'Running…' : 'Run (Ctrl+Enter)'}
        </button>
        <button type="button" className="bifrost-btn" onClick={() => explain('estimated')} title="Shows the plan the database would use, without running the statement.">
          Explain
        </button>
        <button type="button" className="bifrost-btn" onClick={() => explain('actual')} title="Runs the statement and shows the plan it used. A statement that changes data asks first and is rolled back.">
          Explain (run)
        </button>
        <span className="sql-console__hint" role="status">
          {explainHint ?? (emptyRun
            ? 'Type a SQL statement to run, then press Run or Ctrl+Enter.'
            : 'Runs the selection if any, otherwise the whole buffer.')}
        </span>
        <button
          type="button"
          className="bifrost-btn"
          onClick={() => void reload()}
          disabled={reloading}
          title="Reads the database's tables and columns again, so every pane sees tables made or changed here."
        >
          {reloading ? 'Reloading…' : 'Reload schema'}
        </button>
        <label className="sql-console__history">
          History
          <select
            aria-label="Run a previous statement again: put it in the editor"
            value=""
            disabled={history.length === 0}
            onChange={(e) => {
              const entry = history[Number(e.target.value)];
              if (entry) setValue(entry.sql);
            }}
          >
            <option value="">{history.length === 0 ? 'No statements run yet' : 'Recent statements…'}</option>
            {history.map((entry, i) => (
              <option key={`${entry.executedAt}-${i}`} value={i} title={entry.sql}>
                {historyLabel(entry.sql)}
              </option>
            ))}
          </select>
        </label>
      </div>

      <PlanDialog target={planTarget} onClose={() => setPlanTarget(null)} />

      {schemaStale && !reloading && (
        <div className="sql-console__schema-notice" role="status">
          <span>The schema changed. The other panes still show the tables as they were when you connected.</span>
          <button type="button" className="bifrost-btn bifrost-btn--primary" onClick={() => void reload()}>
            Reload schema
          </button>
        </div>
      )}
      {reloadStatus && (
        <div className={reloadStatus.ok ? 'sql-console__schema-notice' : 'sql-console__error'} role={reloadStatus.ok ? 'status' : 'alert'}>
          {reloadStatus.text}
        </div>
      )}

      {runError && (
        <div className="sql-console__error" role="alert">
          {runError}
        </div>
      )}

      <div className="sql-console__results">
        {outcomes.map((outcome, i) => (
          <StatementResult key={i} index={i} outcome={outcome} source={ranSource} />
        ))}
        {skippedCount > 0 && (
          <div className="sql-console__statement sql-console__statement--skipped" role="status">
            Stopped at the error: {skippedCount === 1 ? '1 later statement was' : `${skippedCount} later statements were`} not run.
          </div>
        )}
        {transaction !== 'none' && (
          <div className="sql-console__error" role="alert">
            {TRANSACTION_NOTICE[transaction]}
          </div>
        )}
      </div>
    </div>
  );
}

/** One result block per executed statement: a grid, an affected-row count, or an error. */
function StatementResult({ index, outcome, source }: { index: number; outcome: StatementOutcome; source: string }) {
  const label = `Statement ${index + 1}`;
  const time = ` · ${outcome.elapsedMs} ms`;

  if (outcome.error) {
    const at = errorBufferLocation(source, outcome.statement, outcome.errorLocation);
    return (
      <div className="sql-console__statement sql-console__statement--error">
        <div className="sql-console__statement-head">
          {label} · error at line {at.line}
          {at.column !== undefined && `, column ${at.column}`}
          {time}
        </div>
        <div className="sql-console__error" role="alert">
          {/* A plain lead, then the database's own words: "42501: permission
              denied for table customers" alone left the reader to decode it. */}
          {outcome.errorSummary && <p className="sql-console__error-summary">{outcome.errorSummary}</p>}
          {outcome.error}
        </div>
      </div>
    );
  }

  const result = outcome.result as SqlResult;
  const isQuery = result.columns.length > 0;
  return (
    <div className="sql-console__statement">
      <div className="sql-console__statement-head">
        {label} · {summarize(result)}
        {time}
      </div>
      {isQuery && <ResultGrid columns={result.columns} rows={result.rows} label={label} />}
    </div>
  );
}

export function summarize(result: SqlResult): string {
  // A driver reports -1 for a statement that changes no rows by count (SQL
  // Server and Postgres DDL): "-1 rows affected" read as a failure.
  if (result.columns.length === 0) return result.rowsAffected < 0 ? 'Statement completed' : `${rowCount(result.rowsAffected)} affected`;
  // The bridge stops reading at its row cap and says so, but it cannot know the
  // full count without running the query again. Say what was cut and how to
  // see the rest, instead of a bare "(truncated)" (UI-037).
  if (result.truncated) {
    return `${rowCount(result.rows.length)}: the first ${result.rows.length.toLocaleString()} only, the result has more. Add WHERE or LIMIT/TOP to narrow it`;
  }
  return rowCount(result.rows.length);
}
