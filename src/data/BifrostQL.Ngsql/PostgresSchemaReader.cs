using System.Data;
using System.Data.Common;
using BifrostQL.Core.Model;

namespace BifrostQL.Ngsql;

/// <summary>
/// PostgreSQL implementation of schema reader. Tables and columns come from information_schema,
/// and materialized views (which information_schema does not list) from pg_class/pg_attribute;
/// primary keys, foreign keys, and unique and check constraints come from pg_constraint, and
/// unique indexes from pg_index, because information_schema.constraint_column_usage hides every
/// row from a login that does not own the table, which leaves an application login with a model
/// that has no keys. Both apply information_schema.columns' privilege rule themselves.
/// Excludes pg_catalog, information_schema, and ag_catalog (Apache AGE extension) system schemas.
/// Identity columns are detected by checking if column_default starts with 'nextval('.
/// </summary>
public sealed class PostgresSchemaReader : ISchemaReader, ITableGrantReader
{
    // pg_constraint is readable by every login, so the reader applies information_schema.columns'
    // own visibility rule. A constraint counts only when the login can see all of its columns:
    // part of a composite key would widen a WHERE from one row to every row sharing that part,
    // and a foreign key to a hidden table would link to a table outside the model.
    private const string ConstraintIsVisible = @"
  AND NOT EXISTS (
      SELECT 1 FROM unnest(c.conkey) AS own(attnum)
      WHERE NOT (pg_has_role(constrained.relowner, 'USAGE')
          OR has_column_privilege(c.conrelid, own.attnum, 'SELECT, INSERT, UPDATE, REFERENCES')))
  AND (c.contype <> 'f' OR NOT EXISTS (
      SELECT 1 FROM unnest(c.confkey) AS referenced(attnum)
      WHERE NOT (pg_has_role(parent.relowner, 'USAGE')
          OR has_column_privilege(c.confrelid, referenced.attnum, 'SELECT, INSERT, UPDATE, REFERENCES'))))";

    private const string SchemaSql = @"
-- Constraints, keyed the way information_schema.constraint_column_usage keys them: a foreign
-- key lists the columns it references, every other kind its own, and a not-null constraint
-- (catalogued since PostgreSQL 18) reads as a check. A table's primary key comes first, each
-- constraint's columns in conkey order.
(SELECT
    current_database() AS table_catalog,
    tn.nspname AS table_schema,
    t.relname AS table_name,
    a.attname AS column_name,
    current_database() AS constraint_catalog,
    cn.nspname AS constraint_schema,
    c.conname AS constraint_name,
    CASE c.contype
        WHEN 'p' THEN 'PRIMARY KEY'
        WHEN 'u' THEN 'UNIQUE'
        WHEN 'f' THEN 'FOREIGN KEY'
        ELSE 'CHECK'
    END AS constraint_type
FROM pg_constraint c
JOIN pg_namespace cn ON cn.oid = c.connamespace
JOIN pg_class constrained ON constrained.oid = c.conrelid
LEFT JOIN pg_class parent ON parent.oid = c.confrelid
JOIN pg_class t ON t.oid = CASE c.contype WHEN 'f' THEN c.confrelid ELSE c.conrelid END
JOIN pg_namespace tn ON tn.oid = t.relnamespace
JOIN LATERAL unnest(CASE c.contype WHEN 'f' THEN c.confkey ELSE c.conkey END)
    WITH ORDINALITY AS k(attnum, ord) ON true
JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum AND NOT a.attisdropped
WHERE c.contype IN ('p', 'u', 'f', 'c', 'n')
  AND t.relkind IN ('r', 'p')
  AND NOT pg_is_other_temp_schema(tn.oid)
  AND tn.nspname NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')" + ConstraintIsVisible + @"
ORDER BY tn.nspname, t.relname, c.contype = 'p' DESC, c.conname, k.ord)
UNION ALL
-- Unique indexes, read from pg_index under the same column-privilege rule as the constraints
-- above (pg_index, like pg_constraint, is readable by every login): an index counts only when
-- the login can see every key column, each index's key columns in key order. INCLUDE columns
-- are not part of the key and are left out.
(SELECT
    current_database() AS table_catalog,
    tn.nspname AS table_schema,
    t.relname AS table_name,
    a.attname AS column_name,
    current_database() AS constraint_catalog,
    tn.nspname AS constraint_schema,
    ci.relname AS constraint_name,
    'UNIQUE' AS constraint_type
FROM pg_index ix
JOIN pg_class ci ON ci.oid = ix.indexrelid
JOIN pg_class t ON t.oid = ix.indrelid
JOIN pg_namespace tn ON tn.oid = t.relnamespace
JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord) ON k.ord <= ix.indnkeyatts
JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum AND NOT a.attisdropped
WHERE ix.indisunique
  AND NOT ix.indisprimary
  AND t.relkind IN ('r', 'p')
  AND NOT pg_is_other_temp_schema(tn.oid)
  AND tn.nspname NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')
  AND NOT EXISTS (
      SELECT 1 FROM unnest(ix.indkey) WITH ORDINALITY AS own(attnum, ord)
      WHERE own.ord <= ix.indnkeyatts AND own.attnum <> 0
        AND NOT (pg_has_role(t.relowner, 'USAGE')
            OR has_column_privilege(t.oid, own.attnum, 'SELECT, INSERT, UPDATE, REFERENCES')))
ORDER BY tn.nspname, t.relname, ci.relname, k.ord);

