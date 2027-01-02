import { createContext, useContext, useMemo, ReactNode } from "react";
import { useDbSchema, columnLabel, tableLabels, tableTitle, type TextLengthUnit } from "@bifrostql/react";
import { SchemaContextValue, Table, Column, TableMetadata, ManyToManyJoin } from '../types/schema';
import { useEditorConfig } from "./useEditorConfig";
import { tokenDbName } from "../lib/concurrency-token";

interface MetadataItem {
    key: string;
    value: string;
}

interface DbColumnItem {
    graphQlName: string;
    dbName: string;
    paramType: string;
    dbType: string;
    isPrimaryKey: boolean;
    isIdentity: boolean;
    isNullable: boolean;
    required?: boolean;
    isReadOnly: boolean;
    metadata: MetadataItem[];
    isLargeValue?: boolean;
    // _dbSchema sends an unset length, bound or step as null (R2-16).
    maxLength?: number | null;
    minLength?: number | null;
    lengthUnit?: TextLengthUnit | null;
    min?: number | string | null;
    max?: number | string | null;
    step?: number | null;
    precision?: number | null;
    scale?: number | null;
    pattern?: string;
    patternMessage?: string;
    inputType?: string;
    defaultValue?: string | null;
    enumValues?: string[] | null;
    enumLabels?: string[] | null;
}

interface DbSchemaItem {
    // Carried onto Table by the `...s` spread below.
    schema: string;
    graphQlName: string;
    dbName: string;
    labelColumn: string;
    primaryKeys: string[];
    isEditable: boolean;
    // Carried onto Table by the `...s` spread below; read through tableWriteAccess.
    allowedActions?: string[];
    metadata: MetadataItem[];
    columns: DbColumnItem[];
    multiJoins: { name: string; fieldName?: string; sourceColumnNames: string[]; destinationTable: string; destinationColumnNames: string[] }[];
    singleJoins: { name: string; fieldName?: string; sourceColumnNames: string[]; destinationTable: string; destinationColumnNames: string[] }[];
    manyToManyJoins?: ManyToManyJoin[];
    // Carried onto Table by the `...s` spread below.
    indexes?: { name: string; isUnique: boolean; isClustered: boolean; isPrimaryKey: boolean; columns: string[] }[];
}

const SchemaContext = createContext<SchemaContextValue>({loading: true, error: null, data: [], findTable: () => undefined});

/**
 * Provider component for database schema context.
 * Fetches schema via GraphQL and makes it available to child components.
 * 
 * @example
 * ```tsx
 * <SchemaProvider>
 *   <YourApp />
 * </SchemaProvider>
 * ```
 */
export const SchemaProvider = ({ children }: { children: ReactNode }) => {
    const value = useSchemaLoader();
    return (<SchemaContext.Provider value={value}>
        {children}
    </SchemaContext.Provider>);
};

/**
 * Hook to access the database schema context.
 * 
 * Returns schema loading state, error information, table definitions,
 * and a utility function to find tables by name.
 * 
 * @example
 * ```tsx
 * const { loading, error, data, findTable } = useSchema();
 * const userTable = findTable('users');
 * ```
 * 
 * @returns Schema context value with tables and metadata
 */
export function useSchema() {
    return useContext(SchemaContext);
}

/**
 * Keep only the tables a host allow-listed, matching on either name and ignoring
 * case so a host can list them the way they read in its own docs. An empty or
 * absent list means no restriction.
 */
export function filterAllowedTables<T extends Pick<Table, 'graphQlName' | 'dbName'>>(tables: T[], allowed?: string[]): T[] {
    if (!allowed || allowed.length === 0) return tables;
    const wanted = new Set(allowed.map((name) => name.toLowerCase()));
    return tables.filter((t) => wanted.has(t.graphQlName.toLowerCase()) || wanted.has(t.dbName.toLowerCase()));
}

/**
 * The child side of each shown table's relationships, cut to the shown tables: no child column,
 * link or read for a table the host did not list. A foreign key on a shown table keeps its link
 * to the parent (`singleJoins`), which labels its value. `dependentJoins` keeps every incoming
 * link, so a delete confirmation still says what the database will delete or refuse.
 * A display filter only; what a caller may read is the server's decision.
 */
