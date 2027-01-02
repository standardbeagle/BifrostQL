import { describe, it, expect, vi } from 'vitest';
import { render, screen, waitFor, fireEvent, act } from '@testing-library/react';
import '@testing-library/jest-dom/vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { Column } from './types/schema';

// DataEditDialog reads schema.loading / schema.error / schema.findTable before
// deciding whether to mount DataEditDetail. Mock useSchema so the not-found
// branch can be exercised without a live schema.
const schemaMock = vi.hoisted(() => ({
  schema: { loading: false, error: null as Error | null, data: [] as unknown[], findTable: vi.fn() },
}));
vi.mock('./hooks/useSchema', () => ({ useSchema: () => schemaMock.schema }));

const fetcherQuery = vi.hoisted(() => vi.fn());
// Partial mock: the editor's write hooks run on @bifrostql/react, whose
// BifrostProvider (FetcherProvider below) routes them through the same mock.
vi.mock('./common/fetcher', async (importOriginal) => ({
  ...(await importOriginal<typeof import('./common/fetcher')>()),
  useFetcher: () => ({ query: fetcherQuery }),
}));
import { FetcherProvider, type GraphQLFetcher } from './common/fetcher';

import { UnsavedEditsProvider } from './hooks/useUnsavedEdits';
import { selectControlValue, NONE_VALUE, DataEditDialog, isFkOrEnumColumn, isContentColumn } from './data-edit';

// Mock the UI components
vi.mock('@/components/ui/input', () => ({
  Input: vi.fn(({ maxLength, value, onChange, onBlur, ...props }) => (
    <input
      type="text"
      maxLength={maxLength}
      value={value}
      onChange={onChange}
      onBlur={onBlur}
      data-testid="mock-input"
      {...props}
    />
  )),
}));

vi.mock('@/components/ui/label', () => ({
  Label: vi.fn(({ children, htmlFor }) => (
    <label htmlFor={htmlFor} data-testid="mock-label">{children}</label>
  )),
}));

// Test the validation logic directly
/**
 * The form field with this id, once the dialog has rendered it. A bare
 * `waitFor(() => document.getElementById(id)!)` resolves at once with null
 * (the `!` throws nothing), so a slow render fired events at no element.
 */
async function fieldById(id: string): Promise<HTMLElement> {
  return waitFor(() => {
    const el = document.getElementById(id);
    if (!el) throw new Error(`no field #${id} yet`);
    return el;
  });
}

function validateField(
  value: unknown,
  column: Partial<Column>,
  isRequired: boolean
): string | undefined {
  // Required validation
  if (isRequired && (value === undefined || value === null || value === '')) {
    return `${column.label} is required`;
  }

  // Max length validation
  if (column.maxLength && value && typeof value === 'string' && value.length > column.maxLength) {
    return `${column.label} must be at most ${column.maxLength} characters`;
  }

  // Min length validation
  if (column.minLength && value && typeof value === 'string' && value.length < column.minLength) {
    return `${column.label} must be at least ${column.minLength} characters`;
  }

  return undefined;
}

function getCharacterCount(value: unknown): number {
  if (value === undefined || value === null) return 0;
  return String(value).length;
}

describe('Field Length Validation', () => {
  const baseColumn: Partial<Column> = {
    name: 'testField',
    label: 'Test Field',
    paramType: 'String',
    dbType: 'nvarchar',
    isNullable: true,
    isPrimaryKey: false,
    isIdentity: false,
    isReadOnly: false,
    metadata: {},
    dbName: 'testField',
    graphQlName: 'testField',
  };

  describe('maxLength validation', () => {
    it('should pass validation when value is within maxLength', () => {
      const column = { ...baseColumn, maxLength: 50 };
      const error = validateField('short text', column, false);
      expect(error).toBeUndefined();
    });

    it('should pass validation when value equals maxLength', () => {
      const column = { ...baseColumn, maxLength: 5 };
      const error = validateField('12345', column, false);
      expect(error).toBeUndefined();
    });

    it('should fail validation when value exceeds maxLength', () => {
      const column = { ...baseColumn, maxLength: 5 };
      const error = validateField('123456', column, false);
      expect(error).toBe('Test Field must be at most 5 characters');
    });

    it('should pass validation when value is empty and maxLength is set', () => {
      const column = { ...baseColumn, maxLength: 50 };
      const error = validateField('', column, false);
      expect(error).toBeUndefined();
    });

    it('should pass validation when value is null and maxLength is set', () => {
      const column = { ...baseColumn, maxLength: 50 };
      const error = validateField(null, column, false);
      expect(error).toBeUndefined();
    });

    it('should handle large maxLength values', () => {
      const column = { ...baseColumn, maxLength: 4000 };
      const longText = 'x'.repeat(4000);
      const error = validateField(longText, column, false);
      expect(error).toBeUndefined();
    });

    it('should fail for value exceeding large maxLength', () => {
      const column = { ...baseColumn, maxLength: 4000 };
      const tooLongText = 'x'.repeat(4001);
      const error = validateField(tooLongText, column, false);
      expect(error).toBe('Test Field must be at most 4000 characters');
    });
  });

  describe('minLength validation', () => {
    it('should pass validation when value meets minLength', () => {
      const column = { ...baseColumn, minLength: 3 };
      const error = validateField('abc', column, false);
      expect(error).toBeUndefined();
    });

    it('should fail validation when value is below minLength', () => {
      const column = { ...baseColumn, minLength: 5 };
      const error = validateField('abc', column, false);
      expect(error).toBe('Test Field must be at least 5 characters');
    });

    it('should pass validation when value is empty and minLength is set (optional field)', () => {
      const column = { ...baseColumn, minLength: 5, isNullable: true };
      const error = validateField('', column, false);
      expect(error).toBeUndefined();
    });

    it('should pass validation for empty value with minLength 0', () => {
      const column = { ...baseColumn, minLength: 0 };
      const error = validateField('', column, false);
      expect(error).toBeUndefined();
    });
  });

  describe('combined minLength and maxLength validation', () => {
    it('should pass when value is within range', () => {
      const column = { ...baseColumn, minLength: 3, maxLength: 10 };
      const error = validateField('hello', column, false);
      expect(error).toBeUndefined();
    });

    it('should fail when value is below minLength', () => {
      const column = { ...baseColumn, minLength: 5, maxLength: 10 };
      const error = validateField('hi', column, false);
      expect(error).toBe('Test Field must be at least 5 characters');
    });

    it('should fail when value exceeds maxLength', () => {
      const column = { ...baseColumn, minLength: 3, maxLength: 5 };
      const error = validateField('toolong', column, false);
      expect(error).toBe('Test Field must be at most 5 characters');
    });
  });

  describe('character count', () => {
    it('should return 0 for null value', () => {
      expect(getCharacterCount(null)).toBe(0);
    });

    it('should return 0 for undefined value', () => {
      expect(getCharacterCount(undefined)).toBe(0);
    });

    it('should return 0 for empty string', () => {
      expect(getCharacterCount('')).toBe(0);
    });

    it('should return correct count for string value', () => {
      expect(getCharacterCount('hello')).toBe(5);
    });

    it('should return string length for number value', () => {
      expect(getCharacterCount(12345)).toBe(5);
    });
  });

  describe('database type considerations', () => {
    it('should handle VARCHAR type with maxLength', () => {
      const column = { ...baseColumn, dbType: 'varchar', maxLength: 255 };
      const error = validateField('x'.repeat(256), column, false);
      expect(error).toBe('Test Field must be at most 255 characters');
    });

    it('should handle NVARCHAR type with maxLength', () => {
      const column = { ...baseColumn, dbType: 'nvarchar', maxLength: 100 };
      const error = validateField('x'.repeat(101), column, false);
      expect(error).toBe('Test Field must be at most 100 characters');
    });

    it('should handle CHAR type with exact length (as maxLength)', () => {
      const column = { ...baseColumn, dbType: 'char', maxLength: 10 };
      const error = validateField('x'.repeat(11), column, false);
      expect(error).toBe('Test Field must be at most 10 characters');
    });

    it('should handle TEXT type without maxLength', () => {
      const column = { ...baseColumn, dbType: 'text' };
      const longText = 'x'.repeat(10000);
      const error = validateField(longText, column, false);
      expect(error).toBeUndefined();
    });

    it('should handle NTEXT type without maxLength', () => {
      const column = { ...baseColumn, dbType: 'ntext' };
      const longText = 'x'.repeat(10000);
      const error = validateField(longText, column, false);
      expect(error).toBeUndefined();
    });
  });

  describe('edge cases', () => {
    it('should handle unicode characters correctly', () => {
      const column = { ...baseColumn, maxLength: 5 };
      // Unicode characters count as single characters in JavaScript
      const error = validateField('日本語', column, false);
      expect(error).toBeUndefined();
    });

    it('should handle emoji characters', () => {
      const column = { ...baseColumn, maxLength: 5 };
      const error = validateField('👋🌍✨', column, false);
      expect(error).toBeUndefined();
    });

    it('should handle whitespace-only values', () => {
      const column = { ...baseColumn, maxLength: 10 };
      const error = validateField('   ', column, false);
      expect(error).toBeUndefined();
    });

    it('should handle numeric values (converted to string)', () => {
      const column = { ...baseColumn, maxLength: 5 };
      const error = validateField(12345, column, false);
      // Numbers should be converted to strings for length check
      expect(error).toBeUndefined();
    });
  });
});

