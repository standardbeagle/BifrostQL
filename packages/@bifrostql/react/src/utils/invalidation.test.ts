import { describe, it, expect } from 'vitest';
import { QueryClient } from '@tanstack/react-query';
import {
  bifrostQueryKey,
  invalidateBifrostQueries,
  readsOnlySchema,
} from './invalidation';
import { DB_SCHEMA_QUERY, TABLE_SCHEMA_QUERY } from './table-schema';

const SCOPE = 'http://h/graphql';

describe('invalidateBifrostQueries with a table name', () => {
  function seeded(entries: Array<[string, string]>) {
    const queryClient = new QueryClient();
    for (const [scope, text] of entries) {
      queryClient.setQueryData(bifrostQueryKey(scope, text), {});
    }
    const invalidated = (scope: string, text: string) =>
      queryClient.getQueryState(bifrostQueryKey(scope, text))?.isInvalidated;
    return { queryClient, invalidated };
  }

  it('reaches a query that shows the table only through a relationship field', () => {
    const customers =
      '{ customers { total data { id billing_address { street } } } }';
    const { queryClient, invalidated } = seeded([[SCOPE, customers]]);

    invalidateBifrostQueries(queryClient, SCOPE, ['addresses']);

    expect(invalidated(SCOPE, customers)).toBe(true);
  });

  it('leaves schema-only queries and other scopes alone', () => {
    const schema =
      'query Policy($t: String!) { _grants { table } _dbSchema(graphQlName: $t) { graphQlName } }';
    const rows = '{ addresses { total data { id } } }';
    const { queryClient, invalidated } = seeded([
      [SCOPE, schema],
      [SCOPE, rows],
      ['http://other/graphql', rows],
    ]);

    invalidateBifrostQueries(queryClient, SCOPE, ['addresses']);

    expect(invalidated(SCOPE, rows)).toBe(true);
    expect(invalidated(SCOPE, schema)).toBe(false);
    expect(invalidated('http://other/graphql', rows)).toBe(false);
  });
});

describe('readsOnlySchema', () => {
  it.each([
    ['_dbSchema', '{ _dbSchema { graphQlName } }'],
    [
      'a named operation with variables and two schema fields',
      'query P($t: String! = "x{") { _grants { table } _dbSchema(graphQlName: $t) { singleJoins { fieldName } } }',
    ],
    ['an aliased schema field', '{ schema: _dbSchema { graphQlName } }'],
    ['_maxQueryRows', '{ _maxQueryRows }'],
    ['the grants read', 'query Policy { _grants }'],
    ['the full model read (useDbSchema)', DB_SCHEMA_QUERY],
    ['the per-table policy read', TABLE_SCHEMA_QUERY],
    ['introspection', '{ __schema { types { name } } }'],
    [
      'a directive on a schema field',
      'query($s: Boolean!) { _dbSchema @include(if: $s) { graphQlName } }',
    ],
  ])('true for %s', (_label, text) => {
    expect(readsOnlySchema(text)).toBe(true);
  });

  it.each([
    ['a table', '{ users { total data { id } } }'],
    [
      'a table next to a schema field',
      '{ _dbSchema { graphQlName } users { total } }',
    ],
    [
      'an alias naming a schema field over a table',
      '{ _dbSchema: users { total } }',
    ],
    [
      'a fragment spread at the root',
      '{ ...Rows } fragment Rows on Query { users { total } }',
    ],
    [
      'a table whose argument mentions _dbSchema',
      '{ users(filter: { name: { _eq: "_dbSchema" } }) { total } }',
    ],
    ['a comment naming a schema field', '{ # _dbSchema\n users { total } }'],
    ['empty text', ''],
  ])('false for %s', (_label, text) => {
    expect(readsOnlySchema(text)).toBe(false);
  });
});
