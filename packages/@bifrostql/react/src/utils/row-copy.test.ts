import { describe, it, expect } from 'vitest';
import {
  cellCopyText,
  quoteSqlIdentifier,
  rowsToTsv,
  rowToInsert,
  rowToJson,
  sqlLiteral,
  type CopyColumn,
} from './row-copy';

const columns: CopyColumn[] = [
  { name: 'id', kind: 'number', label: 'Id' },
  { name: 'title', label: 'Title' },
  { name: 'published', kind: 'boolean', label: 'Published' },
  { name: 'note', dbName: 'note text', label: 'Note' },
];
const row = {
  id: '9007199254740993',
  title: 'O\'Brien\tsays "hi"',
  published: true,
  note: null,
};

describe('cellCopyText', () => {
  it('copies NULL as empty, objects as JSON and the rest as their text', () => {
    expect(cellCopyText(null)).toBe('');
    expect(cellCopyText(undefined)).toBe('');
    expect(cellCopyText({ a: 1 })).toBe('{"a":1}');
    expect(cellCopyText(false)).toBe('false');
    expect(cellCopyText(12.5)).toBe('12.5');
  });
});

describe('rowsToTsv', () => {
  it('writes a label header and quotes a field holding a tab or quote', () => {
    expect(rowsToTsv(columns, [row])).toBe(
      'Id\tTitle\tPublished\tNote\n9007199254740993\t"O\'Brien\tsays ""hi"""\ttrue\t',
    );
  });
});

describe('rowsToTsv formula cells', () => {
  it('neutralises a cell a spreadsheet would run as a formula, and leaves a negative number', () => {
    expect(
      rowsToTsv(
        [{ name: 'a' }, { name: 'b', kind: 'number' }],
        [{ a: '=HYPERLINK("x")', b: -5 }],
      ),
    ).toBe('a\tb\n"\'=HYPERLINK(""x"")"\t-5');
  });
});

describe('rowToJson', () => {
  it('keys by column name and keeps a BigInt key a string', () => {
    expect(JSON.parse(rowToJson(columns, row))).toEqual({
      id: '9007199254740993',
      title: 'O\'Brien\tsays "hi"',
      published: true,
      note: null,
    });
  });
});

describe('quoteSqlIdentifier', () => {
  it('quotes per engine, doubling the closing quote', () => {
    expect(quoteSqlIdentifier('a]b', 'sqlserver')).toBe('[a]]b]');
    expect(quoteSqlIdentifier('a"b', 'postgres')).toBe('"a""b"');
    expect(quoteSqlIdentifier('a"b', 'sqlite')).toBe('"a""b"');
    expect(quoteSqlIdentifier('a`b', 'mysql')).toBe('`a``b`');
    expect(quoteSqlIdentifier('a"b')).toBe('"a""b"');
  });
});

describe('sqlLiteral', () => {
  it('writes a number column bare only when its value is a number literal', () => {
    expect(sqlLiteral('9007199254740993', 'number', 'postgres')).toBe(
      '9007199254740993',
    );
    expect(sqlLiteral(-1.5e3, 'number', 'postgres')).toBe('-1500');
    expect(sqlLiteral('1; DROP TABLE t', 'number', 'postgres')).toBe(
      "'1; DROP TABLE t'",
    );
  });

  it.each([
    ['0', true],
    ['12', true],
    ['12.', true],
    ['12.5', true],
    ['.5', true],
    ['-.5', true],
    ['-3', true],
    ['1e5', true],
    ['1.E-5', true],
    ['.5e+10', true],
    ['', false],
    ['.', false],
    ['-', false],
    ['+1', false],
    ['1..2', false],
    ['1e', false],
    ['e5', false],
    ['1.2.3', false],
    [' 1', false],
    ['1 ', false],
    ['0x10', false],
    ['Infinity', false],
    ['NaN', false],
  ])('classifies %j as a number literal: %s', (text, bare) => {
    expect(sqlLiteral(text, 'number', 'postgres')).toBe(
      bare ? text : `'${text}'`,
    );
  });

  it('classifies a long digit run that is not a number in linear time', () => {
    const text = '0'.repeat(50_000) + 'x';
    const start = performance.now();
    expect(sqlLiteral(text, 'number', 'postgres')).toBe(`'${text}'`);
    expect(performance.now() - start).toBeLessThan(50);
  });

  it('writes booleans the way each engine stores them', () => {
    expect(sqlLiteral(true, 'boolean', 'postgres')).toBe('TRUE');
    expect(sqlLiteral(false, 'boolean', 'sqlserver')).toBe('0');
    expect(sqlLiteral(true, 'boolean', 'mysql')).toBe('1');
    expect(sqlLiteral(true, 'boolean', 'sqlite')).toBe('1');
  });

  it('quotes strings per engine', () => {
    expect(sqlLiteral("it's", 'text', 'sqlserver')).toBe("N'it''s'");
    expect(sqlLiteral("it's \\n", 'text', 'postgres')).toBe("'it''s \\n'");
    expect(sqlLiteral("it's \\n", 'text', 'mysql')).toBe("'it''s \\\\n'");
    expect(sqlLiteral({ a: "b'" }, 'text', 'sqlite')).toBe('\'{"a":"b\'\'"}\'');
    expect(sqlLiteral(null, 'text', 'sqlite')).toBe('NULL');
  });
});

describe('rowToInsert', () => {
  it('writes one schema-qualified statement for SQL Server', () => {
    expect(
      rowToInsert({
        table: 'posts',
        schema: 'dbo',
        columns,
        row,
        dialect: 'sqlserver',
      }),
    ).toBe(
      "INSERT INTO [dbo].[posts] ([id], [title], [published], [note text]) VALUES (9007199254740993, N'O''Brien\tsays \"hi\"', 1, NULL);",
    );
  });

  it('leaves the schema off for SQLite', () => {
    expect(
      rowToInsert({
        table: 'posts',
        schema: 'main',
        columns: columns.slice(0, 1),
        row,
        dialect: 'sqlite',
      }),
    ).toBe('INSERT INTO "posts" ("id") VALUES (9007199254740993);');
  });
});