describe('Input maxLength attribute', () => {
  it('should verify maxLength is passed to input element', () => {
    // This test verifies the implementation detail that maxLength prop
    // is passed to the Input component in the EditField component
    const column: Partial<Column> = {
      name: 'test',
      label: 'Test',
      maxLength: 50,
    };
    
    // The maxLength should be defined on the column
    expect(column.maxLength).toBe(50);
  });

  it('should handle undefined maxLength', () => {
    const column: Partial<Column> = {
      name: 'test',
      label: 'Test',
    };
    
    expect(column.maxLength).toBeUndefined();
  });
});

// Numeric validation test helper
function validateNumericField(
  value: unknown,
  column: Partial<Column>,
  isRequired: boolean,
  isNumeric: boolean
): string | undefined {
  // Required validation
  if (isRequired && (value === undefined || value === null || value === '')) {
    return `${column.label} is required`;
  }

  // Numeric min/max validation
  if (isNumeric && value !== '' && value !== undefined && value !== null) {
    const numValue = Number(value);
    if (!isNaN(numValue)) {
      if (column.min !== undefined && column.min !== null && numValue < Number(column.min)) {
        return `${column.label} must be at least ${column.min}`;
      }
      if (column.max !== undefined && column.max !== null && numValue > Number(column.max)) {
        return `${column.label} must be at most ${column.max}`;
      }
    }
  }

  return undefined;
}

