import serverTables from './server-tables.json';

/**
 * Tables the overlay declares and the sample database does not create, named as
 * the server would name them.
 */
const OVERLAY_ONLY_TABLES = [
  'households',
  'household_members',
  'event_rsvps',
].map((name) => ({ schema: 'main', dbName: name, graphQlName: name }));

/**
 * The host's answer to the `_dbSchema` table list, or `null` for any other
 * request. HostedSpaLocalAuthTests holds `server-tables.json` to the real host.
 */
export function answerSchemaQuery(
  init?: RequestInit,
): Promise<Response> | null {
  if (typeof init?.body !== 'string' || !init.body.includes('query EntityTables ')) {
    return null;
  }
  return Promise.resolve({
    ok: true,
    status: 200,
    statusText: 'OK',
    json: () =>
      Promise.resolve({
        data: { _dbSchema: [...serverTables, ...OVERLAY_ONLY_TABLES] },
      }),
  } as Response);
}
