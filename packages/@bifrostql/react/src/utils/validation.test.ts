import { describe, it, expect } from 'vitest';
import {
  validateRow,
  validateField,
  validationCode,
  textLength,
  integerRange,
  COLUMN_RULE_FIELDS,
  validationMessage,
  type ColumnRules,
  type TableRules,
} from './validation';
import {
  BifrostGraphQLError,
  BifrostValidationError,
  isGraphQLAnswer,
} from './graphql-client';

function table(...columns: ColumnRules[]): TableRules {
  return { graphQlName: 'contacts', columns };
}

/** The messages `validateRow` returns for one column and one value. */
function messages(
  column: ColumnRules,
  value: unknown,
  mode: 'insert' | 'update' = 'update',
): string[] {
  return validateRow(table(column), { [column.graphQlName]: value }, mode).map(
    (e) => e.message,
  );
}

// H-30: a bad uniqueidentifier came back as "A database error occurred" with
// no field marked. The server's SchemaDerivedValueValidator now refuses it,
// and this mirror refuses the same text in the same words.
describe('validateRow: GUID and network-address columns', () => {
  const guid = (dbType: string) => ({
    graphQlName: 'externalGuid',
    paramType: 'String',
    dbType,
  });
  const inet = { graphQlName: 'clientIp', paramType: 'String', dbType: 'inet' };
  const guidMessage =
    'externalGuid must be a valid GUID (for example 3f2504e0-4f89-11d3-9a0c-0305e82c3301).';
  const inetMessage =
    'clientIp must be a valid IP address (for example 192.168.0.1 or 10.0.0.0/8).';

  it.each(['uniqueidentifier', 'uuid'])(
    'refuses text that is not a GUID in a %s column',
    (dbType) => {
      expect(messages(guid(dbType), 'not-a-guid')).toEqual([guidMessage]);
      expect(
        messages(guid(dbType), '3f2504e0-4f89-11d3-9a0c-0305e82c330'),
      ).toEqual([guidMessage]);
      expect(
        validationCode(
          validateRow(table(guid(dbType)), { externalGuid: 'x' }, 'update'),
        ),
      ).toBe('INVALID_VALUE');
    },
  );

  it('accepts the GUID forms the server parses', () => {
    for (const text of [
      '3f2504e0-4f89-11d3-9a0c-0305e82c3301',
      '{3F2504E0-4F89-11D3-9A0C-0305E82C3301}',
      '3f2504e04f8911d39a0c0305e82c3301',
      ' 3f2504e0-4f89-11d3-9a0c-0305e82c3301 ',
    ]) {
      expect(messages(guid('uniqueidentifier'), text)).toEqual([]);
    }
  });

  it('accepts the uuid spellings PostgreSQL reads, and still refuses a misplaced hyphen', () => {
    for (const text of [
      'aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa',
      '{3f2504e0-4f8911d3-9a0c0305-e82c3301}',
    ]) {
      expect(messages(guid('uuid'), text)).toEqual([]);
    }
    expect(
      messages(guid('uuid'), 'aaaaa-aaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa'),
    ).toEqual([guidMessage]);
  });

  it('refuses an inet value that is not an address, and accepts v4, v6 and prefixes', () => {
    for (const bad of [
      'not-an-ip',
      '300.1.1.1',
      '10.0.0.0/33',
      '1',
      '10.1',
      '1:2:3',
    ]) {
      expect(messages(inet, bad)).toEqual([inetMessage]);
    }
    for (const good of [
      '192.168.10.20',
      '10.0.0.0/8',
      '2001:db8::1',
      '2001:db8::1/64',
      '::1',
      '::ffff:10.0.0.1',
    ]) {
      expect(messages(inet, good)).toEqual([]);
    }
  });
});