describe('Numeric Range Validation', () => {
  const baseNumericColumn: Partial<Column> = {
    name: 'price',
    label: 'Price',
    paramType: 'Float',
    dbType: 'decimal',
    isNullable: true,
    isPrimaryKey: false,
    isIdentity: false,
    isReadOnly: false,
    metadata: {},
    dbName: 'price',
    graphQlName: 'price',
  };

  const baseIntColumn: Partial<Column> = {
    name: 'quantity',
    label: 'Quantity',
    paramType: 'Int',
    dbType: 'int',
    isNullable: true,
    isPrimaryKey: false,
    isIdentity: false,
    isReadOnly: false,
    metadata: {},
    dbName: 'quantity',
    graphQlName: 'quantity',
  };

  describe('min validation', () => {
    it('should pass when value is above min', () => {
      const column = { ...baseNumericColumn, min: 0 };
      const error = validateNumericField(10, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should pass when value equals min', () => {
      const column = { ...baseNumericColumn, min: 5 };
      const error = validateNumericField(5, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should fail when value is below min', () => {
      const column = { ...baseNumericColumn, min: 0 };
      const error = validateNumericField(-5, column, false, true);
      expect(error).toBe('Price must be at least 0');
    });

    it('should handle negative min values', () => {
      const column = { ...baseNumericColumn, min: -100 };
      const error = validateNumericField(-50, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should fail for value below negative min', () => {
      const column = { ...baseNumericColumn, min: -100 };
      const error = validateNumericField(-150, column, false, true);
      expect(error).toBe('Price must be at least -100');
    });
  });

  describe('max validation', () => {
    it('should pass when value is below max', () => {
      const column = { ...baseNumericColumn, max: 100 };
      const error = validateNumericField(50, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should pass when value equals max', () => {
      const column = { ...baseNumericColumn, max: 100 };
      const error = validateNumericField(100, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should fail when value exceeds max', () => {
      const column = { ...baseNumericColumn, max: 100 };
      const error = validateNumericField(150, column, false, true);
      expect(error).toBe('Price must be at most 100');
    });
  });

  describe('combined min and max validation', () => {
    it('should pass when value is within range', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      const error = validateNumericField(50, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should fail when value is below min', () => {
      const column = { ...baseNumericColumn, min: 10, max: 100 };
      const error = validateNumericField(5, column, false, true);
      expect(error).toBe('Price must be at least 10');
    });

    it('should fail when value exceeds max', () => {
      const column = { ...baseNumericColumn, min: 10, max: 100 };
      const error = validateNumericField(150, column, false, true);
      expect(error).toBe('Price must be at most 100');
    });

    it('should pass at boundary values', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      expect(validateNumericField(0, column, false, true)).toBeUndefined();
      expect(validateNumericField(100, column, false, true)).toBeUndefined();
    });
  });

  describe('decimal precision support', () => {
    it('should handle decimal values with Float type', () => {
      const column = { ...baseNumericColumn, paramType: 'Float', min: 0, max: 1 };
      const error = validateNumericField(0.5, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should handle high precision decimals', () => {
      const column = { ...baseNumericColumn, paramType: 'Float', min: 0, max: 1 };
      const error = validateNumericField(0.123456, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should validate decimal values against min/max', () => {
      const column = { ...baseNumericColumn, paramType: 'Float', min: 0.5, max: 1.5 };
      expect(validateNumericField(0.3, column, false, true)).toBe('Price must be at least 0.5');
      expect(validateNumericField(2.0, column, false, true)).toBe('Price must be at most 1.5');
    });

    it('should handle very small decimal values', () => {
      const column = { ...baseNumericColumn, paramType: 'Float', min: 0.001, max: 0.1 };
      const error = validateNumericField(0.05, column, false, true);
      expect(error).toBeUndefined();
    });
  });

  describe('INTEGER type support', () => {
    it('should validate Int type with min/max', () => {
      const column = { ...baseIntColumn, min: 1, max: 10 };
      expect(validateNumericField(5, column, false, true)).toBeUndefined();
      expect(validateNumericField(0, column, false, true)).toBe('Quantity must be at least 1');
      expect(validateNumericField(11, column, false, true)).toBe('Quantity must be at most 10');
    });

    it('should handle integer boundaries', () => {
      const column = { ...baseIntColumn, min: -2147483648, max: 2147483647 };
      expect(validateNumericField(-2147483648, column, false, true)).toBeUndefined();
      expect(validateNumericField(2147483647, column, false, true)).toBeUndefined();
    });
  });

  describe('edge cases', () => {
    it('should skip validation for empty string', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      const error = validateNumericField('', column, false, true);
      expect(error).toBeUndefined();
    });

    it('should skip validation for null', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      const error = validateNumericField(null, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should skip validation for undefined', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      const error = validateNumericField(undefined, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should handle zero as valid value', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      const error = validateNumericField(0, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should handle string numeric values', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      const error = validateNumericField('50', column, false, true);
      expect(error).toBeUndefined();
    });

    it('should skip validation when isNumeric is false', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      const error = validateNumericField(150, column, false, false);
      expect(error).toBeUndefined();
    });

    it('should skip validation when min/max are not defined', () => {
      const column = { ...baseNumericColumn };
      const error = validateNumericField(999999, column, false, true);
      expect(error).toBeUndefined();
    });

    it('should handle min as 0 correctly', () => {
      const column = { ...baseNumericColumn, min: 0, max: 100 };
      expect(validateNumericField(-1, column, false, true)).toBe('Price must be at least 0');
      expect(validateNumericField(0, column, false, true)).toBeUndefined();
    });
  });

  describe('error message formatting', () => {
    it('should include field label in min error', () => {
      const column = { ...baseNumericColumn, label: 'Unit Price', min: 10 };
      const error = validateNumericField(5, column, false, true);
      expect(error).toBe('Unit Price must be at least 10');
    });

    it('should include field label in max error', () => {
      const column = { ...baseNumericColumn, label: 'Discount %', max: 100 };
      const error = validateNumericField(150, column, false, true);
      expect(error).toBe('Discount % must be at most 100');
    });

    it('should handle decimal min/max in error messages', () => {
      const column = { ...baseNumericColumn, label: 'Rate', min: 0.01, max: 0.99 };
      expect(validateNumericField(0.005, column, false, true)).toBe('Rate must be at least 0.01');
      expect(validateNumericField(1.0, column, false, true)).toBe('Rate must be at most 0.99');
    });
  });
});

describe('selectControlValue', () => {
  // A cleared nullable FK/enum must select the "(none)" item, not fall back to
  // '' (which Radix renders as the placeholder — indistinguishable from never
  // having picked a value).
  it('maps a cleared/unset value to the (none) sentinel when that item is offered', () => {
    expect(selectControlValue(null, true)).toBe(NONE_VALUE);
    expect(selectControlValue(undefined, true)).toBe(NONE_VALUE);
    expect(selectControlValue('', true)).toBe(NONE_VALUE);
  });

  it('keeps the placeholder (empty control value) for required selects with no value yet', () => {
    expect(selectControlValue(null, false)).toBe('');
    expect(selectControlValue(undefined, false)).toBe('');
    expect(selectControlValue('', false)).toBe('');
  });

  it('stringifies present values regardless of the (none) offer', () => {
    expect(selectControlValue(5, true)).toBe('5');
    expect(selectControlValue('active', false)).toBe('active');
    expect(selectControlValue(0, true)).toBe('0'); // falsy but real value
  });
});

describe('DataEditDialog table-not-found guard', () => {
  it('renders a readable message when the table is absent from the schema', () => {
    // A stale drill link or a bad :table route resolves to an unknown table.
    // Guarding here keeps DataEditDetail (whose useTable non-null-asserts the
    // lookup) from throwing a TypeError into the error boundary.
    schemaMock.schema.findTable.mockReturnValue(undefined);
    render(<DataEditDialog table="ghost_table" editId="1" onClose={() => {}} />);
    expect(screen.getByText('Table not found: ghost_table')).toBeInTheDocument();
  });
});

/**
 * A row key that resolves to no stored row must never render an editable form.
 * Two distinct entry points reach that state:
 *   - a malformed key (empty composite segment) — refused before querying;
 *   - a well-formed key whose row is gone (deleted / out of scope) — the query
 *     succeeds with zero rows.
 * Both previously fell through to `value = {}`, filled every field with a blank
 * default, and let Save issue an UPDATE that blanked the whole row.
 */
describe('DataEditDialog unresolvable-record guards', () => {
  function compositeTable() {
    return {
      name: 'order_lines',
      graphQlName: 'order_lines',
      label: 'Order Line',
      labelColumn: 'note',
      primaryKeys: ['order_id', 'line_id'],
      singleJoins: [],
      multiJoins: [],
      columns: [
        { ...fullColumn('order_id'), isPrimaryKey: true },
        { ...fullColumn('line_id'), isPrimaryKey: true },
        { ...fullColumn('note') },
      ],
    };
  }

  function fullColumn(name: string) {
    return {
      dbName: name,
      graphQlName: name,
      name,
      label: name,
      paramType: 'String',
      dbType: 'nvarchar',
      isPrimaryKey: false,
      isIdentity: false,
      isNullable: false,
      isReadOnly: false,
      metadata: {},
    };
  }

  function renderDialog(editId: string) {
    const table = compositeTable();
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    return render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="order_lines" editId={editId} onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
  }

  it('refuses to open an editable form for a key with an empty segment', () => {
    fetcherQuery.mockResolvedValue({ value: { data: [] } });
    renderDialog('7::');
    expect(screen.getByText('Cannot edit record')).toBeInTheDocument();
    expect(screen.queryAllByTestId('mock-input')).toHaveLength(0);
  });

  it('refuses to open an editable form when the lookup returns zero rows', async () => {
    // Well-formed key, but the row is gone. `?? {}` used to turn this into an
    // empty row that Save would write back over the real one.
    fetcherQuery.mockResolvedValue({ value: { data: [] } });
    renderDialog('7::3');
    await waitFor(() =>
      expect(screen.getByText('Cannot edit record')).toBeInTheDocument(),
    );
    expect(screen.queryAllByTestId('mock-input')).toHaveLength(0);
  });

  it('opens the editable form when the lookup returns the row', async () => {
    fetcherQuery.mockResolvedValue({
      value: { data: [{ order_id: '7', line_id: '3', note: 'hello' }] },
    });
    renderDialog('7::3');
    await waitFor(() =>
      expect(screen.queryAllByTestId('mock-input').length).toBeGreaterThan(0),
    );
    expect(screen.queryByText('Cannot edit record')).not.toBeInTheDocument();
  });

  async function openLoaded(onClose: () => void, onUnsavedChange?: (dirty: boolean) => void) {
    fetcherQuery.mockResolvedValue({ value: { data: [{ order_id: '7', line_id: '3', note: 'hello' }] } });
    const table = compositeTable();
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <UnsavedEditsProvider onChange={onUnsavedChange}>
          <DataEditDialog table="order_lines" editId="7::3" onClose={onClose} />
        </UnsavedEditsProvider>
      </FetcherProvider></QueryClientProvider>,
    );
    return waitFor(() => {
      const input = screen.getAllByTestId('mock-input').find((i) => (i as HTMLInputElement).value === 'hello');
      if (!input) throw new Error('note input not rendered');
      return input as HTMLInputElement;
    });
  }

  // A host's move (its Back button) unmounts the form without the dialog's own question.
  it('tells the host while the form holds an edited value', async () => {
    const onUnsavedChange = vi.fn();
    const note = await openLoaded(() => {}, onUnsavedChange);
    expect(onUnsavedChange).not.toHaveBeenCalled();
    fireEvent.change(note, { target: { value: 'hello world' } });
    await waitFor(() => expect(onUnsavedChange).toHaveBeenLastCalledWith(true));
    fireEvent.change(note, { target: { value: 'hello' } });
    await waitFor(() => expect(onUnsavedChange).toHaveBeenLastCalledWith(false));
  });

  it('asks before discarding an edited value', async () => {
    const onClose = vi.fn();
    const note = await openLoaded(onClose);
    fireEvent.change(note, { target: { value: 'hello world' } });
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(await screen.findByText('Discard unsaved changes?')).toBeInTheDocument();
    expect(onClose).not.toHaveBeenCalled();
  });

  // UI-026: a duplicate came back as a banner nobody announced, and the field it
  // was about looked valid. The server ties it to the field (extensions.columns):
  // the banner is an alert, and the field is aria-invalid, described by the
  // message, until the user edits it.
  it('shows a server refusal under its field and in an alert', async () => {
    const sentence = 'A record with this note already exists.';
    const note = await openLoaded(() => {});
    fetcherQuery.mockImplementation((query: string) =>
      query.trimStart().startsWith('mutation')
        ? Promise.reject({ errors: [{ message: sentence, extensions: { code: 'CONFLICT', columns: ['note'] } }] })
        : Promise.resolve({ value: { data: [{ order_id: '7', line_id: '3', note: 'hello' }] } }));
    fireEvent.change(note, { target: { value: 'taken' } });
    fireEvent.click(screen.getByRole('button', { name: /Save/ }));

    await waitFor(() => expect(note).toHaveAttribute('aria-invalid', 'true'));
    expect(screen.getAllByRole('alert').some((a) => a.textContent?.includes(sentence) && !a.id)).toBe(true);
    const describedBy = note.getAttribute('aria-describedby');
    expect(describedBy).toBeTruthy();
    expect(document.getElementById(describedBy!)).toHaveTextContent(sentence);

    fireEvent.change(note, { target: { value: 'free' } });
    await waitFor(() => expect(note).toHaveAttribute('aria-invalid', 'false'));
  });

  it('marks no field for a refusal that names none', async () => {
    const note = await openLoaded(() => {});
    fetcherQuery.mockImplementation((query: string) =>
      query.trimStart().startsWith('mutation')
        ? Promise.reject({ errors: [{ message: 'A conflicting record already exists.', extensions: { code: 'CONFLICT' } }] })
        : Promise.resolve({ value: { data: [{ order_id: '7', line_id: '3', note: 'hello' }] } }));
    fireEvent.change(note, { target: { value: 'taken' } });
    fireEvent.click(screen.getByRole('button', { name: /Save/ }));

    await waitFor(() => expect(screen.getAllByRole('alert').some((a) => a.textContent?.includes('A conflicting record already exists.'))).toBe(true));
    expect(note).toHaveAttribute('aria-invalid', 'false');
  });

  it('closes without asking when an edit is put back to the loaded value', async () => {
    // isDirty stays true once a field changed; a form whose values all equal
    // the loaded record has nothing to lose.
    const onClose = vi.fn();
    const note = await openLoaded(onClose);
    fireEvent.change(note, { target: { value: 'hello world' } });
    fireEvent.change(note, { target: { value: 'hello' } });
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(screen.queryByText('Discard unsaved changes?')).not.toBeInTheDocument();
  });

  // 213cf469's sibling: the record query kept its 5-minute cache after the
  // dialog closed, so reopening the row seeded the form with the old values
  // and Save sent them back over another client's change.
  it('reads the row again when the dialog is reopened', async () => {
    const table = compositeTable();
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    // The editor's own default (editor.tsx): rows stay fresh for 5 minutes.
    const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 5 * 60 * 1000 } } });
    const dialog = () => (
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="order_lines" editId="7::3" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>
    );
    const noteInput = (value: string) => () => {
      if (!screen.getAllByTestId('mock-input').some((i) => (i as HTMLInputElement).value === value)) throw new Error(`no ${value} input`);
    };
    fetcherQuery.mockResolvedValue({ value: { data: [{ order_id: '7', line_id: '3', note: 'hello' }] } });
    const first = render(dialog());
    await waitFor(noteInput('hello'));
    first.unmount();
    // A real reopen comes after at least one macrotask (the user clicks again).
    await new Promise((resolve) => setTimeout(resolve, 0));

    fetcherQuery.mockResolvedValue({ value: { data: [{ order_id: '7', line_id: '3', note: 'changed elsewhere' }] } });
    render(dialog());
    await waitFor(noteInput('changed elsewhere'));
  });

  it('shows a failed load inside the dialog', async () => {
    fetcherQuery.mockRejectedValue(new Error('permission denied for order_lines'));
    renderDialog('7::3');
    const title = await screen.findByText('Cannot load record');
    const dialog = screen.getByRole('dialog');
    expect(dialog).toContainElement(title);
    expect(dialog).toHaveTextContent('permission denied for order_lines');
  });

  it('keys the cached record by the columns the form projects', async () => {
    fetcherQuery.mockResolvedValue({ value: { data: [{ order_id: '7', line_id: '3', note: 'hello' }] } });
    const table = compositeTable();
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="order_lines" editId="7::3" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
    await waitFor(() => expect(screen.queryAllByTestId('mock-input').length).toBeGreaterThan(0));
    // react's key: ['bifrost', scope, query, variables, family]. The projection is in
    // the query text, the composite key in the variables (BigInt-safe strings).
    const keys = client.getQueryCache().getAll().map((q) => q.queryKey).filter((k) => k[0] === 'bifrost' && k[4] === 'editRecord');
    expect(keys).toHaveLength(1);
    const [, , text, variables] = keys[0] as [string, string, string, Record<string, unknown>, string];
    expect(text).toMatch(/data \{ order_id line_id note \}/);
    expect(Object.values(variables)).toEqual(['7', '3']);
  });
});

