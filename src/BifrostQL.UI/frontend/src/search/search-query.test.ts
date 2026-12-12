import { describe, expect, it } from 'vitest';
import {
  addOperator, chipLabel, DEFAULT_ADVANCED, highlightTerms, MAX_TERM_LENGTH, panelOf, parseQuery, removeToken,
  splitTokens, tokenize, toPayload, withPanel, type AdvancedState,
} from './search-query';

const req = (q: string) => parseQuery(q).request;

describe('splitTokens', () => {
  it('splits on whitespace and keeps a quoted phrase, also after an operator, as one token', () => {
    expect(splitTokens('  email  "acme corp" column:"first name" -x  ')).toEqual(['email', '"acme corp"', 'column:"first name"', '-x']);
  });

  it('takes an unclosed quote to the end of the box', () => {
    expect(splitTokens('a "b c')).toEqual(['a', '"b c']);
  });
});

describe('parseQuery: terms', () => {
  it('reads plain words as AND-ed clauses matched anywhere, contains by default', () => {
    expect(req('email customer').clauses).toEqual([
      { negated: false, anyOf: [{ field: 'any', text: 'email', mode: 'contains' }] },
      { negated: false, anyOf: [{ field: 'any', text: 'customer', mode: 'contains' }] },
    ]);
  });

  it('reads "a phrase" as one contains term with its spaces', () => {
    expect(req('"acme corp"').clauses).toEqual([{ negated: false, anyOf: [{ field: 'any', text: 'acme corp', mode: 'contains' }] }]);
  });

  it('reads word* as a prefix term', () => {
    expect(req('cust*').clauses[0].anyOf[0]).toEqual({ field: 'any', text: 'cust', mode: 'prefix' });
  });

  it('a lone * is a word, not an empty prefix', () => {
    expect(req('*').clauses[0].anyOf[0]).toEqual({ field: 'any', text: '*', mode: 'contains' });
  });

  it('reads -word as its own negated clause', () => {
    expect(req('email -backup').clauses).toEqual([
      { negated: false, anyOf: [{ field: 'any', text: 'email', mode: 'contains' }] },
      { negated: true, anyOf: [{ field: 'any', text: 'backup', mode: 'contains' }] },
    ]);
  });

  it('a lone - is a word', () => {
    expect(req('-').clauses[0]).toEqual({ negated: false, anyOf: [{ field: 'any', text: '-', mode: 'contains' }] });
  });

  it('joins a OR b (upper case) and a | b into one clause; lower-case or is a word', () => {
    expect(req('email OR phone').clauses).toEqual([{ negated: false, anyOf: [
      { field: 'any', text: 'email', mode: 'contains' }, { field: 'any', text: 'phone', mode: 'contains' }] }]);
    expect(req('a | b OR c').clauses).toHaveLength(1);
    expect(req('a | b OR c').clauses[0].anyOf.map((a) => a.text)).toEqual(['a', 'b', 'c']);
    expect(req('email or phone').clauses.map((c) => c.anyOf[0].text)).toEqual(['email', 'or', 'phone']);
  });

  it('joins object operators with OR too', () => {
    expect(req('table:orders OR column:status').clauses).toEqual([{ negated: false, anyOf: [
      { field: 'table', text: 'orders', mode: 'contains' }, { field: 'column', text: 'status', mode: 'contains' }] }]);
  });

  it('hints at a stray OR and reads it as nothing', () => {
    for (const q of ['OR email', 'email OR', '-a OR b', 'kind:table OR b']) {
      const parsed = parseQuery(q);
      expect(parsed.hints.join(' '), q).toMatch(/OR (needs|joins)/);
      expect(parsed.request.clauses.every((c) => c.anyOf.length === 1), q).toBe(true);
    }
  });

  it('cuts a term at the host limit and says so', () => {
    const parsed = parseQuery('x'.repeat(MAX_TERM_LENGTH + 5));
    expect(parsed.request.clauses[0].anyOf[0].text).toHaveLength(MAX_TERM_LENGTH);
    expect(parsed.hints.some((h) => h.includes('cut'))).toBe(true);
  });
});