// A PostgreSQL interval column takes text like a GUID does; text the engine
// cannot read came back INVALID_VALUE with no field named. Same rule and words
// as the server's SchemaDerivedValueValidator (IntervalMessage).
describe('validateRow: PostgreSQL interval columns', () => {
  const span = { graphQlName: 'span', paramType: 'String', dbType: 'interval' };
  const message =
    'span must be a valid interval (for example 1 day 02:30:00, 3 hours or P1DT2H30M).';

  it('refuses text that is not an interval', () => {
    for (const bad of [
      'soon',
      '1 fortnight',
      '1 day xyz',
      '10:00:00:00',
      'P',
      'PT',
      'P1DT',
      'P1Q',
      '1 day\nDROP',
    ]) {
      expect(messages(span, bad)).toEqual([message]);
    }
    expect(
      validationCode(validateRow(table(span), { span: 'soon' }, 'update')),
    ).toBe('INVALID_VALUE');
  });

  it('accepts every form PostgreSQL reads', () => {
    for (const good of [
      '1 day',
      '1day',
      '3 hours 20 minutes',
      '-1.5 hours',
      '1 year 2 mons 3 days',
      '@ 2 weeks ago',
      '10:00:00',
      '1 10:00:00.5',
      '-00:30',
      '1-2',
      '5',
      '2 centuries 1 millennium 3 decades',
      '250 ms 10 us',
      'P1Y2M3DT4H5M6S',
      'PT1H',
      'P1W',
      'pt30m',
      'P0001-02-03T04:05:06',
      ' 1 day ',
    ]) {
      expect(messages(span, good)).toEqual([]);
    }
  });
});

