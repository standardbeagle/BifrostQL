using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// Shared parameter-binding helpers for the mutation/insert/batch/tree-sync
    /// executors, so the bind loops and identity coercion live in one place
    /// instead of being copied per resolver.
    /// </summary>
    internal static class DbParameterBinder
    {
        /// <summary>
        /// Renders a <c>"col"=&lt;placeholder&gt;</c> assignment for an UPDATE SET list,
        /// letting the dialect cast the bound parameter to the column's real type when its
        /// driver would otherwise bind it as text (PostgreSQL). See
        /// <see cref="ISqlDialect.AssignmentPlaceholder"/>.
        /// </summary>
        public static string SetAssignment(ISqlDialect dialect, IDbTable table, string column)
            => $"{dialect.EscapeIdentifier(column)}={dialect.AssignmentPlaceholder(column, ColumnType(table, column))}";

        /// <summary>
        /// Renders the value placeholder for an INSERT VALUES list, with the same
        /// dialect-aware cast as <see cref="SetAssignment"/>.
        /// </summary>
        public static string ValuePlaceholder(ISqlDialect dialect, IDbTable table, string column)
            => dialect.AssignmentPlaceholder(column, ColumnType(table, column));

        /// <summary>
        /// Renders the reference for a parameter compared to a column. Only a value that binds
        /// as text takes the dialect's cast, because Postgres will not compare a text parameter
        /// to a uuid or integer column. Anything else already has a type the database compares
        /// honestly, and a cast would change the question: <c>$1::integer</c> turns 2.4 into
        /// row 2, <c>true</c> into row 1, and <c>LessThan(1.4)</c> into less than 1.
        ///
        /// <para>One other case keeps the cast: a double or decimal against a single-precision
        /// column. Postgres would widen the column to double, where the stored 1.1f is
        /// 1.10000002384, so <c>_eq: 1.1</c> could never find the value the same field reads
        /// back. Narrowing the value compares it at the column's own precision.</para>
        /// </summary>
        public static string ComparisonPlaceholder(ISqlDialect dialect, string placeholder, string? dataType, object? value)
            => BindsAsText(value) || (value is double or decimal && IsSinglePrecision(dataType))
                ? dialect.CastParameterReference(placeholder, dataType)
                : value is DateTime
                    ? dialect.DateTimeComparisonReference(placeholder, dataType)
                    : placeholder;

        /// <summary>
        /// Renders the column side of a comparison with <paramref name="value"/>, the counterpart
        /// of <see cref="ComparisonPlaceholder"/>'s parameter: unchanged unless the dialect rewrites
        /// it (<see cref="ISqlDialect.ComparisonColumnReference"/>).
        /// </summary>
        public static string ComparisonColumn(ISqlDialect dialect, string columnReference, string? dataType, object? value)
            => dialect.ComparisonColumnReference(columnReference, dataType, ToProviderValue(value));

        private static bool IsSinglePrecision(string? dataType)
            => dataType is not null && StringNormalizer.NormalizeType(dataType) is "real" or "float4";

        /// <summary>
        /// Renders the <c>"col"=&lt;placeholder&gt;</c> test one key column runs against the
        /// value <see cref="AddParameters"/> binds for it.
        /// <para>A text key holding a character the column's collation gives no weight compares
        /// under the collation <see cref="ISqlDialect.PlanTextComparison"/> names, so key
        /// <c>k😀</c> does not address row <c>k</c> on SQL Server's default collation. A key compares
        /// by equality alone: a character even that collation ignores (the plan's required
        /// characters, such as ✨) still compares as absent, as the key's unique index does.</para>
        /// <para><paramref name="parameter"/> names the bound value where it is not under the column's own name.</para>
        /// </summary>
        public static string KeyComparison(ISqlDialect dialect, IDbTable table, string column, object? value, string? parameter = null)
        {
            var (columnRef, placeholder) = KeyOperands(dialect, table, column, value, parameter);
            return $"{columnRef}={placeholder}";
        }

        /// <summary>
        /// <see cref="KeyComparison"/> for any of several <paramref name="values"/>, the n-th bound under
        /// <paramref name="parameter"/>(n): an <c>IN</c> list, which a database searches once per row it reads where
        /// it would test every <c>OR</c> term.
        /// </summary>
        public static string KeyIsAnyOf(ISqlDialect dialect, IDbTable table, string column, IReadOnlyList<object?> values, Func<int, string> parameter)
        {
            var lists = values.Select((value, i) => KeyOperands(dialect, table, column, value, parameter(i)))
                .GroupBy(operands => operands.Column, operands => operands.Placeholder)
                .Select(list => $"{list.Key} IN ({string.Join(",", list)})");
            return $"({string.Join(" OR ", lists)})";
        }

        private static (string Column, string Placeholder) KeyOperands(ISqlDialect dialect, IDbTable table, string column, object? value, string? parameter)
        {
            var columnRef = dialect.EscapeIdentifier(column);
            if (ToProviderValue(value) is string text && table.ColumnLookup.TryGetValue(column, out var keyColumn)
                && dialect.PlanTextComparison(keyColumn.Collation, new[] { text }).Collation is { } collation)
                columnRef = dialect.CollateText(columnRef, collation);
            return (ComparisonColumn(dialect, columnRef, ColumnType(table, column), value),
                ComparisonPlaceholder(dialect, dialect.AssignmentPlaceholder(parameter ?? column, null), ColumnType(table, column), value));
        }

        private static bool BindsAsText(object? value)
            => ToProviderValue(value) is string or char or IEnumerable<string>;

        private static string? ColumnType(IDbTable table, string column)
            => table.ColumnLookup.TryGetValue(column, out var c) ? c.ParameterDataType : null;

        /// <summary>
        /// Resolves a mutation-input key to its database column name. Client input
        /// is keyed by GraphQL field name (which can be sanitized/prefixed and so
        /// differ from the real column), while transformer-added keys (tenant,
        /// soft-delete, audit) are already database names. Map GraphQL → DB and
        /// pass through anything already a database column, so downstream SQL and
        /// parameters use one consistent name space.
        /// </summary>
        public static string ToDbColumnName(IDbTable table, string key)
            => table.GraphQlLookup.TryGetValue(key, out var col) ? col.DbName : key;

        /// <summary>
        /// Rekeys a mutation data map from GraphQL field names to database column
        /// names via <see cref="ToDbColumnName"/>.
        /// </summary>
        public static Dictionary<string, object?> ToDbColumnKeys(IDbTable table, IReadOnlyDictionary<string, object?> data)
        {
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in data)
                result[ToDbColumnName(table, kv.Key)] = kv.Value;
            return result;
        }

        /// <summary>
        /// True when the given mutation-input key maps to a primary-key column,
        /// tolerant of both GraphQL field names and raw database column names.
        /// </summary>
        public static bool IsPrimaryKeyColumn(IDbTable table, string key)
        {
            if (table.GraphQlLookup.TryGetValue(key, out var byGraphQl))
                return byGraphQl.IsPrimaryKey;
            return table.ColumnLookup.TryGetValue(key, out var byDb) && byDb.IsPrimaryKey;
        }

        /// <summary>
        /// Binds <c>@columnName</c> parameters from a column → value map. Column
        /// names that are not valid parameter identifiers (spaces, punctuation)
        /// are sanitized via <see cref="SqlParameterNames.Sanitize"/>, matching
        /// the placeholders <see cref="ISqlDialect.AssignmentPlaceholder"/>
        /// renders into the SQL text.
        /// </summary>
        public static void AddParameters(DbCommand cmd, IReadOnlyDictionary<string, object?> data)
        {
            foreach (var kv in data)
                Bind(cmd, $"@{SqlParameterNames.Sanitize(kv.Key)}", kv.Value, dbType: null);
        }

        /// <summary>
        /// Binds the positional value <c>@p&lt;index&gt;</c> (<see cref="SqlParameterNames.Generated"/>),
        /// for a statement that names its values by position instead of by column (a multi-row
        /// INSERT binds one value per row per column).
        /// </summary>
        public static void AddPositionalParameter(DbCommand cmd, int index, object? value)
            => Bind(cmd, $"@{SqlParameterNames.Generated(index)}", value, dbType: null);

        /// <summary>
        /// Binds the <c>@p0/@p1/…</c> parameters carried by a rendered
        /// AdditionalFilter. Their names come from SqlParameterCollection, whose
        /// generated shape <see cref="SqlParameterNames"/> reserves against
        /// column-derived names, so they cannot collide with the
        /// <c>@columnName</c> parameters above.
        /// </summary>
        public static void AddExtraParameters(DbCommand cmd, IReadOnlyList<SqlParameterInfo>? parameters)
        {
            if (parameters == null) return;
            foreach (var info in parameters)
                Bind(cmd, info.Name, info.Value, info.DbType);
        }

        /// <summary>
        /// Binds one parameter, refusing to bind a name already on the command.
        /// Last-write-wins (or provider-defined first-wins) on a duplicate name is
        /// how a client-supplied column value silently replaced a
        /// transformer-injected predicate's value — a cross-tenant read/write with
        /// no error anywhere. The namespaces are now structurally disjoint, so a
        /// duplicate means an invariant broke: fail the request rather than emit
        /// SQL whose predicate is not the one the transformer built.
        /// </summary>
        private static void Bind(DbCommand cmd, string name, object? value, string? dbType)
        {
            if (cmd.Parameters.Contains(name))
                throw new BifrostExecutionError(
                    $"Parameter '{name}' is already bound on this command. Refusing to rebind it, " +
                    "because a duplicate parameter name silently substitutes one bound value for " +
                    "another and can defeat a transformer-injected security predicate.");

            var p = cmd.CreateParameter();
            p.ParameterName = name;
            SetValue(p, value);
            if (dbType != null)
                p.DbType = Enum.Parse<System.Data.DbType>(dbType);
            cmd.Parameters.Add(p);
        }

        // Parameter type -> the DbType its provider must bind a DateTime as. A provider whose
        // inference loses precision registers here (SqlClient infers datetime, 1/300 s).
        private static readonly ConcurrentDictionary<Type, DbType> DateTimeParameterTypes = new();

        /// <summary>
        /// Registers the <see cref="DbType"/> a provider's parameter type binds a
        /// <see cref="DateTime"/> as, for a provider whose own inference would round it. Called
        /// by the dialect package (SQL Server: <c>datetime2</c>).
        /// </summary>
        internal static void BindDateTimeAs(Type parameterType, DbType dbType) => DateTimeParameterTypes[parameterType] = dbType;

        // Parameter type -> a last step a provider needs on every bound value (Npgsql: the
        // year-0001 and year-9999 temporal values, which it would send as -infinity/infinity).
        private static readonly ConcurrentDictionary<Type, Action<DbParameter>> ParameterAdapters = new();

        /// <summary>
        /// Registers a step run on every parameter of <paramref name="parameterType"/> after its
        /// value is set (<see cref="SetValue"/>), for a provider that would bind some value as a
        /// different one. Called by the dialect package (PostgreSQL: <c>PostgresDialect</c>).
        /// </summary>
        internal static void AdaptParameters(Type parameterType, Action<DbParameter> adapter) => ParameterAdapters[parameterType] = adapter;

        /// <summary>
        /// Sets a parameter's value as every bind site must: converted to a type the provider can
        /// bind (<see cref="ToProviderValue"/>), a <see cref="DateTime"/> typed as its
        /// provider registered (<see cref="BindDateTimeAs"/>), so no bind site rounds a value, and
        /// then the provider's own adapter (<see cref="AdaptParameters"/>).
        /// </summary>
        internal static void SetValue(DbParameter parameter, object? value)
        {
            var providerValue = ToProviderValue(value);
            if (IsNegativeZero(providerValue) && NegativeZeroAsTextParameterTypes.ContainsKey(parameter.GetType()))
                providerValue = "-0e0";
            parameter.Value = providerValue ?? DBNull.Value;
            if (providerValue is DateTime && DateTimeParameterTypes.TryGetValue(parameter.GetType(), out var dbType))
                parameter.DbType = dbType;
            if (providerValue is not null && ParameterAdapters.TryGetValue(parameter.GetType(), out var adapter))
                adapter(parameter);
        }

        // Parameter types whose provider loses the sign of a negative zero (see BindNegativeZeroAsText).
        private static readonly ConcurrentDictionary<Type, bool> NegativeZeroAsTextParameterTypes = new();

        /// <summary>
        /// Registers a provider parameter type that writes a <see cref="double"/> or <see cref="float"/>
        /// negative zero so that the engine stores +0, so such a value is bound as the text
        /// <c>-0e0</c> instead, which the engine converts to its own negative zero. Called by the
        /// dialect package (MySQL: MySqlConnector writes -0.0 as <c>-0</c>, which MySQL reads as the
        /// integer 0).
        /// </summary>
        internal static void BindNegativeZeroAsText(Type parameterType) => NegativeZeroAsTextParameterTypes[parameterType] = true;

        // Parameter type -> how its provider leaves a text value untyped (see BindUntypedTextWith).
        private static readonly ConcurrentDictionary<Type, Action<DbParameter>> UntypedTextBinders = new();

        /// <summary>
        /// Registers how a provider parameter type binds text with no declared type, for a server that
        /// will not compare a text parameter with a column of another type. Called by the dialect
        /// package (PostgreSQL).
        /// </summary>
        internal static void BindUntypedTextWith(Type parameterType, Action<DbParameter> binder) => UntypedTextBinders[parameterType] = binder;

        /// <summary>
        /// Binds the text of a value whose column's type the caller does not know, so that it compares
        /// as that type: a key read from an integer, uuid or text column and carried as a string. The
        /// other servers convert a text parameter to the column's type themselves.
        /// </summary>
        internal static void SetUntypedText(DbParameter parameter, string text)
        {
            parameter.DbType = DbType.String;
            parameter.Value = text;
            if (UntypedTextBinders.TryGetValue(parameter.GetType(), out var binder))
                binder(parameter);
        }

        // Parameter types whose provider writes a decimal as text (see BindStandaloneDecimalAsDouble).
        private static readonly ConcurrentDictionary<Type, bool> StandaloneDecimalAsDoubleParameterTypes = new();

        /// <summary>
        /// Registers a provider parameter type that writes a <see cref="decimal"/> as text. A column
        /// converts that text to its own type, but SQL a caller wrote may compare the parameter with
        /// an expression, which converts nothing, so there it is bound as a <see cref="double"/>.
        /// Called by the dialect package (SQLite, where any text sorts above any number).
        /// </summary>
        internal static void BindStandaloneDecimalAsDouble(Type parameterType) => StandaloneDecimalAsDoubleParameterTypes[parameterType] = true;

        /// <summary>The value to bind for a parameter of SQL a caller wrote, whose use in it is unknown.</summary>
        internal static object? ToStandaloneValue(DbParameter parameter, object? value)
            => value is decimal number && StandaloneDecimalAsDoubleParameterTypes.ContainsKey(parameter.GetType()) ? (double)number : value;

        private static bool IsNegativeZero(object? value) => value switch
        {
            double d => d == 0 && double.IsNegative(d),
            float f => f == 0 && float.IsNegative(f),
            _ => false,
        };

        /// <summary>
        /// Converts a value to something an ADO.NET provider can bind.
        ///
        /// GraphQL's <c>BigInt</c> scalar hands us a <see cref="BigInteger"/>, which no
        /// provider maps — binding one throws "No mapping exists from object type
        /// System.Numerics.BigInteger to a known managed provider native type" and fails
        /// the request AFTER validation passed. That made every filter on a bigint
        /// column fail at the database, whatever value was supplied.
        ///
        /// A value outside <see cref="long"/> range cannot be stored in a bigint column,
        /// so it is bound as text: it matches no row (the truthful answer), or on PostgreSQL,
        /// whose cast to the column's type refuses it, fails with <c>INVALID_VALUE</c>, instead
        /// of being truncated into a different, valid-looking key.
        /// </summary>
        private static object? ToProviderValue(object? value) => value switch
        {
            BigInteger big when big >= long.MinValue && big <= long.MaxValue => (long)big,
            BigInteger big => big.ToString(CultureInfo.InvariantCulture),
            _ => value,
        };

        /// <summary>
        /// Identity values come back as <see cref="decimal"/> from some providers;
        /// coerce to <see cref="long"/> so downstream consumers see a stable type.
        /// </summary>
        public static object? HandleDecimals(object? value) => value switch
        {
            null => null,
            decimal d => Convert.ToInt64(d),
            _ => value,
        };
    }
}