-- Columns
SELECT
    c.table_catalog,
    c.table_schema,
    c.table_name,
    c.column_name,
    c.ordinal_position,
    c.column_default,
    c.is_nullable,
    c.data_type,
    c.udt_schema,
    c.udt_name,
    c.character_maximum_length,
    c.character_octet_length,
    c.numeric_precision,
    c.numeric_precision_radix,
    c.numeric_scale,
    c.datetime_precision,
    c.character_set_catalog,
    c.character_set_schema,
    c.character_set_name,
    c.collation_catalog,
    c.collation_schema,
    c.collation_name,
    c.domain_catalog,
    c.domain_schema,
    c.domain_name,
    CASE
        WHEN c.column_default LIKE 'nextval(%' THEN 1
        WHEN c.identity_generation IS NOT NULL THEN 1
        ELSE 0
    END AS is_identity,
    CASE WHEN c.is_generated = 'ALWAYS' THEN 1 ELSE 0 END AS is_computed,
    -- An identity column reports a NULL column_default but the server still fills it.
    CASE
        WHEN c.column_default IS NOT NULL THEN 1
        WHEN c.identity_generation IS NOT NULL THEN 1
        ELSE 0
    END AS has_default,
    -- An enum column's labels in their declared order (ColumnDto.NativeEnumValues), so forms
    -- offer a select; information_schema reports the column only as USER-DEFINED.
    CASE WHEN c.data_type = 'USER-DEFINED' THEN (
        SELECT array_agg(e.enumlabel::text ORDER BY e.enumsortorder)
        FROM pg_type et
        JOIN pg_namespace etn ON etn.oid = et.typnamespace
        JOIN pg_enum e ON e.enumtypid = et.oid
        WHERE etn.nspname = c.udt_schema AND et.typname = c.udt_name)
    END AS enum_values
FROM information_schema.columns c
WHERE c.table_schema NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')
ORDER BY c.table_catalog, c.table_schema, c.table_name, c.ordinal_position;