describe('validateRow: declared rules, worded as the server words them', () => {
  it('minLength and maxLength count characters of the string form', () => {
    const name = { graphQlName: 'name', minLength: 3, maxLength: 5 };
    expect(messages(name, 'ab')).toEqual([
      'name must be at least 3 characters.',
    ]);
    expect(messages(name, 'abcdef')).toEqual([
      'name must be at most 5 characters.',
    ]);
    expect(messages(name, 'abcd')).toEqual([]);
    // The server measures Convert.ToString(value), so a number has a length too.
    expect(messages({ graphQlName: 'code', maxLength: 2 }, 123)).toEqual([
      'code must be at most 2 characters.',
    ]);
  });

  // A-14: 'TooLong🌻🌻🌻' is ten characters, which a MySQL VARCHAR(10) holds,
  // but thirteen UTF-16 units; the form refused it with "13/10".
  it("maxLength counts in the column's lengthUnit, as its database does", () => {
    const value = 'TooLong🌻🌻🌻';
    const code = (lengthUnit?: string) => ({
      graphQlName: 'courseCode',
      maxLength: 10,
      lengthUnit,
    });
    expect(messages(code('codePoints'), value)).toEqual([]);
    expect(messages(code('codePoints'), value + 'x')).toEqual([
      'courseCode must be at most 10 characters.',
    ]);
    // SQL Server nvarchar(10): byte-pairs, so the same value does not fit.
    expect(messages(code('utf16CodeUnits'), value)).toEqual([
      'courseCode must be at most 10 characters.',
    ]);
    // SQL Server varchar(10) under a UTF-8 collation: bytes (7 + 3 x 4).
    expect(messages(code('utf8Bytes'), 'TooLong')).toEqual([]);
    expect(messages(code('utf8Bytes'), 'TooLongé€')).toEqual([
      'courseCode must be at most 10 characters.',
    ]);
    // A server before lengthUnit counted UTF-16 units: so does an absent unit.
    expect(messages(code(undefined), value)).toEqual([
      'courseCode must be at most 10 characters.',
    ]);
    // minLength counts the same way.
    expect(
      messages(
        { graphQlName: 'c', minLength: 4, lengthUnit: 'codePoints' },
        '🌻🌻🌻',
      ),
    ).toEqual(['c must be at least 4 characters.']);
  });

  it('textLength measures code points, UTF-16 units and UTF-8 bytes', () => {
    const value = 'TooLong🌻🌻🌻';
    expect(textLength(value, 'codePoints')).toBe(10);
    expect(textLength(value, 'utf16CodeUnits')).toBe(13);
    expect(textLength(value, 'utf8Bytes')).toBe(19);
    expect(textLength(value, null)).toBe(13);
    // A lone surrogate counts one code point, as the server's rune count does.
    expect(textLength('a\ud83c', 'codePoints')).toBe(2);
  });

  it('the schema read selects lengthUnit with the length rules', () => {
    expect(COLUMN_RULE_FIELDS.split(' ')).toContain('lengthUnit');
  });

  it('integerRange gives each GraphQL integer scalar its range', () => {
    expect(integerRange('Short!')).toEqual({ min: -32768n, max: 32767n });
    expect(integerRange('Byte')).toEqual({ min: 0n, max: 255n });
    expect(integerRange('Int')).toEqual({
      min: -2147483648n,
      max: 2147483647n,
    });
    expect(integerRange('BigInt!')).toEqual({
      min: -(2n ** 63n),
      max: 2n ** 63n - 1n,
    });
    expect(integerRange('Decimal')).toBeUndefined();
    expect(integerRange('String')).toBeUndefined();
  });

  it('min and max compare numbers, also when the value is decimal text', () => {
    const age = { graphQlName: 'age', min: '18', max: '120' };
    expect(messages(age, 17)).toEqual(['age must be at least 18.']);
    expect(messages(age, '121')).toEqual(['age must be at most 120.']);
    expect(messages(age, 18)).toEqual([]);
    expect(messages(age, 120)).toEqual([]);
  });

  it('prints a numeric bound as the parsed decimal, keeping its scale', () => {
    expect(messages({ graphQlName: 'price', min: '+0.50' }, 0.1)).toEqual([
      'price must be at least 0.50.',
    ]);
  });

  it('min and max that are dates compare dates and print yyyy-MM-dd', () => {
    const due = {
      graphQlName: 'due',
      dbType: 'date',
      min: '2020-01-01',
      max: '2030-12-31T00:00:00Z',
    };
    expect(messages(due, '2019-12-31')).toEqual([
      'due must be on or after 2020-01-01.',
    ]);
    expect(messages(due, '2031-01-01')).toEqual([
      'due must be on or before 2030-12-31.',
    ]);
    expect(messages(due, '2020-01-01')).toEqual([]);
  });

  it('step counts increments from min, or from 0', () => {
    expect(messages({ graphQlName: 'qty', step: '5' }, 12)).toEqual([
      'qty must be in increments of 5.',
    ]);
    expect(messages({ graphQlName: 'qty', step: '5' }, 15)).toEqual([]);
    expect(messages({ graphQlName: 'qty', min: '1', step: '5' }, 11)).toEqual(
      [],
    );
    expect(messages({ graphQlName: 'qty', min: '1', step: '5' }, 10)).toEqual([
      'qty must be in increments of 5.',
    ]);
    // Float noise must not refuse an exact multiple.
    expect(messages({ graphQlName: 'rate', step: '0.1' }, 0.3)).toEqual([]);
  });

  it('pattern is a full-string match, even when it starts with ^', () => {
    const zip = { graphQlName: 'zip', pattern: '[0-9]{5}' };
    expect(messages(zip, 'abc12345def')).toEqual(['zip is invalid.']);
    expect(messages(zip, '12345')).toEqual([]);
    // ^[a-z]+ alone would accept "abc123"; the server anchors it as ^(?:^[a-z]+)$.
    expect(
      messages({ graphQlName: 'slug', pattern: '^[a-z]+' }, 'abc123'),
    ).toEqual(['slug is invalid.']);
  });

  it('pattern uses patternMessage when the column declares one', () => {
    expect(
      messages(
        {
          graphQlName: 'email',
          pattern: '[^@]+@[^@]+',
          patternMessage: 'Email must be valid.',
        },
        'nope',
      ),
    ).toEqual(['Email must be valid.']);
  });

  it('a pattern JavaScript cannot compile is left to the server', () => {
    expect(messages({ graphQlName: 'x', pattern: '(' }, 'anything')).toEqual(
      [],
    );
  });

  it('inputType email and url', () => {
    expect(
      messages({ graphQlName: 'email', inputType: 'email' }, 'a b@c.com'),
    ).toEqual(['email must be a valid email address.']);
    expect(
      messages({ graphQlName: 'email', inputType: 'email' }, 'a@c.com'),
    ).toEqual([]);
    expect(
      messages({ graphQlName: 'site', inputType: 'url' }, 'ftp://x.com'),
    ).toEqual(['site must be a valid URL.']);
    expect(
      messages({ graphQlName: 'site', inputType: 'url' }, 'https://x.com'),
    ).toEqual([]);
  });

  it('enumValues accepts only a listed value', () => {
    const status = { graphQlName: 'status', enumValues: ['open', 'closed'] };
    expect(messages(status, 'pending')).toEqual([
      'status must be one of: open, closed.',
    ]);
    expect(messages(status, 'open')).toEqual([]);
  });

  it('enumValues on a numeric column compares numbers, on a text column text', () => {
    const weight = {
      graphQlName: 'weight',
      paramType: 'Decimal',
      enumValues: ['0.5', '1', '1.50'],
    };
    expect(messages(weight, 1.0)).toEqual([]);
    expect(messages(weight, '1.0')).toEqual([]);
    expect(messages(weight, 1.5)).toEqual([]);
    expect(messages(weight, '0.50')).toEqual([]);
    expect(messages(weight, 2)).toEqual([
      'weight must be one of: 0.5, 1, 1.50.',
    ]);
    const big = {
      graphQlName: 'big',
      paramType: 'BigInt!',
      enumValues: ['9007199254740993'],
    };
    expect(messages(big, '9007199254740993')).toEqual([]);
    expect(messages(big, '9007199254740992')).toEqual([
      'big must be one of: 9007199254740993.',
    ]);
    const grade = {
      graphQlName: 'grade',
      paramType: 'String',
      enumValues: ['1', '2'],
    };
    expect(messages(grade, '1.0')).toEqual(['grade must be one of: 1, 2.']);
  });

  it('enumValues refuses blank text, which the column would store', () => {
    const status = { graphQlName: 'status', enumValues: ['open', 'closed'] };
    expect(messages(status, '')).toEqual([
      'status must be one of: open, closed.',
    ]);
    expect(messages(status, '   ')).toEqual([
      'status must be one of: open, closed.',
    ]);
    expect(messages(status, null)).toEqual([]);
  });

  it('collects every refusal for a column, in the server order', () => {
    const code = { graphQlName: 'code', minLength: 4, pattern: '[A-Z]+' };
    expect(messages(code, 'ab')).toEqual([
      'code must be at least 4 characters.',
      'code is invalid.',
    ]);
  });
});