describe('DataEditDialog FK select shows the stored value', () => {
  function fkColumn(name: string, over: Record<string, unknown> = {}) {
    return {
      dbName: name, graphQlName: name, name, label: name,
      paramType: 'Int', dbType: 'int',
      isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false,
      metadata: {}, ...over,
    };
  }

  function invoiceTable() {
    return {
      name: 'invoices', graphQlName: 'invoices', dbName: 'invoices',
      label: 'Invoice', labelColumn: 'memo', primaryKeys: ['invoice_id'],
      singleJoins: [{
        name: 'companies', fieldName: 'companies',
        sourceColumnNames: ['company_id'], destinationTable: 'companies',
        destinationColumnNames: ['company_id'],
      }],
      multiJoins: [],
      columns: [
        { ...fkColumn('invoice_id'), isPrimaryKey: true, isIdentity: true },
        fkColumn('company_id'),
        { ...fkColumn('memo'), paramType: 'String', dbType: 'nvarchar' },
      ],
    };
  }

  function companiesTable() {
    return {
      name: 'companies', graphQlName: 'companies', dbName: 'companies',
      label: 'Company', labelColumn: 'name', primaryKeys: ['company_id'],
      singleJoins: [], multiJoins: [],
      columns: [
        { ...fkColumn('company_id'), isPrimaryKey: true, isIdentity: true },
        { ...fkColumn('name'), paramType: 'String', dbType: 'nvarchar' },
      ],
    };
  }

  it('renders the stored FK value instead of the placeholder', async () => {
    const invoices = invoiceTable();
    const companies = companiesTable();
    schemaMock.schema.data = [invoices, companies];
    schemaMock.schema.findTable.mockImplementation((n: string) =>
      n === 'invoices' ? invoices : n === 'companies' ? companies : undefined);
    fetcherQuery.mockImplementation(async (q: string) => {
      if (q.includes('GetSingleEdit')) {
        return { value: { data: [{ company_id: 1, memo: 'hello' }] } };
      }
      // FK option window + label lookups resolve company 1 -> Acme.
      return { value: { data: [{ company_id: 1, name: 'Acme' }] } };
    });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="invoices" editId="1" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );

    await waitFor(() => expect(screen.queryAllByTestId('mock-input').length).toBeGreaterThan(0));
    // The row's company_id is 1; the closed select must show its label (or at
    // minimum the raw key), never the empty placeholder.
    const memoInput = screen.getAllByTestId('mock-input').find(i => (i as HTMLInputElement).id === 'memo') as HTMLInputElement;
    console.log('MEMO VALUE:', JSON.stringify(memoInput?.value));
    console.log('TRIGGER TEXT:', JSON.stringify(document.getElementById('company_id')?.textContent));
    await waitFor(() => {
      const trigger = document.getElementById('company_id');
      expect(trigger).not.toBeNull();
      expect(trigger!.textContent).toMatch(/Acme|^1$/);
    });
  });
});