describe('parseQuery: object operators', () => {
  it.each([
    ['table:orders', 'table'], ['view:v', 'view'], ['column:email', 'column'], ['col:email', 'column'],
    ['index:ix', 'index'], ['idx:ix', 'index'], ['fk:customer', 'fk'], ['constraint:ck', 'constraint'],
    ['proc:refresh', 'procedure'], ['procedure:refresh', 'procedure'], ['function:f', 'function'], ['fn:f', 'function'],
    ['trigger:t', 'trigger'], ['sequence:s', 'sequence'], ['seq:s', 'sequence'], ['content:alice', 'content'],
  ])('%s targets %s', (q, field) => {
    expect(req(q).clauses[0].anyOf[0].field).toBe(field);
  });

  it('is case-insensitive in the operator name, and keeps the value as typed', () => {
    expect(req('TABLE:Orders').clauses[0].anyOf[0]).toEqual({ field: 'table', text: 'Orders', mode: 'contains' });
  });

  it('takes a quoted and a prefix value', () => {
    expect(req('column:"first name"').clauses[0].anyOf[0]).toEqual({ field: 'column', text: 'first name', mode: 'contains' });
    expect(req('table:ord*').clauses[0].anyOf[0]).toEqual({ field: 'table', text: 'ord', mode: 'prefix' });
  });

  it('negates an object operator', () => {
    expect(req('-column:id').clauses[0]).toEqual({ negated: true, anyOf: [{ field: 'column', text: 'id', mode: 'contains' }] });
  });

  it('hints at an operator with no value and sends nothing for it', () => {
    const parsed = parseQuery('table:');
    expect(parsed.request.clauses).toEqual([]);
    expect(parsed.hints).toEqual(['table: needs a value after the colon.']);
    expect(parsed.empty).toBe(true);
  });
});

describe('parseQuery: unknown operators', () => {
  it('keeps foo:bar as a plain term and says so, never dropping it', () => {
    const parsed = parseQuery('foo:bar email');
    expect(parsed.request.clauses[0].anyOf[0]).toEqual({ field: 'any', text: 'foo:bar', mode: 'contains' });
    expect(parsed.hints).toEqual(['"foo:" is not an operator, so "foo:bar" is searched as text.']);
    expect(tokenize('foo:bar')[0].unknownOp).toBe('foo');
  });

  it('reads a word with a colon that is not an operator shape as text without a hint', () => {
    const parsed = parseQuery('12:30 a1:b');
    expect(parsed.request.clauses.map((c) => c.anyOf[0].text)).toEqual(['12:30', 'a1:b']);
    expect(parsed.hints).toEqual([]);
  });
});

describe('parseQuery: scopes and switches', () => {
  it('reads kind: lists, aliases and exclusions', () => {
    const r = req('kind:table,proc kind:rows -kind:column');
    expect(r.kinds).toEqual(['table', 'procedure', 'content']);
    expect(r.excludeKinds).toEqual(['column']);
  });

  it('hints at an unknown kind', () => {
    expect(parseQuery('kind:widget').hints[0]).toMatch(/kind: has no "widget"/);
  });

  it('reads schema:, in: and type: with their exclusions; type values lower-cased', () => {
    const r = req('schema:sales -schema:audit in:sales.orders -in:logs type:Text -type:json');
    expect(r.schemas).toEqual(['sales']);
    expect(r.excludeSchemas).toEqual(['audit']);
    expect(r.tables).toEqual(['sales.orders']);
    expect(r.excludeTables).toEqual(['logs']);
    expect(r.types).toEqual(['text']);
    expect(r.excludeTypes).toEqual(['json']);
  });

  it('reads -content and -hidden as switches, not negated words', () => {
    const r = req('email -content -hidden');
    expect(r.content).toBe(false);
    expect(r.includeHidden).toBe(false);
    expect(r.clauses).toHaveLength(1);
  });

  it('match: sets the default mode of plain values, wherever it is typed, but not phrases or prefixes', () => {
    const r = req('email column:id "a b" x* match:exact');
    expect(r.clauses.map((c) => c.anyOf[0].mode)).toEqual(['exact', 'exact', 'contains', 'prefix']);
    expect(parseQuery('match:fuzzy a').hints[0]).toMatch(/match: takes/);
  });

  it('a scope alone is a search (list every procedure); an empty box is not', () => {
    expect(parseQuery('kind:procedure').empty).toBe(false);
    expect(parseQuery('   ').empty).toBe(true);
    expect(parseQuery('-content').empty).toBe(true);
  });
});

