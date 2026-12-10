import { describe, expect, it } from 'vitest';
import { conversationsQuery, messagesQuery } from './graphql';

describe('query builders', () => {
  it('lists conversations newest first', () => {
    expect(conversationsQuery()).toBe(
      '{ conversations(sort: [id_desc]) { data { id title } } }',
    );
  });

  it('fetches messages chronologically with created_at ties broken by id', () => {
    expect(messagesQuery(42)).toBe(
      '{ messages(filter: { conversation_id: { _eq: 42 } }, ' +
        'sort: [created_at_asc, id_asc]) { data { id role content created_at } } }',
    );
  });

  it('rejects non-integer conversation ids', () => {
    expect(() => messagesQuery(1.5)).toThrow(/integer/);
    expect(() => messagesQuery(Number.NaN)).toThrow(/integer/);
  });
});
