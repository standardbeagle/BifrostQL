import serverTables from './server-tables.json';

interface ServerTable {
  schema: string;
  dbName: string;
  graphQlName: string;
  primaryKeys: string[];
  columns: Record<string, string>;
}

const TABLES = serverTables as unknown as ServerTable[];

/** Every action the sample's seeded admin is allowed on an operational table. */
const ALL_ACTIONS = ['read', 'create', 'update', 'delete'];

/** The `_grants` of the sample's seeded admin. */
const ADMIN_GRANTS = [
  'admin',
  'dues.manage',
  'events.manage',
  'members.manage',
  'signed-in',
];

/**
 * How the host answers one caller. The default is its answer to the seeded
 * admin; a test narrows it to stand for a caller the server restricts.
 */
export interface ServerAnswer {
  /** `_grants`. */
  grants?: string[];
  /** `allowedActions` of every table. */
  allowedActions?: string[];
  /** Columns answered `readable: false`, as `table.column`. */
  unreadable?: string[];
  /** Columns answered `writable: false`, as `table.column`. Keys always are. */
  unwritable?: string[];
}

function projection(table: ServerTable, answer: ServerAnswer) {
  return {
    schema: table.schema,
    dbName: table.dbName,
    graphQlName: table.graphQlName,
    primaryKeys: table.primaryKeys,
    allowedActions: answer.allowedActions ?? ALL_ACTIONS,
    metadata: [],
    columns: Object.entries(table.columns).map(([name, paramType]) => ({
      dbName: name,
      graphQlName: name,
      paramType,
      readable: !answer.unreadable?.includes(`${table.graphQlName}.${name}`),
      writable:
        !table.primaryKeys.includes(name) &&
        !answer.unwritable?.includes(`${table.graphQlName}.${name}`),
      isReadOnly: false,
      isPrimaryKey: table.primaryKeys.includes(name),
      metadata: [],
    })),
  };
}

function reply(body: unknown): Promise<Response> {
  return Promise.resolve({
    ok: true,
    status: 200,
    statusText: 'OK',
    json: () => Promise.resolve(body),
  } as Response);
}

/**
 * Why the host would refuse a table read or write, or `null`: it has no `id`
 * column to select or filter on, and it takes an `Int` only as a number.
 */
function refusal(query: string, variables: unknown): string | null {
  if (/\bid\b/.test(query)) {
    return "Cannot query field 'id'";
  }
  const root = /\{\s*([A-Za-z_]\w*?)(?:Aggregate)?\b/.exec(query)?.[1];
  const table = TABLES.find((t) => t.graphQlName === root);
  if (!table) {
    return null;
  }
  const columns = table.columns;
  let problem: string | null = null;
  const check = (column: string, value: unknown) => {
    if (column === 'id') {
      problem = `Unknown column 'id' on ${table.graphQlName}`;
    } else if (
      columns[column] === 'Int' &&
      value !== null &&
      typeof value !== 'number'
    ) {
      problem = `Unable to convert '${String(value)}' to 'Int' for ${column}`;
    }
  };
  const walk = (node: unknown) => {
    if (Array.isArray(node)) {
      node.forEach(walk);
    } else if (node && typeof node === 'object') {
      for (const [key, value] of Object.entries(node)) {
        if (key === 'and' || key === 'or') {
          walk(value);
        } else if (value && typeof value === 'object') {
          for (const operand of Object.values(value)) {
            [operand].flat().forEach((item) => check(key, item));
          }
        } else {
          check(key, value);
        }
      }
    }
  };
  const { filter, detail } = (variables ?? {}) as Record<string, unknown>;
  walk(filter);
  if (detail && typeof detail === 'object') {
    for (const [column, value] of Object.entries(detail)) {
      check(column, value);
    }
    if (query.includes('insert:') && !('tenant_id' in detail)) {
      problem = "No value provided for non-null 'tenant_id'";
    }
  }
  return problem;
}

/**
 * The host's answer to a schema or policy read, its refusal of a table request
 * it cannot execute, or `null` for a request the test answers itself.
 * HostedSpaLocalAuthTests holds `server-tables.json` to the real host.
 */
export function answerSchemaQuery(
  init?: RequestInit,
  answer: ServerAnswer = {},
): Promise<Response> | null {
  if (typeof init?.body !== 'string' || !init.body.includes('"query"')) {
    return null;
  }
  const { query, variables } = JSON.parse(init.body) as {
    query: string;
    variables?: { table?: string };
  };
  const grants = answer.grants ?? ADMIN_GRANTS;

  if (query.startsWith('query DbSchema ')) {
    return reply({
      data: {
        _maxQueryRows: 100,
        _dbSchema: TABLES.map((table) => projection(table, answer)),
      },
    });
  }
  if (query.startsWith('query Policy')) {
    return reply({
      data: {
        _grants: grants,
        _dbSchema: TABLES.filter((t) => t.graphQlName === variables?.table).map(
          (table) => projection(table, answer),
        ),
      },
    });
  }
  const problem = refusal(query, variables);
  return problem ? reply({ errors: [{ message: problem }] }) : null;
}

const FINANCE_COLUMNS = [
  'membership_plans.price_cents',
  'dues_invoices.amount_cents',
  'dues_payments.amount_cents',
];

/** A caller the server gives every action but no admin grant. */
export const NOT_ADMIN: ServerAnswer = { grants: ['signed-in'] };

/** A caller the server also keeps away from the money columns. */
export const NO_FINANCE: ServerAnswer = {
  ...NOT_ADMIN,
  unreadable: FINANCE_COLUMNS,
  unwritable: FINANCE_COLUMNS,
};

/** A caller the server only lets read, and not the money columns. */
export const READ_ONLY: ServerAnswer = {
  ...NO_FINANCE,
  allowedActions: ['read'],
};