describe('validateRow: type-derived checks answer INVALID_VALUE', () => {
  it('an unparseable date, date/time or time', () => {
    expect(
      messages({ graphQlName: 'due', dbType: 'date' }, 'tomorrow'),
    ).toEqual(['due must be a valid date (ISO 8601).']);
    expect(
      messages({ graphQlName: 'at', dbType: 'datetime2(7)' }, 'soon'),
    ).toEqual(['at must be a valid date/time (ISO 8601).']);
    expect(
      messages(
        { graphQlName: 'at', dbType: 'timestamp with time zone' },
        '2024-05-01T10:00:00Z',
      ),
    ).toEqual([]);
    expect(messages({ graphQlName: 'opens', dbType: 'time' }, '9am')).toEqual([
      'opens must be a valid time (ISO 8601).',
    ]);
    expect(messages({ graphQlName: 'opens', dbType: 'time' }, '09:30')).toEqual(
      [],
    );
  });

  it('integer columns refuse fractions, text and out-of-range values', () => {
    const qty = { graphQlName: 'qty', paramType: 'Short!' };
    expect(messages(qty, 1.5)).toEqual(['qty must be a whole number.']);
    expect(messages(qty, 'many')).toEqual(['qty must be a whole number.']);
    expect(messages(qty, 40000)).toEqual([
      'qty must be between -32768 and 32767.',
    ]);
    expect(messages(qty, '12')).toEqual([]);
  });

  it('BigInt is bounded as text, without rounding through a number', () => {
    const id = { graphQlName: 'id', paramType: 'BigInt' };
    expect(messages(id, '9223372036854775807')).toEqual([]);
    expect(messages(id, '9223372036854775808')).toEqual([
      'id must be between -9223372036854775808 and 9223372036854775807.',
    ]);
  });

  it('precision limits the digits before the decimal point; extra fraction digits pass', () => {
    const amount = {
      graphQlName: 'amount',
      paramType: 'Decimal',
      precision: 7,
      scale: 2,
    };
    expect(messages(amount, '123456.00')).toEqual([
      'amount must have at most 5 digits before the decimal point.',
    ]);
    expect(messages(amount, '12345.6789')).toEqual([]);
    expect(messages(amount, 'abc')).toEqual(['amount must be a number.']);
  });

  it('gives each refusal its code', () => {
    const errors = validateRow(
      table(
        { graphQlName: 'qty', paramType: 'Int', min: '1' },
        { graphQlName: 'name', required: true },
      ),
      { qty: 1.5, name: '' },
      'insert',
    );
    expect(errors).toEqual([
      {
        field: 'qty',
        message: 'qty must be a whole number.',
        code: 'INVALID_VALUE',
      },
      {
        field: 'name',
        message: 'name is required.',
        code: 'BIFROST_EXECUTION_ERROR',
      },
    ]);
  });
});