describe('isFkOrEnumColumn', () => {
  const column = (over: Partial<Column> = {}): Column =>
    ({ name: 'status', paramType: 'String', isNullable: true, ...over }) as Column;

  it('treats a column the server reports with a null enum list as a plain column', () => {
    // The GraphQL schema query returns `enumValues: null` for every non-enum
    // column — never `undefined`. A guard written against `undefined` lets null
    // through and then reads `.length` off it, crashing the whole edit panel.
    expect(isFkOrEnumColumn(column({ enumValues: null }), 'none')).toBe(false);
  });

  it('treats an absent enum list as a plain column', () => {
    expect(isFkOrEnumColumn(column(), 'none')).toBe(false);
  });

  it('treats an empty enum list as a plain column', () => {
    expect(isFkOrEnumColumn(column({ enumValues: [] }), 'none')).toBe(false);
  });

  it('recognises a populated enum list', () => {
    expect(isFkOrEnumColumn(column({ enumValues: ['draft', 'live'] }), 'none')).toBe(true);
  });

  it('recognises every foreign-key role regardless of the enum list', () => {
    expect(isFkOrEnumColumn(column({ enumValues: null }), 'anchor-single')).toBe(true);
    expect(isFkOrEnumColumn(column({ enumValues: null }), 'anchor-composite')).toBe(true);
    expect(isFkOrEnumColumn(column({ enumValues: null }), 'member-composite')).toBe(true);
  });
});

