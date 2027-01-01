using System;
using System.Collections.Generic;
using System.Linq;
using BifrostQL.Core.Modules.ComputedColumns;
using BifrostQL.Core.Modules.Deferred;
using BifrostQL.Core.Modules.Fts;

namespace BifrostQL.Core.Model
{
    /// <summary>
    /// A table the host signs users in from, by its database name (the sign-in configuration names no
    /// schema, so a table of that name in any schema counts), with its password-hash and role-list columns.
    /// </summary>
    internal sealed record SignInTable(string TableName, string PasswordHashColumn, string RolesColumn)
    {
        public bool Is(IDbTable table) => string.Equals(table.DbName, TableName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What a served model shows of the host's sign-in tables. A sign-in table is hidden unless the
    /// endpoint's base metadata names it, <c>schema.table</c> without a wildcard, and sets
    /// <c>visibility: visible</c>; a profile may still hide it, and never opens it. Its password-hash
    /// column is always hidden. Opened, its role list has no writer until a <c>write-requires</c> rule
    /// on the column names one (the model's <c>policy-admin-role</c> passes, as for every column).
    /// Metadata that would carry the password hash past that hiding is refused (<see cref="Validate"/>).
    /// <para>The base rules are held here, apart from the rules a model is built with, so that every
    /// profile of an endpoint gets one answer.</para>
    /// </summary>
    internal sealed class SignInTables
    {
        public static readonly SignInTables None = new(Array.Empty<SignInTable>(), new MetadataLoader(Array.Empty<string>()));

        private readonly IReadOnlyList<SignInTable> _tables;
        private readonly MetadataLoader _baseRules;

        public SignInTables(IReadOnlyList<SignInTable> tables, MetadataLoader baseRules)
        {
            _tables = tables ?? throw new ArgumentNullException(nameof(tables));
            _baseRules = baseRules ?? throw new ArgumentNullException(nameof(baseRules));
        }

        /// <summary>Stamps the rule onto <paramref name="tables"/>, over whatever metadata they carry.</summary>
        public void Apply(
            IEnumerable<DbTable> tables, IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            if (_tables.Count == 0)
                return;
            foreach (var table in tables)
            foreach (var signIn in _tables.Where(s => s.Is(table)))
            {
                if (table.ColumnLookup.TryGetValue(signIn.PasswordHashColumn, out var passwordHash))
                    passwordHash.Metadata[MetadataKeys.Ui.Visibility] = MetadataKeys.Ui.Hidden;

                var named = NamedVisibility(_baseRules, additionalMetadata, table.TableSchema, table.DbName);
                if (!string.Equals(named, MetadataKeys.Ui.Visible, StringComparison.OrdinalIgnoreCase))
                    table.Metadata[MetadataKeys.Ui.Visibility] = MetadataKeys.Ui.Hidden;
                // An empty grant list: no caller holds it.
                else if (table.ColumnLookup.TryGetValue(signIn.RolesColumn, out var roles))
                    roles.Metadata.TryAdd(MetadataKeys.Policy.WriteRequires, "");
            }
        }

        /// <summary>
        /// Refuses a served sign-in table whose metadata works on the password hash another way: a computed
        /// column over it, <c>search</c> on it, or <c>deferrable</c>, whose undo writes the whole earlier row.
        /// </summary>
        public void Validate(IDbModel model)
        {
            foreach (var table in model.Tables)
            foreach (var signIn in _tables.Where(s => s.Is(table)))
            {
                var hash = signIn.PasswordHashColumn;
                bool IsHash(string column) => string.Equals(column, hash, StringComparison.OrdinalIgnoreCase);

                foreach (var key in ComputedColumnConfigCollector.DeclaredKeys)
                    foreach (var computed in ComputedColumnConfigCollector.Declared(table, key))
                        if (computed.Dependencies.Any(IsHash)
                            || computed.ExpressionOrProvider.Contains(hash, StringComparison.OrdinalIgnoreCase))
                            throw Refused(table, key, $"computed column '{computed.Name}' uses the password column '{hash}'");
                if (FtsConfig.FromTable(table).SearchColumns.Any(IsHash))
                    throw Refused(table, MetadataKeys.Fts.Search, $"it lists the password column '{hash}'");
                if (DeferredConfig.FromTable(table).IsDeferrable)
                    throw Refused(table, MetadataKeys.Deferred.Deferrable, $"an undo writes every column, '{hash}' too");
            }
        }

        private static InvalidOperationException Refused(IDbTable table, string key, string reason) => new(
            $"'{key}' on '{table.TableSchema}.{table.DbName}' is refused, because users sign in from this table: {reason}. Remove the rule.");

        /// <summary>
        /// A rule that names a sign-in table in a schema this database has no such table in, which leaves the
        /// table hidden: what to change, or null when there is nothing to say.
        /// </summary>
        public string? SchemaAdvisory(
            IReadOnlyCollection<IDbTable> tables, IDictionary<string, IDictionary<string, object?>>? additionalMetadata)
        {
            foreach (var signIn in _tables)
            {
                var present = tables.Where(signIn.Is).ToList();
                if (present.Count > 0
                    && IsDecision(NamedVisibility(_baseRules, additionalMetadata, schema: null, signIn.TableName))
                    && !present.Any(t => IsDecision(NamedVisibility(_baseRules, additionalMetadata, t.TableSchema, t.DbName))))
                    return $"the local sign-in table is {string.Join(", ", present.Select(t => $"'{t.TableSchema}.{t.DbName}'"))} here, " +
                        $"but the visibility rule for '{signIn.TableName}' names another schema, so the table is not served. Name its schema in the rule.";
            }
            return null;
        }

        /// <summary>Whether a <c>visibility</c> value is one of the two that settle whether the table is served.</summary>
        public static bool IsDecision(string? visibility) =>
            string.Equals(visibility, MetadataKeys.Ui.Visible, StringComparison.OrdinalIgnoreCase)
            || string.Equals(visibility, MetadataKeys.Ui.Hidden, StringComparison.OrdinalIgnoreCase);

        /// <summary>The <c>visibility</c> the metadata gives the table by name (<see cref="NamedValue"/>).</summary>
        public static string? NamedVisibility(
            MetadataLoader rules, IDictionary<string, IDictionary<string, object?>>? additionalMetadata,
            string? schema, string table) => NamedValue(rules, additionalMetadata, schema, table, MetadataKeys.Ui.Visibility);

        /// <summary>
        /// The value of <paramref name="key"/> the metadata gives the table by name, or null when no rule names it
        /// with that key. A null <paramref name="schema"/> asks for the table in any schema.
        /// A metadata source's entry wins over the rule strings, as in the model.
        /// </summary>
        public static string? NamedValue(
            MetadataLoader rules, IDictionary<string, IDictionary<string, object?>>? additionalMetadata,
            string? schema, string table, string key)
        {
            if (additionalMetadata is not null)
                foreach (var (name, metadata) in additionalMetadata)
                    if (MetadataLoader.IsNameOf(name, schema, table)
                        && metadata.FirstOrDefault(kv => string.Equals(
                            kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value?.ToString() is { } value)
                        return value.Trim();
            return rules.NamedTableValue(schema, table, key);
        }
    }
}