describe('validateRow: required follows insert vs update', () => {
  const rules = table(
    { graphQlName: 'name', required: true },
    { graphQlName: 'email', required: true, maxLength: 50 },
    { graphQlName: 'notes', maxLength: 5 },
  );

  it('insert demands every required field', () => {
    expect(
      validateRow(rules, { notes: 'hi' }, 'insert').map((e) => e.message),
    ).toEqual(['name is required.', 'email is required.']);
  });

  it('insert is the default mode', () => {
    expect(validateRow(rules, {})).toHaveLength(2);
  });

  it('a partial update does not demand untouched required fields', () => {
    expect(validateRow(rules, { notes: 'hi' }, 'update')).toEqual([]);
  });

  it('an update that sends a required field blank is refused', () => {
    expect(
      validateRow(rules, { name: '   ' }, 'update').map((e) => e.message),
    ).toEqual(['name is required.']);
    expect(
      validateRow(rules, { name: null }, 'update').map((e) => e.message),
    ).toEqual(['name is required.']);
  });

  it('a key present with undefined is not sent, so it is not checked', () => {
    expect(validateRow(rules, { name: undefined }, 'update')).toEqual([]);
  });

  it('a blank optional field skips every other rule', () => {
    expect(validateRow(rules, { notes: '' }, 'update')).toEqual([]);
  });

  it('a column the table does not list is not checked', () => {
    expect(validateRow(rules, { secret: 'x'.repeat(500) }, 'update')).toEqual(
      [],
    );
  });

  it('checks nothing while the rules load', () => {
    expect(validateRow(undefined, {}, 'insert')).toEqual([]);
  });
});

describe('validateField', () => {
  it('checks one sent value; required refuses only a blank', () => {
    const name = { graphQlName: 'name', required: true, maxLength: 3 };
    expect(validateField(name, '')[0]?.message).toBe('name is required.');
    expect(validateField(name, 'abcd')[0]?.message).toBe(
      'name must be at most 3 characters.',
    );
    expect(validateField(name, 'abc')).toEqual([]);
  });
});

describe('BifrostValidationError: the server error shape', () => {
  it('carries the joined server message and a declared-rule code', () => {
    const errors = validateRow(
      table(
        { graphQlName: 'name', required: true },
        { graphQlName: 'age', min: '18' },
      ),
      { age: 3 },
      'insert',
    );
    const error = new BifrostValidationError(errors);
    expect(error).toBeInstanceOf(BifrostGraphQLError);
    expect(error.message).toBe('name is required.; age must be at least 18.');
    expect(error.code).toBe('BIFROST_EXECUTION_ERROR');
    expect(error.errors).toEqual([
      {
        message: 'name is required.; age must be at least 18.',
        extensions: { code: 'BIFROST_EXECUTION_ERROR' },
      },
    ]);
    expect(error.fieldErrors.map((e) => e.field)).toEqual(['name', 'age']);
  });

  it('answers INVALID_VALUE only when every refusal is type-derived', () => {
    const typeOnly = validateRow(
      table({ graphQlName: 'qty', paramType: 'Int' }),
      { qty: 'x' },
    );
    expect(validationCode(typeOnly)).toBe('INVALID_VALUE');
    expect(new BifrostValidationError(typeOnly).code).toBe('INVALID_VALUE');
    expect(validationMessage(typeOnly)).toBe('qty must be a whole number.');
  });

  it('is not a server answer: nothing was sent', () => {
    const error = new BifrostValidationError([
      {
        field: 'name',
        message: 'name is required.',
        code: 'BIFROST_EXECUTION_ERROR',
      },
    ]);
    expect(isGraphQLAnswer(error)).toBe(false);
    expect(isGraphQLAnswer(new BifrostGraphQLError([{ message: 'x' }]))).toBe(
      true,
    );
  });
});

// CodeQL js/polynomial-redos: each input below backtracked quadratically
// through the old regex (seconds to minutes at this length); the fixed code
// is linear and answers in well under a millisecond. The budget is wide so
// only the quadratic shape can miss it.

describe('numeric enum check on a long zero run', () => {
  it('compares 1000…01 against the list in linear time', () => {
    const level = {
      graphQlName: 'level',
      paramType: 'Decimal',
      enumValues: ['1', '2'],
    };
    const text = '1' + '0'.repeat(100_000) + '1';
    const started = performance.now();
    expect(validateField(level, text)[0]?.message).toBe(
      'level must be one of: 1, 2.',
    );
    expect(performance.now() - started).toBeLessThan(500);
  });

  it('still treats trailing zeros as the same number', () => {
    const level = {
      graphQlName: 'level',
      paramType: 'Decimal',
      enumValues: ['1.50'],
    };
    expect(validateField(level, '1.5000')).toEqual([]);
  });
});
