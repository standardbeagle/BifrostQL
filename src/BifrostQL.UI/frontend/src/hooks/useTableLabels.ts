import { useEffect, useState } from 'react';
import { tableLabels, tableTitle } from '@bifrostql/react';
import type { GraphQLFetcher } from '@standardbeagle/edit-db';

const QUERY = 'query TableLabels { _dbSchema { schema dbName graphQlName metadata { key value } } }';

interface WireTable { schema?: string; dbName: string; graphQlName: string; metadata?: { key: string; value: string }[] | null }

const NONE: ReadonlyMap<string, string> = new Map();

/**
 * Each table's label by GraphQL name, as the editor's sidebar and headings show
 * it (its title, else its humanized name). Empty until the schema answers, and
 * when it cannot be read: the caller falls back to the name it has.
 */
export function useTableLabels(fetcher: GraphQLFetcher | null): ReadonlyMap<string, string> {
  const [read, setRead] = useState<{ fetcher: GraphQLFetcher; labels: ReadonlyMap<string, string> } | null>(null);
  useEffect(() => {
    if (!fetcher) return;
    let current = true;
    const load = async () => {
      const data = await fetcher.query<{ _dbSchema?: WireTable[] }>(QUERY);
      const tables = data?._dbSchema ?? [];
      const labels = tableLabels(tables.map((t) => ({ name: t.dbName, schema: t.schema, title: tableTitle(t) })));
      if (current) setRead({ fetcher, labels: new Map(tables.map((t, i) => [t.graphQlName, labels[i]])) });
    };
    // A schema that cannot be read leaves the humanized name.
    load().catch(() => undefined);
    return () => { current = false; };
  }, [fetcher]);
  // Another profile or connection is another schema.
  return read && read.fetcher === fetcher ? read.labels : NONE;
}
