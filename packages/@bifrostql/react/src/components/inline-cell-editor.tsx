import type { CSSProperties, KeyboardEvent, ReactElement } from 'react';
import type {
  ColumnConfig,
  EditorType,
} from '../hooks/use-bifrost-table.types';

/**
 * Pick the editor for a column: the column's `editorType` when set, else the
 * runtime type of the row's stored value. A number edits as a number and a
 * boolean as a checkbox, so the value written back keeps the column's type
 * instead of becoming the display string ("Yes", "42", a locale date).
 */
export function resolveEditorType(
  column: ColumnConfig,
  originalValue: unknown,
): EditorType {
  if (column.editorType) return column.editorType;
  if (typeof originalValue === 'boolean') return 'checkbox';
  if (typeof originalValue === 'number') return 'number';
  return 'text';
}

/**
 * Turn an input's text back into the column's value. An empty number field
 * is `null` (cleared), never `0` or `""`. A select maps back to the option's
 * own value so a numeric option stays a number.
 */
export function parseEditorInput(
  editorType: EditorType,
  text: string,
  column: ColumnConfig,
): unknown {
  switch (editorType) {
    case 'number': {
      const trimmed = text.trim();
      if (trimmed === '') return null;
      // A double holds about 15 significant digits. Past that, decimal text
      // (a BigInt or Decimal column, sent and accepted as a string) stays text
      // so the saved value keeps every digit the user typed.
      if (
        EXACT_DECIMAL.test(trimmed) &&
        trimmed.replace(/^-|\./g, '').replace(/^0+/, '').length > 15
      )
        return trimmed;
      return Number(trimmed);
    }
    case 'select': {
      const option = column.editorOptions?.find(
        (o) => String(o.value) === text,
      );
      return option ? option.value : text;
    }
    default:
      return text;
  }
}

const EXACT_DECIMAL = /^-?\d+(?:\.\d+)?$/;

/** The raw value as input text — no display formatting. */
function toInputText(value: unknown): string {
  return value === null || value === undefined ? '' : String(value);
}

const DATE_ONLY = /^\d{4}-\d{2}-\d{2}$/;

// No `outline: none`: the browser's focus ring is the editor's focus
// indicator (WCAG 2.4.7). The border meets 3:1 on white and on the dark
// themes' backgrounds (WCAG 1.4.11).
const inputStyle: CSSProperties = {
  width: '100%',
  minHeight: '24px',
  padding: '2px 4px',
  border: '1px solid #2563eb',
  borderRadius: '2px',
  fontSize: 'inherit',
};

// An invalid value is marked by a thicker border and the error text, not by
// colour alone (WCAG 1.4.1).
const invalidInputStyle: CSSProperties = {
  ...inputStyle,
  border: '2px solid #dc2626',
};

export interface InlineCellEditorProps {
  column: ColumnConfig;
  /** The current (possibly edited) cell value. */
  value: unknown;
  /** The row's stored value for this field, used to pick the editor. */
  originalValue: unknown;
  row: Record<string, unknown>;
  onChange: (value: unknown) => void;
  onCommit: () => void;
  onCancel: () => void;
  /**
   * The id of the element showing this cell's validation error, when there
   * is one. The editor is marked `aria-invalid` and described by it.
   */
  errorId?: string;
}

/**
 * The inline editor for one cell. A column's `editorComponent` wins;
 * otherwise the editor follows {@link resolveEditorType} and edits the raw
 * value, so what reaches `onRowUpdate` has the column's type.
 */
export function InlineCellEditor({
  column,
  value,
  originalValue,
  row,
  onChange,
  onCommit,
  onCancel,
  errorId,
}: InlineCellEditorProps) {
  if (column.editorComponent) {
    return column.editorComponent({
      value,
      onChange,
      onCommit,
      onCancel,
      column,
      row,
      errorId,
    }) as ReactElement;
  }

  const editorType = resolveEditorType(column, originalValue);
  const onKeyDown = (e: KeyboardEvent) => {
    if (e.key === 'Enter' && editorType !== 'textarea') {
      e.preventDefault();
      onCommit();
    } else if (e.key === 'Escape') {
      onCancel();
    }
  };
  // Blur and Enter both commit: clicking away from a cell the user has typed
  // into must not discard the edit.
  const common = {
    onBlur: onCommit,
    onKeyDown,
    autoFocus: true,
    'data-testid': 'edit-input',
    'aria-label': column.header || column.field,
    'aria-invalid': errorId ? true : undefined,
    'aria-describedby': errorId,
    style: errorId ? invalidInputStyle : inputStyle,
  };

  if (editorType === 'checkbox') {
    return (
      <input
        type="checkbox"
        checked={value === true}
        onChange={(e) => onChange(e.target.checked)}
        {...common}
        style={undefined}
      />
    );
  }

  if (editorType === 'select') {
    return (
      <select
        value={toInputText(value)}
        onChange={(e) =>
          onChange(parseEditorInput('select', e.target.value, column))
        }
        {...common}
      >
        {(column.editorOptions ?? []).map((o) => (
          <option key={String(o.value)} value={String(o.value)}>
            {o.label}
          </option>
        ))}
      </select>
    );
  }

  if (editorType === 'textarea') {
    return (
      <textarea
        value={toInputText(value)}
        onChange={(e) => onChange(e.target.value)}
        {...common}
      />
    );
  }

  const text = toInputText(value);
  // A date picker only for a date-only value: a timestamp in a date picker
  // would drop its time, so it is edited as its raw ISO text instead.
  const inputType =
    editorType === 'number'
      ? 'number'
      : editorType === 'date' && (text === '' || DATE_ONLY.test(text))
        ? 'date'
        : 'text';
  return (
    <input
      type={inputType}
      value={text}
      onChange={(e) =>
        onChange(parseEditorInput(editorType, e.target.value, column))
      }
      {...common}
    />
  );
}
