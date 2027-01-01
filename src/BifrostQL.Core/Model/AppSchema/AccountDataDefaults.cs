namespace BifrostQL.Core.Model.AppSchema;

/// <summary>
/// Hides the account columns and tables of WordPress and Drupal that only the application itself
/// uses, unless the metadata gives them a <c>visibility</c> of their own.
/// <para>
/// A table is known by its columns and not by detection's result: that result names one application
/// per database, and none when a schema has the prefix's name or a signature table is missing.
/// Turning detection off, or forcing another application, turns this off too.
/// </para>
/// </summary>
internal static class AccountDataDefaults
{
    // Columns: what the table is known by. Hidden: the columns to hide; none means the whole table.
    private sealed record Rule(string App, string NameSuffix, string[] Columns, params string[] Hidden);

    private static readonly Rule[] Rules =
    {
        new("wordpress", "users", ["user_login", "user_pass", "user_activation_key"], "user_pass", "user_activation_key"),
        new("wordpress", "signups", ["signup_id", "activation_key"], "activation_key"),
        // Rows of the application and its plugins under any key, the user's roles among them, so the
        // whole table: a list of keys would never be complete.
        new("wordpress", "usermeta", ["umeta_id", "user_id", "meta_key", "meta_value"]),
        new("drupal", "users_field_data", ["uid", "pass"], "pass"),
        new("drupal", "sessions", ["uid", "sid", "session"]),
    };

    public static void Apply(IEnumerable<DbTable> tables, IDictionary<string, object?> dbMetadata)
    {
        if (Text(dbMetadata, MetadataKeys.AppSchema.AutoDetect) is { } auto
            && string.Equals(auto, "disabled", StringComparison.OrdinalIgnoreCase))
            return;
        var forced = Text(dbMetadata, MetadataKeys.AppSchema.App);

        foreach (var table in tables)
        foreach (var rule in Rules)
        {
            if (!string.IsNullOrEmpty(forced) && !string.Equals(rule.App, forced, StringComparison.OrdinalIgnoreCase)
                || !table.DbName.EndsWith(rule.NameSuffix, StringComparison.OrdinalIgnoreCase)
                || !rule.Columns.All(table.ColumnLookup.ContainsKey))
                continue;

            if (rule.Hidden.Length == 0)
                table.Metadata.TryAdd(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden);
            foreach (var column in rule.Hidden)
                table.ColumnLookup[column].Metadata.TryAdd(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden);
        }
    }

    private static string? Text(IDictionary<string, object?> metadata, string key)
        => metadata.TryGetValue(key, out var value) ? value?.ToString() : null;
}