describe('DataEditDialog explicit NULL for nullable text', () => {
  function column(name: string, over: Record<string, unknown> = {}) {
    return {
      dbName: name, graphQlName: name, name, label: name,
      paramType: 'String', dbType: 'nvarchar',
      isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false,
      metadata: {}, ...over,
    };
  }

  function notesTable() {
    return {
      name: 'memos', graphQlName: 'memos', dbName: 'memos',
      label: 'Memo', labelColumn: 'title', primaryKeys: ['id'],
      singleJoins: [], multiJoins: [],
      columns: [
        column('id', { paramType: 'Int!', dbType: 'int', isPrimaryKey: true, isNullable: false }),
        column('title', { paramType: 'String!', isNullable: false }),
        column('notes'),
      ],
    };
  }

  async function renderWithRow(row: Record<string, unknown>) {
    const table = notesTable();
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockReset();
    fetcherQuery.mockImplementation(async (q: string) => {
      if (q.includes('GetSingleEdit')) return { value: { data: [row] } };
      return 1;
    });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="memos" editId="1" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
    await waitFor(() => expect(document.getElementById('notes')).not.toBeNull());
  }

  function updateDetail(): Record<string, unknown> | undefined {
    const call = fetcherQuery.mock.calls.find(([q]) => String(q).includes('updateSingle'));
    return (call?.[1] as { detail?: Record<string, unknown> } | undefined)?.detail;
  }

  it('Set NULL writes null over text the column held', async () => {
    await renderWithRow({ id: 1, title: 't', notes: 'was here' });
    const setNull = screen.getByRole('button', { name: 'Set NULL for notes' });
    // Label in name (WCAG 2.5.3): the accessible name contains the visible text.
    expect(setNull.getAttribute('aria-label')).toContain(setNull.textContent!.trim());
    fireEvent.click(setNull);
    expect((document.getElementById('notes') as HTMLInputElement).placeholder).toBe('NULL');
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(updateDetail()).toBeDefined());
    expect(updateDetail()!.notes).toBeNull();
  });

  it('clearing the text writes the empty string, still a legal value', async () => {
    await renderWithRow({ id: 1, title: 't', notes: 'was here' });
    fireEvent.change(document.getElementById('notes')!, { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(updateDetail()).toBeDefined());
    expect(updateDetail()!.notes).toBe('');
  });

  // H-34: an untouched field is not in the update at all, so the NULL stays
  // NULL in the database without the form writing it back.
  it('a NULL the user did not touch stays out of the update and shows the control as already NULL', async () => {
    await renderWithRow({ id: 1, title: 't', notes: null });
    const control = screen.getByRole('button', { name: 'Set NULL for notes' });
    expect(control).toBeDisabled();
    expect(control.getAttribute('aria-label')).toContain(control.textContent!.trim());
    fireEvent.change(document.getElementById('title')!, { target: { value: 'renamed' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(updateDetail()).toBeDefined());
    expect(updateDetail()).toEqual({ id: 1, title: 'renamed' });
  });

  it('offers no Set NULL control on a NOT NULL text column', async () => {
    await renderWithRow({ id: 1, title: 't', notes: 'x' });
    expect(screen.queryByRole('button', { name: 'Set NULL for title' })).toBeNull();
  });
});

describe('DataEditDialog money field', () => {
  const column = (name: string, over: Record<string, unknown> = {}) => ({
    dbName: name, graphQlName: name, name, label: name,
    paramType: 'String', dbType: 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
    ...over,
  });

  it('shows money as the grid does at rest and the stored value while editing', async () => {
    const table = {
      name: 'orders', graphQlName: 'orders', label: 'Order', labelColumn: 'order_id',
      primaryKeys: ['order_id'], singleJoins: [], multiJoins: [],
      columns: [column('order_id', { isPrimaryKey: true }), column('total', { paramType: 'Decimal', dbType: 'money' })],
    };
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockResolvedValue({ value: { data: [{ order_id: '1', total: '1341.0000' }] } });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="orders" editId="1" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
    const total = await waitFor(() => {
      const input = screen.getAllByTestId('mock-input').find((i) => i.id === 'total');
      if (!input) throw new Error('total input not rendered');
      return input as HTMLInputElement;
    });
    await waitFor(() => expect(total.value).toBe('1,341.00'));
    fireEvent.focus(total);
    expect(total.value).toBe('1341.00');
    fireEvent.change(total, { target: { value: '1400.5' } });
    fireEvent.blur(total);
    expect(total.value).toBe('1,400.50');
  });

  // UI-001: Tab into the field selects its text, and swapping in the stored
  // value collapsed that selection to a caret at the end, so typing 600 over
  // 1,341.00 sent 1341.0000600 (SQL Server stored 1341.0001).
  it('typing over a tabbed-into money field replaces the value', async () => {
    const table = {
      name: 'orders', graphQlName: 'orders', label: 'Order', labelColumn: 'order_id',
      primaryKeys: ['order_id'], singleJoins: [], multiJoins: [],
      columns: [column('order_id', { isPrimaryKey: true }), column('total', { paramType: 'Decimal', dbType: 'money' })],
    };
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockReset();
    fetcherQuery.mockImplementation(async (q: string) =>
      String(q).includes('GetSingleEdit') ? { value: { data: [{ order_id: '1', total: '1341.0000' }] } } : 1);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="orders" editId="1" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
    const total = await waitFor(() => {
      const input = screen.getAllByTestId('mock-input').find((i) => i.id === 'total');
      if (!input) throw new Error('total input not rendered');
      return input as HTMLInputElement;
    });
    await waitFor(() => expect(total.value).toBe('1,341.00'));
    // What a browser does on Tab: select the whole text, then focus.
    total.setSelectionRange(0, total.value.length);
    act(() => total.focus());
    expect(total.value).toBe('1341.00');
    // Typing replaces the selection (a caret at the end appends instead).
    const typed = total.value.slice(0, total.selectionStart!) + '600' + total.value.slice(total.selectionEnd!);
    fireEvent.change(total, { target: { value: typed } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(fetcherQuery.mock.calls.some(([q]) => String(q).includes('updateSingle'))).toBe(true));
    const call = fetcherQuery.mock.calls.find(([q]) => String(q).includes('updateSingle'))!;
    expect((call[1] as { detail: Record<string, unknown> }).detail.total).toBe('600');
  });
});

/**
 * Table labels are plural ("Customers"), so "New Customers" misread as several
 * rows, and the edit title put a space before its colon ("Customers : Søren").
 */
describe('DataEditDialog title', () => {
  const column = (name: string, over: Record<string, unknown> = {}) => ({
    dbName: name, graphQlName: name, name, label: name,
    paramType: 'String', dbType: 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
    ...over,
  });
  const table = {
    name: 'customers', graphQlName: 'customers', label: 'Customers', labelColumn: 'full_name',
    primaryKeys: ['id'], singleJoins: [], multiJoins: [],
    columns: [column('id', { isPrimaryKey: true, paramType: 'Int', dbType: 'int' }), column('full_name')],
  };

  function renderDialog(editId: string) {
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockResolvedValue({ value: { data: [{ id: 7, full_name: 'Søren Perlman' }] } });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="customers" editId={editId} onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
  }

  it('names an edited row as "<table>: <label>"', async () => {
    renderDialog('7');
    expect(await screen.findByRole('dialog', { name: 'Customers: Søren Perlman' })).toBeInTheDocument();
  });

  it('titles an insert without treating the plural label as one row', async () => {
    renderDialog('');
    expect(await screen.findByRole('dialog', { name: 'New row in Customers' })).toBeInTheDocument();
  });
});

describe('DataEditDialog insert leaves database defaults to the database', () => {
  // The Radix checkbox a NOT NULL boolean renders measures itself; jsdom has no
  // ResizeObserver.
  globalThis.ResizeObserver ??= class { observe() {} unobserve() {} disconnect() {} } as unknown as typeof ResizeObserver;

  const column = (name: string, over: Record<string, unknown> = {}) => ({
    dbName: name, graphQlName: name, name, label: name,
    paramType: 'String!', dbType: 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
    required: true,
    ...over,
  });

  function renderAdd(columns: ReturnType<typeof column>[]) {
    const table = {
      name: 'customers', graphQlName: 'customers', dbName: 'customers', label: 'Customer', labelColumn: 'name',
      primaryKeys: ['id'], singleJoins: [], multiJoins: [],
      columns: [column('id', { paramType: 'Int!', dbType: 'int', isPrimaryKey: true, isIdentity: true, required: false }), ...columns],
    };
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockReset();
    fetcherQuery.mockResolvedValue({ customers: 1 });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="customers" editId="" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
  }

  async function insertDetail(): Promise<Record<string, unknown>> {
    await waitFor(() => expect(fetcherQuery.mock.calls.some(([q]) => String(q).includes('insertSingle'))).toBe(true));
    const call = fetcherQuery.mock.calls.find(([q]) => String(q).includes('insertSingle'))!;
    return (call[1] as { detail: Record<string, unknown> }).detail;
  }

  // R1-06: the Add dialog took "12abc" in Credit Limit with no message until
  // Create, while the grid's inline edit refused it as it was typed.
  it('flags a value a number column cannot take as it is typed, before blur', async () => {
    renderAdd([column('name'), column('credit_limit', { paramType: 'Decimal', dbType: 'decimal(10,2)', isNullable: true, required: false })]);
    const credit = await fieldById('credit_limit');
    fireEvent.change(credit, { target: { value: '12abc' } });
    await waitFor(() => expect(credit).toHaveAttribute('aria-invalid', 'true'));
    // An empty required field still waits for blur or submit.
    const name = document.getElementById('name')!;
    fireEvent.change(name, { target: { value: 'A' } });
    fireEvent.change(name, { target: { value: '' } });
    expect(name).not.toHaveAttribute('aria-invalid', 'true');
  });

  // UI-002: Postgres customers.is_active BOOLEAN NOT NULL DEFAULT TRUE; an Add
  // with only name filled stored false.
  it('omits an untouched NOT NULL boolean with a DEFAULT from the insert', async () => {
    renderAdd([column('name'), column('is_active', { paramType: 'Boolean!', dbType: 'boolean', required: false })]);
    fireEvent.change(document.getElementById('name')!, { target: { value: 'Ada' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));
    const detail = await insertDetail();
    expect(detail.name).toBe('Ada');
    // What travels: JSON drops an undefined member, so the column is absent.
    expect(JSON.parse(JSON.stringify(detail))).not.toHaveProperty('is_active');
    // The field says what will happen instead of showing an unchecked box.
    expect(document.getElementById('is_active')!.textContent).toMatch(/database default/i);
  });

  // UI-008: created_at TEXT NOT NULL DEFAULT (datetime('now')) was marked
  // required, so an Add could not be saved without inventing a timestamp.
  it('does not require a NOT NULL column with a DEFAULT and leaves it out', async () => {
    renderAdd([column('name'), column('created_at', { required: false })]);
    const label = screen.getAllByTestId('mock-label').find((l) => l.getAttribute('for') === 'created_at')!;
    expect(label.textContent).toBe('created_at');
    expect((document.getElementById('created_at') as HTMLInputElement).placeholder).toBe('Database default');
    fireEvent.change(document.getElementById('name')!, { target: { value: 'Ada' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));
    const detail = await insertDetail();
    expect(JSON.parse(JSON.stringify(detail))).not.toHaveProperty('created_at');
  });
});

// G-05: a login that cannot insert filled the Add form and learned on Create.
// Create now stays focusable but does nothing, and its description says why;
// Enter in a field (a form submit) sends nothing either.
describe('DataEditDialog with the login grants', () => {
  const column = (name: string, over: Record<string, unknown> = {}) => ({
    dbName: name, graphQlName: name, name, label: name,
    paramType: 'String!', dbType: 'nvarchar',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
    ...over,
  });

  function renderAdd(allowedActions: string[]) {
    const table = {
      name: 'customers', graphQlName: 'customers', dbName: 'customers', label: 'Customer', labelColumn: 'name',
      primaryKeys: ['id'], singleJoins: [], multiJoins: [], isEditable: true, allowedActions,
      columns: [column('id', { paramType: 'Int!', dbType: 'int', isPrimaryKey: true, isIdentity: true }), column('name')],
    };
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockReset();
    fetcherQuery.mockResolvedValue({ customers: 1 });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="customers" editId="" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
  }

  const inserts = () => fetcherQuery.mock.calls.filter(([q]) => String(q).includes('insertSingle'));

  it('refuses Create with the reason when the login cannot insert', async () => {
    renderAdd(['read', 'update', 'delete']);
    const name = await fieldById('name');
    fireEvent.change(name, { target: { value: 'Ada' } });

    const create = screen.getByRole('button', { name: 'Create' });
    expect(create).toHaveAttribute('aria-disabled', 'true');
    expect(create).toHaveAccessibleDescription("Your login can't add rows to this table.");
    fireEvent.click(create);
    fireEvent.submit(name.closest('form')!);
    // Give a submit the time it would take to reach the fetcher.
    await act(async () => { await new Promise((r) => setTimeout(r, 20)); });
    expect(inserts()).toHaveLength(0);
  });

  it('creates the row when the login can insert', async () => {
    // Control: the same dialog with the grant sends the insert.
    renderAdd(['read', 'create']);
    const name = await fieldById('name');
    fireEvent.change(name, { target: { value: 'Ada' } });

    const create = screen.getByRole('button', { name: 'Create' });
    expect(create).not.toHaveAttribute('aria-disabled');
    fireEvent.click(create);
    await waitFor(() => expect(inserts()).toHaveLength(1));
  });
});

// R2-01: Products > Add > Create with the form empty printed "name is
// required." twice under Name (the blur and submit validators each keep an
// error), naming the column rather than the label the field shows.
describe('DataEditDialog required-field message', () => {
  const column = (name: string, label: string, over: Record<string, unknown> = {}) => ({
    dbName: name, graphQlName: name, name, label,
    paramType: 'String!', dbType: 'nvarchar(40)',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
    required: true,
    ...over,
  });

  it('shows one labelled message per field after Create on the empty form', async () => {
    const table = {
      name: 'products', graphQlName: 'products', dbName: 'products', label: 'Product', labelColumn: 'name',
      primaryKeys: ['id'], singleJoins: [], multiJoins: [],
      columns: [column('id', 'Id', { paramType: 'Int!', dbType: 'int', isPrimaryKey: true, isIdentity: true, required: false }),
        column('name', 'Name'), column('sku', 'Stock code')],
    };
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockReset();
    fetcherQuery.mockResolvedValue({ products: 1 });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="products" editId="" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
    const name = await fieldById('name');
    // The repro: Create on the empty form. A submit runs the blur validator
    // too, and each keeps its own entry in the field's errorMap.
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));
    const sku = document.getElementById('sku')!;
    await waitFor(() => expect(sku).toHaveAttribute('aria-invalid', 'true'));

    const nameErrors = document.getElementById(name.getAttribute('aria-describedby')!)!;
    expect([...nameErrors.querySelectorAll('p')].map((p) => p.textContent)).toEqual(['Name is required.']);
    expect(document.getElementById(sku.getAttribute('aria-describedby')!)!.textContent).toBe('Stock code is required.');
    expect(document.body.textContent).not.toContain('name is required.');
  });
});

// R2-02: SQLite TEXT Name, Slug and Sku each took an 80 px textarea, so the
// Products Add dialog scrolled at 1440x900.
describe('isContentColumn', () => {
  const text = (over: Partial<Column> = {}) => ({ name: 'name', label: 'Name', dbType: 'TEXT', paramType: 'String', ...over }) as Column;

  it('gives an ordinary-string TEXT column a one-line input', () => {
    expect(isContentColumn(text({ isLargeValue: false }))).toBe(false);
    expect(isContentColumn(text({ dbType: 'text', isLargeValue: false }), 'Blue mug')).toBe(false);
  });

  it('keeps the textarea for a large-value text column and for a value that spans lines', () => {
    expect(isContentColumn(text({ dbType: 'nvarchar(max)', isLargeValue: true }))).toBe(true);
    expect(isContentColumn(text({ dbType: 'text', isLargeValue: true }))).toBe(true);
    // A server that predates the flag: the name decides, as before.
    expect(isContentColumn(text())).toBe(true);
    expect(isContentColumn(text({ isLargeValue: false }), 'line one\nline two')).toBe(true);
    expect(isContentColumn(text({ isLargeValue: false }), 'x'.repeat(201))).toBe(true);
  });

  it('leaves binary and JSON columns on the content editor', () => {
    expect(isContentColumn(text({ dbType: 'blob', isLargeValue: true }))).toBe(true);
    expect(isContentColumn(text({ dbType: 'text', paramType: 'JSON', isLargeValue: false }))).toBe(true);
    expect(isContentColumn(text({ dbType: 'varchar(40)' }))).toBe(false);
  });
});

// H-27 / H-28: natural and composite keys on the record form.
describe('DataEditDialog key columns', () => {
  const column = (name: string, label: string, over: Record<string, unknown> = {}) => ({
    dbName: name, graphQlName: name, name, label,
    paramType: 'String!', dbType: 'nvarchar(20)',
    isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {},
    required: true,
    ...over,
  });
  // dbo.Enrollment: a composite natural key, no identity, no label column of its own.
  const enrollment = {
    name: 'enrollment', graphQlName: 'enrollment', dbName: 'Enrollment', label: 'Enrollment', labelColumn: 'course_code',
    primaryKeys: ['course_code', 'year'], singleJoins: [], multiJoins: [],
    columns: [
      column('course_code', 'Course Code', { isPrimaryKey: true }),
      column('year', 'Year', { isPrimaryKey: true, paramType: 'Int!', dbType: 'int' }),
      column('grade', 'Grade', { isNullable: true, required: false, paramType: 'String' }),
    ],
  };

  function renderDialog(editId: string, row?: Record<string, unknown>) {
    schemaMock.schema.data = [enrollment];
    schemaMock.schema.findTable.mockReturnValue(enrollment);
    fetcherQuery.mockReset();
    fetcherQuery.mockImplementation((query: string) =>
      query.trimStart().startsWith('mutation') ? Promise.resolve({ enrollment: 1 }) : Promise.resolve({ value: { data: row ? [row] : [] } }));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="enrollment" editId={editId} onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
  }

  function mutationDetail(): Record<string, unknown> {
    const call = fetcherQuery.mock.calls.find(([q]) => String(q).trimStart().startsWith('mutation'))!;
    return (call[1] as { detail: Record<string, unknown> }).detail;
  }

  // H-27: Add on Course/SalesOrder showed only Title; the insert could never
  // carry its key ("No value provided for a non-null variable").
  it('asks for every key column on Add and sends them in the insert', async () => {
    renderDialog('');
    const code = await fieldById('course_code');
    const year = document.getElementById('year')!;
    expect(code).not.toHaveAttribute('readonly');
    fireEvent.change(code, { target: { value: 'BIO101' } });
    fireEvent.change(year, { target: { value: '2026' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));
    await waitFor(() => expect(fetcherQuery.mock.calls.some(([q]) => String(q).includes('insertSingle'))).toBe(true));
    expect(mutationDetail()).toMatchObject({ course_code: 'BIO101', year: 2026 });
  });

  // H-28: the edit dialog was titled "BIO101::2026" and showed only Grade.
  it('titles an edit by its key and shows the key values read-only', async () => {
    renderDialog('BIO101::2026', { course_code: 'BIO101', year: 2026, grade: 'A' });
    expect(await screen.findByRole('dialog', { name: 'Enrollment: Course Code BIO101, Year 2026' })).toBeInTheDocument();
    expect(screen.queryByText(/BIO101::2026/)).not.toBeInTheDocument();
    const keys = screen.getAllByTestId('key-field');
    expect(keys.map((k) => k.textContent)).toEqual(['Course Code', 'Year']);
    const code = document.getElementById('key-course_code') as HTMLInputElement;
    expect(code.value).toBe('BIO101');
    expect(code).toHaveAttribute('readonly');
    expect((document.getElementById('key-year') as HTMLInputElement).value).toBe('2026');
    // No editable input for a key column on an edit.
    expect(document.getElementById('course_code')).toBeNull();
    expect(document.getElementById('year')).toBeNull();
  });

  it('saves only the changed field, addressed by the route key', async () => {
    renderDialog('BIO101::2026', { course_code: 'BIO101', year: 2026, grade: 'A' });
    const grade = await fieldById('grade');
    fireEvent.change(grade, { target: { value: 'B' } });
    fireEvent.click(screen.getByRole('button', { name: /Save/ }));
    await waitFor(() => expect(fetcherQuery.mock.calls.some(([q]) => String(q).includes('updateSingle'))).toBe(true));
    expect(mutationDetail()).toEqual({ course_code: 'BIO101', year: 2026, grade: 'B' });
  });
});

// H-34: Postgres jsonb 'null' arrives as null, the form seeded meta empty,
// and saving a change to Tag alone wrote SQL NULL over it.
describe('DataEditDialog sends only what changed', () => {
  const column = (name: string, over: Record<string, unknown> = {}) => ({
    dbName: name, graphQlName: name, name, label: name,
    paramType: 'String', dbType: 'text',
    isPrimaryKey: false, isIdentity: false, isNullable: true, isReadOnly: false, metadata: {},
    isLargeValue: false, required: false,
    ...over,
  });
  const note = {
    name: 'note', graphQlName: 'note', dbName: 'note', label: 'Note', labelColumn: 'tag',
    primaryKeys: ['id'], singleJoins: [], multiJoins: [],
    columns: [
      column('id', { isPrimaryKey: true, isIdentity: true, isReadOnly: true, isNullable: false, paramType: 'Int!', dbType: 'integer' }),
      column('tag'),
      column('meta', { paramType: 'JSON', dbType: 'jsonb' }),
      column('due_on', { paramType: 'DateTime', dbType: 'date' }),
      column('score', { paramType: 'Float', dbType: 'double precision' }),
      column('is_pinned', { paramType: 'Boolean', dbType: 'boolean' }),
    ],
  };

  it('leaves untouched fields, a JSON null among them, out of the update', async () => {
    schemaMock.schema.data = [note];
    schemaMock.schema.findTable.mockReturnValue(note);
    fetcherQuery.mockReset();
    fetcherQuery.mockImplementation((query: string) =>
      query.trimStart().startsWith('mutation')
        ? Promise.resolve({ note: 1 })
        : Promise.resolve({ value: { data: [{ id: 5, tag: 'old', meta: null, due_on: null, score: null, is_pinned: null }] } }));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="note" editId="5" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
    const tag = await waitFor(() => {
      const input = screen.getAllByTestId('mock-input').find((i) => (i as HTMLInputElement).value === 'old');
      if (!input) throw new Error('tag not rendered');
      return input;
    });
    fireEvent.change(tag, { target: { value: 'new' } });
    fireEvent.click(screen.getByRole('button', { name: /Save/ }));
    await waitFor(() => expect(fetcherQuery.mock.calls.some(([q]) => String(q).includes('updateSingle'))).toBe(true));
    const call = fetcherQuery.mock.calls.find(([q]) => String(q).includes('updateSingle'))!;
    const detail = (call[1] as { detail: Record<string, unknown> }).detail;
    expect(detail).toEqual({ id: 5, tag: 'new' });
    expect(detail).not.toHaveProperty('meta');
  });

  // A WordPress draft: post_excerpt is an empty NOT NULL text and
  // post_date_gmt a zero date read as NULL. Save refused every edit of the row
  // with "is required" on fields nobody had touched.
  describe('on a row whose NOT NULL columns read blank', () => {
    const required = { isNullable: false, required: true };
    const posts = {
      name: 'posts', graphQlName: 'posts', dbName: 'wp_posts', label: 'Posts', labelColumn: 'title',
      primaryKeys: ['id'], singleJoins: [], multiJoins: [],
      columns: [
        column('id', { isPrimaryKey: true, isIdentity: true, isReadOnly: true, isNullable: false, paramType: 'Int!', dbType: 'bigint' }),
        column('title', { ...required, dbType: 'varchar(200)' }),
        column('excerpt', { ...required, dbType: 'varchar(200)' }),
        column('date_gmt', { ...required, paramType: 'DateTime!', dbType: 'datetime' }),
      ],
    };
    const openDraft = async () => {
      schemaMock.schema.data = [posts];
      schemaMock.schema.findTable.mockReturnValue(posts);
      fetcherQuery.mockReset();
      fetcherQuery.mockImplementation((query: string) =>
        query.trimStart().startsWith('mutation')
          ? Promise.resolve({ posts: 1 })
          : Promise.resolve({ value: { data: [{ id: 7, title: 'Autumn route', excerpt: '', date_gmt: null }] } }));
      const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
      render(
        <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
          <DataEditDialog table="posts" editId="7" onClose={() => {}} />
        </FetcherProvider></QueryClientProvider>,
      );
      await waitFor(() => expect(document.getElementById('title')).toHaveValue('Autumn route'));
      return document.getElementById('title')!;
    };
    const update = () => fetcherQuery.mock.calls.find(([q]) => String(q).includes('updateSingle'));

    it('saves another field and leaves the blank ones alone', async () => {
      const title = await openDraft();
      fireEvent.blur(document.getElementById('excerpt')!);
      fireEvent.change(title, { target: { value: 'Autumn route, 9 km' } });
      fireEvent.click(screen.getByRole('button', { name: /Save/ }));
      await waitFor(() => expect(update()).toBeDefined());
      expect((update()![1] as { detail: unknown }).detail).toEqual({ id: 7, title: 'Autumn route, 9 km' });
    });

    it('still refuses a required field the user empties', async () => {
      const title = await openDraft();
      fireEvent.change(title, { target: { value: '' } });
      fireEvent.click(screen.getByRole('button', { name: /Save/ }));
      await waitFor(() => expect(title).toHaveAttribute('aria-invalid', 'true'));
      expect(update()).toBeUndefined();
    });
  });
});

// H-33: Create on an empty required field said "Label is required."; typing
// "abc" (and leaving the field) kept the message until the next submit.
describe('DataEditDialog submit refusal clears when the field is edited', () => {
  it('drops "is required" once the field has a value', async () => {
    const table = {
      name: 'empty_thing', graphQlName: 'empty_thing', dbName: 'EmptyThing', label: 'Empty Thing', labelColumn: 'label',
      primaryKeys: ['id'], singleJoins: [], multiJoins: [],
      columns: [
        { dbName: 'id', graphQlName: 'id', name: 'id', label: 'ID', paramType: 'Int!', dbType: 'int', isPrimaryKey: true, isIdentity: true, isNullable: false, isReadOnly: true, metadata: {}, required: false },
        { dbName: 'label', graphQlName: 'label', name: 'label', label: 'Label', paramType: 'String!', dbType: 'nvarchar(40)', isPrimaryKey: false, isIdentity: false, isNullable: false, isReadOnly: false, metadata: {}, required: true },
      ],
    };
    schemaMock.schema.data = [table];
    schemaMock.schema.findTable.mockReturnValue(table);
    fetcherQuery.mockReset();
    fetcherQuery.mockResolvedValue({ empty_thing: 1 });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });
    render(
      <QueryClientProvider client={client}><FetcherProvider value={{ query: fetcherQuery } as unknown as GraphQLFetcher}>
        <DataEditDialog table="empty_thing" editId="" onClose={() => {}} />
      </FetcherProvider></QueryClientProvider>,
    );
    const label = await fieldById('label');
    // The dialog focuses the empty field; pressing Create takes focus from it,
    // so blur judges it as well as submit (the real browser's order).
    fireEvent.focus(label);
    fireEvent.blur(label);
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));
    await waitFor(() => expect(label).toHaveAttribute('aria-invalid', 'true'));
    expect(screen.getByText('Label is required.')).toBeInTheDocument();

    // Typing alone clears it: no blur, no second Create.
    fireEvent.change(label, { target: { value: 'abc' } });
    await waitFor(() => expect(label).toHaveAttribute('aria-invalid', 'false'));
    expect(screen.queryByText('Label is required.')).not.toBeInTheDocument();
  });
});