-- Materialized view columns. information_schema lists no materialized view (the SQL standard
-- has none), so they are read from pg_attribute the way information_schema.columns reads a
-- table's: the same type spelling, the same length and precision functions, the same
-- column-privilege rule.
SELECT
    current_database()::text AS table_catalog,
    n.nspname::text AS table_schema,
    cl.relname::text AS table_name,
    a.attname::text AS column_name,
    a.attnum::int AS ordinal_position,
    NULL::text AS column_default,
    CASE WHEN a.attnotnull THEN 'NO' ELSE 'YES' END AS is_nullable,
    CASE
        WHEN t.typtype = 'd' THEN CASE
            WHEN bt.typelem <> 0 AND bt.typlen = -1 THEN 'ARRAY'
            WHEN nbt.nspname = 'pg_catalog' THEN format_type(t.typbasetype, NULL)
            ELSE 'USER-DEFINED' END
        WHEN t.typelem <> 0 AND t.typlen = -1 THEN 'ARRAY'
        WHEN nt.nspname = 'pg_catalog' THEN format_type(a.atttypid, NULL)
        ELSE 'USER-DEFINED'
    END AS data_type,
    coalesce(nbt.nspname, nt.nspname)::text AS udt_schema,
    coalesce(bt.typname, t.typname)::text AS udt_name,
    information_schema._pg_char_max_length(information_schema._pg_truetypid(a.*, t.*), information_schema._pg_truetypmod(a.*, t.*)) AS character_maximum_length,
    information_schema._pg_char_octet_length(information_schema._pg_truetypid(a.*, t.*), information_schema._pg_truetypmod(a.*, t.*)) AS character_octet_length,
    information_schema._pg_numeric_precision(information_schema._pg_truetypid(a.*, t.*), information_schema._pg_truetypmod(a.*, t.*)) AS numeric_precision,
    information_schema._pg_numeric_precision_radix(information_schema._pg_truetypid(a.*, t.*), information_schema._pg_truetypmod(a.*, t.*)) AS numeric_precision_radix,
    information_schema._pg_numeric_scale(information_schema._pg_truetypid(a.*, t.*), information_schema._pg_truetypmod(a.*, t.*)) AS numeric_scale,
    information_schema._pg_datetime_precision(information_schema._pg_truetypid(a.*, t.*), information_schema._pg_truetypmod(a.*, t.*)) AS datetime_precision,
    NULL::text AS collation_name,
    0 AS is_identity,
    0 AS is_computed,
    0 AS has_default,
    (SELECT array_agg(e.enumlabel::text ORDER BY e.enumsortorder)
     FROM pg_enum e WHERE e.enumtypid = coalesce(bt.oid, t.oid)) AS enum_values
FROM pg_attribute a
JOIN pg_class cl ON cl.oid = a.attrelid
JOIN pg_namespace n ON n.oid = cl.relnamespace
JOIN pg_type t ON t.oid = a.atttypid
JOIN pg_namespace nt ON nt.oid = t.typnamespace
LEFT JOIN pg_type bt ON t.typtype = 'd' AND bt.oid = t.typbasetype
LEFT JOIN pg_namespace nbt ON nbt.oid = bt.typnamespace
WHERE cl.relkind = 'm'
  AND a.attnum > 0
  AND NOT a.attisdropped
  AND NOT pg_is_other_temp_schema(n.oid)
  AND n.nspname NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')
  AND (pg_has_role(cl.relowner, 'USAGE') OR has_column_privilege(cl.oid, a.attnum, 'SELECT, INSERT, UPDATE, REFERENCES'))
ORDER BY n.nspname, cl.relname, a.attnum;

-- Tables, with the materialized views information_schema.tables leaves out (under the same
-- privilege rule it applies to a table). Whether a table shares its rows with a partition or an
-- inheritance relative, and which of its columns a foreign key follows on update, are read here
-- and not with the foreign keys below, which leave out some keys.
SELECT it.table_catalog::text AS table_catalog, it.table_schema::text AS table_schema, it.table_name::text AS table_name, it.table_type::text AS table_type,
    (EXISTS (SELECT 1 FROM pg_inherits i WHERE i.inhrelid = rel.oid)
        OR EXISTS (SELECT 1 FROM pg_inherits i WHERE i.inhparent = rel.oid)) AS shares_rows,
    followed.columns AS followed_on_update
FROM information_schema.tables it
LEFT JOIN pg_namespace ns ON ns.nspname = it.table_schema
LEFT JOIN pg_class rel ON rel.relnamespace = ns.oid AND rel.relname = it.table_name
LEFT JOIN (
    SELECT c.confrelid, array_agg(DISTINCT a.attname::text) AS columns
    FROM pg_constraint c
    JOIN pg_attribute a ON a.attrelid = c.confrelid AND a.attnum = ANY (c.confkey)
    WHERE c.contype = 'f' AND c.confupdtype IN ('c', 'n', 'd')
    GROUP BY c.confrelid) followed ON followed.confrelid = rel.oid