describe('toPayload', () => {
  it('leaves out empty lists and default switches', () => {
    expect(toPayload(req('email'), 50)).toEqual({ clauses: [{ negated: false, anyOf: [{ field: 'any', text: 'email', mode: 'contains' }] }], limit: 50 });
    expect(toPayload(req('kind:table -content -hidden'))).toEqual({ kinds: ['table'], content: false, includeHidden: false });
  });
});

describe('highlightTerms', () => {
  it('lists the positive terms, longest first, without negated ones', () => {
    expect(highlightTerms(req('ab abcd -zz table:x'))).toEqual(['abcd', 'ab', 'x']);
  });
});

describe('the advanced panel round trip', () => {
  const states: AdvancedState[] = [
    DEFAULT_ADVANCED,
    { kinds: ['table', 'column'], schema: 'sales', table: 'orders', family: 'text', match: 'prefix', content: false, hidden: false },
    { kinds: ['content'], schema: 'my schema', table: 'sales.orders', family: 'varchar', match: 'exact', content: true, hidden: true },
  ];

  it.each(states.map((s) => [JSON.stringify(s), s] as const))('panel -> box -> panel keeps %s', (_, state) => {
    for (const rest of ['', 'email OR phone -backup table:ord*', 'foo:bar "a phrase"']) {
      const box = withPanel(rest, state);
      const back = panelOf(box);
      expect(back.state).toEqual(state);
      expect(back.rest).toBe(rest);
    }
  });

  it('box -> panel -> box keeps what the panel does not own, in order', () => {
    const box = 'email kind:table,view -schema:audit schema:sales OR x -content in:orders schema:other type:number';
    const { state, rest } = panelOf(box);
    expect(state).toEqual({ ...DEFAULT_ADVANCED, kinds: ['table', 'view'], schema: 'sales', table: 'orders', family: 'number', content: false });
    expect(rest).toBe('email -schema:audit OR x schema:other');
    expect(withPanel(box, state)).toBe('email -schema:audit OR x schema:other kind:table,view schema:sales in:orders type:number -content');
  });

  it('editing one field changes only its operator', () => {
    const box = 'email kind:column';
    const { state } = panelOf(box);
    expect(withPanel(box, { ...state, match: 'exact' })).toBe('email kind:column match:exact');
    expect(withPanel(box, { ...state, kinds: [] })).toBe('email');
    expect(parseQuery(withPanel(box, { ...state, hidden: false })).request.includeHidden).toBe(false);
  });
});

describe('addOperator and removeToken', () => {
  it('adds a facet operator once, quoting a value with a space', () => {
    expect(addOperator('email', 'kind', 'column')).toBe('email kind:column');
    expect(addOperator('email kind:column', 'kind', 'column')).toBe('email kind:column');
    expect(addOperator('', 'in', 'my table')).toBe('in:"my table"');
    expect(req(addOperator('x', 'schema', 'my schema')).schemas).toEqual(['my schema']);
  });

  it('removes the token a chip stands for', () => {
    expect(removeToken('email "a b" -content', 1)).toBe('email -content');
  });
});

describe('chipLabel', () => {
  it('words each token type', () => {
    expect(tokenize('fk:cust -email OR "a b" x* -content -hidden kind:table').map(chipLabel))
      .toEqual(['foreign key: cust', 'not email', 'OR', '"a b"', 'x*', 'no row data', 'leave out hidden', 'kind: table']);
  });
});
