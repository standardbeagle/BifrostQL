namespace BifrostQL.Core.Model
{
    /// <summary>
    /// Configuration for the generic table query feature (_table).
    /// Disabled by default; must be explicitly enabled via model metadata "generic-table: enabled" (any on switch).
    /// </summary>
    public sealed class GenericTableConfig
    {
        /// <summary>
        /// Model-level switch that publishes the <c>_table(name, limit, offset, filter)</c> root
        /// query, which reads any allowed table by name for callers holding
        /// <see cref="RoleMetadataKey"/>. Off when absent; set it to <c>enabled</c> (or any on
        /// switch such as <c>true</c>) to turn it on. A value that is not a switch fails model load.
        /// <para>
        /// <c>_table</c> runs the same row filters and column guards (tenant, soft-delete,
        /// policy) as ordinary table queries.
        /// </para>
        /// </summary>
        public const string MetadataKey = "generic-table";
        public const string MetadataEnabled = "enabled";

        /// <summary>
        /// Model-level role a caller must hold to run <c>_table</c>; defaults to
        /// <c>bifrost-admin</c>.
        /// <para>
        /// Unauthenticated callers are always refused. The role is matched against the
        /// principal's roles and against <c>role</c>, <c>roles</c> and standard role claims
        /// (case-insensitive). It gates access to the surface only; it does not exempt the caller
        /// from row or column security. Not validated at model load.
        /// </para>
        /// </summary>
        public const string RoleMetadataKey = "generic-table-role";

        /// <summary>
        /// Model-level positive integer capping the rows one <c>_table</c> call returns; defaults
        /// to 1000.
        /// <para>
        /// An omitted <c>limit</c> asks for this many; the model's <c>max-query-rows</c> ceiling
        /// still applies on top. A value that is not a positive integer is not caught by the
        /// model-load validator; it fails schema build with an error naming the key, but only when
        /// <see cref="MetadataKey"/> is on.
        /// </para>
        /// </summary>
        public const string MaxRowsMetadataKey = "generic-table-max-rows";

        /// <summary>
        /// Model-level comma-separated list of the table names <c>_table</c> may read; when absent,
        /// every table not in <see cref="DeniedTablesMetadataKey"/> is readable.
        /// <para>
        /// Entries are compared case-insensitively with the <c>name</c> argument exactly as the
        /// caller passes it (the table's GraphQL name), not the database name. Names are not
        /// checked against the model at load, so a typo silently allows nothing for that table.
        /// </para>
        /// </summary>
        public const string AllowedTablesMetadataKey = "generic-table-allowed";

        /// <summary>
        /// Model-level comma-separated list of table names <c>_table</c> refuses; checked before,
        /// and winning over, <see cref="AllowedTablesMetadataKey"/>. No table is denied when absent.
        /// <para>
        /// Entries are compared case-insensitively with the <c>name</c> argument as passed (the
        /// table's GraphQL name). Names are not checked against the model at load, so a misspelt
        /// entry denies nothing; prefer <see cref="AllowedTablesMetadataKey"/> for a fail-closed
        /// list.
        /// </para>
        /// </summary>
        public const string DeniedTablesMetadataKey = "generic-table-denied";

        public const string DefaultRequiredRole = "bifrost-admin";
        public const int DefaultMaxRows = 1000;

        public bool Enabled { get; init; }
        public string RequiredRole { get; init; } = DefaultRequiredRole;
        public int MaxRows { get; init; } = DefaultMaxRows;
        public IReadOnlyCollection<string>? AllowedTables { get; init; }
        public IReadOnlyCollection<string>? DeniedTables { get; init; }

        public bool IsTableAllowed(string tableName)
        {
            if (!Enabled)
                return false;

            if (DeniedTables != null && DeniedTables.Any(d =>
                    string.Equals(d, tableName, StringComparison.OrdinalIgnoreCase)))
                return false;

            if (AllowedTables != null)
                return AllowedTables.Any(a =>
                    string.Equals(a, tableName, StringComparison.OrdinalIgnoreCase));

            return true;
        }

        /// <summary>
        /// The one parse of <see cref="MetadataKey"/>: the schema gate, the resolver config and
        /// model-load validation all call it, so the field and the resolver cannot disagree.
        /// Any boolean switch token is accepted; any other value throws.
        /// </summary>
        public static bool IsEnabled(IDbModel model)
            => Utils.MetadataSwitch.ParseStrict(model.GetMetadataValue(MetadataKey), false, MetadataKey);

        public static GenericTableConfig FromModel(IDbModel model)
        {
            var enabled = IsEnabled(model);

            var role = model.GetMetadataValue(RoleMetadataKey) ?? DefaultRequiredRole;

            var maxRows = Utils.MetadataNumber.PositiveInt(
                model.GetMetadataValue(MaxRowsMetadataKey), DefaultMaxRows, MaxRowsMetadataKey);

            var allowedStr = model.GetMetadataValue(AllowedTablesMetadataKey);
            var allowed = string.IsNullOrWhiteSpace(allowedStr)
                ? null
                : (IReadOnlyCollection<string>)allowedStr
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var deniedStr = model.GetMetadataValue(DeniedTablesMetadataKey);
            var denied = string.IsNullOrWhiteSpace(deniedStr)
                ? null
                : (IReadOnlyCollection<string>)deniedStr
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            return new GenericTableConfig
            {
                Enabled = enabled,
                RequiredRole = role,
                MaxRows = maxRows,
                AllowedTables = allowed,
                DeniedTables = denied,
            };
        }
    }
}