WHERE it.table_schema NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')
UNION ALL
SELECT current_database()::text, n.nspname::text, cl.relname::text, 'MATERIALIZED VIEW', false, NULL::text[]
FROM pg_class cl
JOIN pg_namespace n ON n.oid = cl.relnamespace
WHERE cl.relkind = 'm'
  AND NOT pg_is_other_temp_schema(n.oid)
  AND n.nspname NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')
  AND (pg_has_role(cl.relowner, 'USAGE')
       OR has_table_privilege(cl.oid, 'SELECT, INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER')
       OR has_any_column_privilege(cl.oid, 'SELECT, INSERT, UPDATE, REFERENCES'))
ORDER BY 1, 2, 3;

-- Foreign keys (child -> parent column pairs, ordered for composite keys). One whose target is a
-- plain unique index, not a declared key, makes no link and is read only where deletes cascade.
SELECT
    c.conname          AS constraint_name,
    cns.nspname        AS child_schema,
    constrained.relname AS child_table,
    ca.attname         AS child_column,
    pns.nspname        AS parent_schema,
    parent.relname     AS parent_table,
    pa.attname         AS parent_column,
    k.ord              AS ordinal_position,
    c.confdeltype::text AS delete_rule,
    target.declared     AS target_is_key
FROM pg_constraint c
CROSS JOIN LATERAL (SELECT EXISTS (
    SELECT 1 FROM pg_constraint t
    WHERE t.conrelid = c.confrelid AND t.conindid = c.conindid AND t.contype IN ('p', 'u')) AS declared) target
JOIN pg_class constrained ON constrained.oid = c.conrelid
JOIN pg_namespace cns ON cns.oid = constrained.relnamespace
JOIN pg_class parent ON parent.oid = c.confrelid
JOIN pg_namespace pns ON pns.oid = parent.relnamespace
JOIN LATERAL unnest(c.conkey, c.confkey) WITH ORDINALITY AS k(child_attnum, parent_attnum, ord) ON true
JOIN pg_attribute ca ON ca.attrelid = c.conrelid AND ca.attnum = k.child_attnum
JOIN pg_attribute pa ON pa.attrelid = c.confrelid AND pa.attnum = k.parent_attnum
WHERE c.contype = 'f'
  AND constrained.relkind IN ('r', 'p')
  AND NOT pg_is_other_temp_schema(cns.oid)
  AND cns.nspname NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')
  AND (target.declared OR c.confdeltype = 'c')" + ConstraintIsVisible + @"
ORDER BY cns.nspname, constrained.relname, c.conname, k.ord;

-- Indexes (key columns in key order). Expression keys (attnum 0) and partial
-- indexes are excluded — neither can serve an arbitrary client ORDER BY.
-- indisclustered reflects the last CLUSTER command; invalid indexes (failed
-- CREATE INDEX CONCURRENTLY) cannot serve queries and are excluded.
SELECT
    ns.nspname          AS table_schema,
    t.relname           AS table_name,
    ci.relname          AS index_name,
    ix.indisunique      AS is_unique,
    ix.indisclustered   AS is_clustered,
    ix.indisprimary     AS is_primary_key,
    a.attname           AS column_name,
    k.ord               AS key_ordinal,
    -- Read by name: the column is there from PostgreSQL 15 on.
    COALESCE((to_jsonb(ix) ->> 'indnullsnotdistinct')::boolean, false) AS null_collides
FROM pg_index ix
JOIN pg_class ci ON ci.oid = ix.indexrelid
JOIN pg_class t  ON t.oid = ix.indrelid
JOIN pg_namespace ns ON ns.oid = t.relnamespace
JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord)
    ON k.ord <= ix.indnkeyatts
JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
WHERE ns.nspname NOT IN ('pg_catalog', 'information_schema', 'ag_catalog')
  AND ix.indisvalid
  AND ix.indpred IS NULL
  AND NOT EXISTS (
      SELECT 1 FROM unnest(ix.indkey) WITH ORDINALITY AS ek(attnum, ord)
      WHERE ek.ord <= ix.indnkeyatts AND ek.attnum = 0)
ORDER BY ns.nspname, t.relname, ci.relname, k.ord;
";

    /// <summary>
    /// The connected login's INSERT, UPDATE and DELETE privilege on every relation the schema
    /// read lists. INSERT and UPDATE use has_any_column_privilege, which is true for a table-wide
    /// grant and for a grant on any one column: a login granted UPDATE (v) can still edit v.
    /// Ownership, role membership and superuser are folded in by the functions themselves.
    /// </summary>
    internal const string TableGrantsSql = @"
SELECT n.nspname AS table_schema, c.relname AS table_name,
       c.relkind <> 'm' AND has_any_column_privilege(c.oid, 'INSERT')
           AND (c.relkind <> 'v' OR pg_relation_is_updatable(c.oid, true) & 8 <> 0) AS can_insert,
       c.relkind <> 'm' AND has_any_column_privilege(c.oid, 'UPDATE')
           AND (c.relkind <> 'v' OR pg_relation_is_updatable(c.oid, true) & 4 <> 0) AS can_update,
       c.relkind <> 'm' AND has_table_privilege(c.oid, 'DELETE')
           AND (c.relkind <> 'v' OR pg_relation_is_updatable(c.oid, true) & 16 <> 0) AS can_delete