export function hideUnlistedChildren(tables: Table[]): Table[] {
    const shown = new Set(tables.map((t) => t.graphQlName));
    return tables.map((t) => ({
        ...t,
        dependentJoins: t.multiJoins,
        multiJoins: t.multiJoins.filter((j) => shown.has(j.destinationTable)),
        manyToManyJoins: t.manyToManyJoins?.filter((m) => shown.has(m.junctionTable) && shown.has(m.targetTable)),
    }));
}

/**
 * The schema model is `@bifrostql/react`'s `useDbSchema()`: one `_dbSchema` +
 * `_maxQueryRows` read, cached with no expiry and shared with react's
 * `usePolicy(table)` and write validation. This maps it onto the editor's
 * `Table`/`Column` shape (names, humanized labels, parsed metadata and input
 * types) and applies the host's table allow-list.
 */
function useSchemaLoader(): SchemaContextValue {
    const { tables: dbTables, maxQueryRows, isLoading, error, refresh } = useDbSchema();
    const { tables: allowedTables } = useEditorConfig();

    return useMemo((): SchemaContextValue => {
        if (isLoading) return { loading: true, error: null, data: [], findTable: () => undefined };
        if (error) return { loading: false, error: { message: error.message }, data: [], findTable: () => undefined, retry: refresh };

        // The wire shape is the one the editor always read; react's type is
        // stricter about nulls than the editor's optional fields.
        const wireTables = filterAllowedTables(dbTables as unknown as DbSchemaItem[], allowedTables);
        // One name in two schemas (dbo.Customer, sales.Customer) read as two
        // identical "Customer" rows in the sidebar: a shared label carries its
        // schema ("Customer (sales)"), through react's one table-label rule.
        const labels = tableLabels(wireTables.map((s) => ({ name: s.dbName, schema: s.schema, title: tableTitle(s) })));
        const mapped = wireTables.map((s: DbSchemaItem, index): Table => {
            const token = tokenDbName(s.metadata)?.toLowerCase();
            return {
                ...s,
                name: s.graphQlName,
                label: labels[index],
                metadata: parseMetadata(s.metadata),
                columns: s.columns.map((c: DbColumnItem): Column => ({
                    ...c,
                    name: c.graphQlName,
                    // The column's `label` metadata when it has one (`_dbSchema` publishes it
                    // to every caller), else its humanized name.
                    label: columnLabel(c),
                    ...(token !== undefined && c.dbName.toLowerCase() === token ? { isConcurrencyToken: true } : {}),
                    metadata: parseMetadata(c.metadata),
                    inputType: parseInputType(c.inputType),
                }))
            };
        });
        const tables = allowedTables?.length ? hideUnlistedChildren(mapped) : mapped;

        const findTable = (tableName: string): Table | undefined =>
            tables.find((t: Table) => t.graphQlName === tableName);

        return { loading: false, error: null, data: tables, findTable, maxQueryRows };
    }, [isLoading, error, dbTables, maxQueryRows, allowedTables, refresh]);
}

function parseMetadata(metadata: MetadataItem[]): Record<string, string | TableMetadata['type']> {
    return metadata.reduce((acc: Record<string, string | TableMetadata['type']>, m: MetadataItem) => ({ ...acc, [m.key]: getMetaValue(m) }), {});
}

function getMetaValue({key, value}: {key: string, value: string}) {
    if (key === 'type') return parseTableType(value);
    return value;
}

function parseTableType(lookup: string): TableMetadata['type'] {
    const lookupMatch = lookup.match(/lookup\s*\(\s*(?<id>\w+)\s*,\s*(?<label>\w+)\s*\)/m);
    if (lookupMatch?.groups?.id && lookupMatch?.groups?.label) {
        return {
            type: 'lookup',
            id: lookupMatch.groups.id,
            label: lookupMatch.groups.label
        };
    }
    return undefined;
}

const validInputTypes = ['text', 'email', 'url', 'tel', 'date', 'datetime-local', 'number', 'password', 'search'] as const;

type ValidInputType = typeof validInputTypes[number];

function parseInputType(inputType: string | undefined): ValidInputType | undefined {
    if (!inputType) return undefined;
    if (validInputTypes.includes(inputType as ValidInputType)) {
        return inputType as ValidInputType;
    }
    return undefined;
}