FROM pg_class c
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f')
  AND n.nspname NOT IN ('pg_catalog', 'information_schema', 'ag_catalog');";

    /// <inheritdoc />
    public async Task<IReadOnlyList<DbTableGrant>> ReadTableGrantsAsync(DbConnection connection, IReadOnlyList<IDbTable> tables)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = TableGrantsSql;
        await using var reader = await cmd.ExecuteReaderAsync();
        var grants = new List<DbTableGrant>();
        while (await reader.ReadAsync())
        {
            var held = TableWriteGrants.None;
            if ((bool)reader["can_insert"]) held |= TableWriteGrants.Insert;
            if ((bool)reader["can_update"]) held |= TableWriteGrants.Update;
            if ((bool)reader["can_delete"]) held |= TableWriteGrants.Delete;
            grants.Add(new DbTableGrant((string)reader["table_schema"], (string)reader["table_name"], held));
        }
        return grants;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The catalog queries run in one read-only REPEATABLE READ transaction, so they all see one
    /// snapshot. Under the default READ COMMITTED each statement takes its own snapshot, and a
    /// table another session created or dropped between the columns query and the tables query
    /// (a migration running while the host starts) left a table with no column entry and failed
    /// the read with <see cref="KeyNotFoundException"/>.
    /// </remarks>
    public async Task<SchemaData> ReadSchemaAsync(DbConnection connection)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await using (var readOnly = connection.CreateCommand())
        {
            readOnly.Transaction = transaction;
            readOnly.CommandText = "SET TRANSACTION READ ONLY";
            await readOnly.ExecuteNonQueryAsync();
        }

        var data = await ReadSnapshotAsync(connection, transaction);
        await transaction.CommitAsync();
        return data;
    }

    private static async Task<SchemaData> ReadSnapshotAsync(DbConnection connection, DbTransaction transaction)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = SchemaSql;

        await using var reader = await cmd.ExecuteReaderAsync();

        var columnConstraints = (await ReadDtosAsync(reader, ColumnConstraintDto.FromReader))
            .GroupBy(k => new ColumnRef(k.TableCatalog, k.TableSchema, k.TableName, k.ColumnName))
            .ToDictionary(g => g.Key, g => g.ToList());

        await reader.NextResultAsync();

        var tableColumns = await ReadDtosAsync(reader, r => ColumnDto.FromReader(r, columnConstraints));

        await reader.NextResultAsync();

        var rawColumns = tableColumns
            .Concat(await ReadDtosAsync(reader, r => ColumnDto.FromReader(r, columnConstraints)))
            .ToArray();
        var columns = rawColumns
            .GroupBy(c => new TableRef(c.TableCatalog, c.TableSchema, c.TableName))
            .ToDictionary(g => g.Key, g => ColumnDto.DeduplicateGraphQlNames(g).ToArray());

        await reader.NextResultAsync();

        var tables = await ReadDtosAsync(reader, r =>
        {
            var table = DbTable.FromReader(
                r,
                columns[new TableRef((string)reader["table_catalog"], (string)reader["table_schema"], (string)reader["table_name"])]);
            table.SharesRowsWithRelatives = (bool)r["shares_rows"];
            table.FollowedOnUpdate = r["followed_on_update"] as string[] ?? Array.Empty<string>();
            return table;
        });

        await reader.NextResultAsync();

        var foreignKeys = await ReadForeignKeysAsync(reader);

        await reader.NextResultAsync();

        var indexes = await ReadIndexesAsync(reader);

        return new SchemaData(columnConstraints, rawColumns, tables.Cast<IDbTable>().ToList(), foreignKeys, indexes);
    }

    private static async Task<IReadOnlyList<DbIndex>> ReadIndexesAsync(DbDataReader reader)
    {
        var rows = new List<(string Schema, string Table, string Name, bool IsUnique, bool IsClustered, bool IsPrimaryKey, string Column, bool NullCollides)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                (string)reader["table_schema"],
                (string)reader["table_name"],
                (string)reader["index_name"],
                (bool)reader["is_unique"],
                (bool)reader["is_clustered"],
                (bool)reader["is_primary_key"],
                (string)reader["column_name"],
                (bool)reader["null_collides"]));
        }
        return rows
            .GroupBy(r => (r.Schema, r.Table, r.Name))
            .Select(g => new DbIndex
            {
                Name = g.Key.Name,
                TableSchema = g.Key.Schema,
                TableName = g.Key.Table,
                IsUnique = g.First().IsUnique,
                IsClustered = g.First().IsClustered,
                IsPrimaryKey = g.First().IsPrimaryKey,
                ColumnNames = g.Select(r => r.Column).ToArray(),
                NullCollidesIn = g.Where(r => r.NullCollides).Select(r => r.Column).ToArray(),
            })
            .ToList();
    }

    private static async Task<IReadOnlyList<DbForeignKey>> ReadForeignKeysAsync(DbDataReader reader)
    {
        var rows = new List<(string ConstraintName, string ChildSchema, string ChildTable, string ChildCol,
            string ParentSchema, string ParentTable, string ParentCol, string? DeleteRule, bool TargetIsKey)>();
        while (await reader.ReadAsync())
        {
            rows.Add((
                (string)reader["constraint_name"],
                (string)reader["child_schema"],
                (string)reader["child_table"],
                (string)reader["child_column"],
                (string)reader["parent_schema"],
                (string)reader["parent_table"],
                (string)reader["parent_column"],
                reader["delete_rule"] as string,
                (bool)reader["target_is_key"]));
        }
        return rows
            .GroupBy(r => (r.ChildSchema, r.ChildTable, r.ConstraintName))
            .Select(g => new DbForeignKey
            {
                ConstraintName = g.Key.ConstraintName,
                ChildTableSchema = g.Key.ChildSchema,
                ChildTableName = g.Key.ChildTable,
                ChildColumnNames = g.Select(r => r.ChildCol).ToArray(),
                ParentTableSchema = g.First().ParentSchema,
                ParentTableName = g.First().ParentTable,
                ParentColumnNames = g.Select(r => r.ParentCol).ToArray(),
                OnDelete = ForeignKeyDeleteRule.Normalize(g.First().DeleteRule),
                CascadeOnly = !g.First().TargetIsKey,
            })
            .ToList();
    }

    private static async Task<List<T>> ReadDtosAsync<T>(DbDataReader reader, Func<IDataReader, T> getDto)
    {
        var list = new List<T>();
        while (await reader.ReadAsync())
        {
            list.Add(getDto(reader));
        }
        return list;
    }
}
