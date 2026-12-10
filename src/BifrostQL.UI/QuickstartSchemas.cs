using System.Reflection;
using System.Text;
using BifrostQL.Core.Model;

// Embedded resource loader for quickstart schemas
public static class QuickstartSchemas
{
    private static readonly Assembly ResourceAssembly = typeof(QuickstartSchemas).Assembly;
    private const string ResourcePrefix = "BifrostQL.UI.Schemas.";

    /// <summary>
    /// The quickstart schema names, derived from the embedded <c>Schemas/&lt;name&gt;.sql</c>
    /// DDL resources (seed files carry <c>-seed-</c>). The endpoint validates against this
    /// list, so a new schema file is offered without a second hand-kept list.
    /// </summary>
    public static IReadOnlyList<string> SchemaNames { get; } = ResourceAssembly
        .GetManifestResourceNames()
        .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                    && n.EndsWith(".sql", StringComparison.Ordinal)
                    && !n.Contains("-seed-", StringComparison.Ordinal))
        .Select(n => n[ResourcePrefix.Length..^".sql".Length])
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static readonly System.Text.RegularExpressions.Regex QuickstartFileName =
        new(@"^bifrost-(?<schema>[A-Za-z0-9_-]+)-\d{8}-\d{6}\.db$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Where a new quickstart database of <paramref name="schema"/> goes: a timestamped file in the
    /// temp folder. <see cref="SchemaOfFile"/> reads the schema back from this path.
    /// </summary>
    public static string NewFilePath(string schema, DateTime utcNow)
        => Path.Combine(Path.GetTempPath(), $"bifrost-{schema}-{utcNow:yyyyMMdd-HHmmss}.db");

    /// <summary>
    /// The quickstart schema a SQLite file was made from, or null when <paramref name="dataSource"/>
    /// is not a quickstart file (<see cref="NewFilePath"/>: in the temp folder, named for a schema
    /// this build ships). A quickstart reopened by its path (Connect SQLite, a recent connection,
    /// the command line) is the same database as the one Quick Start made, so it keeps that
    /// identity: its bundled profiles, the user's profiles and its saved objects.
    /// </summary>
    public static string? SchemaOfFile(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource == ":memory:")
            return null;
        string full;
        try { full = Path.GetFullPath(dataSource); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        var folder = Path.GetDirectoryName(full);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (folder is null || !string.Equals(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), temp,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return null;
        var match = QuickstartFileName.Match(Path.GetFileName(full));
        if (!match.Success)
            return null;
        var schema = match.Groups["schema"].Value;
        return SchemaNames.Contains(schema, StringComparer.Ordinal) ? schema : null;
    }

    /// <summary>The seed sizes a quickstart accepts.</summary>
    public static IReadOnlyList<string> DataSizes { get; } = new[] { "sample", "full" };

    /// <summary>
    /// The seed sizes one schema ships (<c>Schemas/&lt;name&gt;-seed-&lt;size&gt;.sql</c>), in
    /// <see cref="DataSizes"/> order. Org Model and Membership Manager ship sample data
    /// only, so the endpoint refuses <c>full</c> for them instead of creating an empty
    /// database.
    /// </summary>
    public static IReadOnlyList<string> SeedSizesFor(string schemaName)
    {
        var names = ResourceAssembly.GetManifestResourceNames();
        return DataSizes
            .Where(size => names.Contains($"{ResourcePrefix}{schemaName}-seed-{size}.sql", StringComparer.Ordinal))
            .ToArray();
    }

    public static Task<string?> LoadSchemaSql(string schemaName)
    {
        return LoadEmbeddedResourceAsync($"{ResourcePrefix}{schemaName}.sql");
    }

    public static Task<string?> LoadSeedSql(string schemaName, string dataSize)
    {
        return LoadEmbeddedResourceAsync($"{ResourcePrefix}{schemaName}-seed-{dataSize}.sql");
    }

    /// <summary>
    /// Loads the bundled per-connection profile config (<c>&lt;schema&gt;.bifrost.json</c>)
    /// for a quickstart schema, or null when none is embedded.
    /// </summary>
    public static Task<string?> LoadSampleConfig(string schema)
    {
        return LoadEmbeddedResourceAsync($"{ResourcePrefix}{schema}.bifrost.json");
    }

    /// <summary>
    /// Runs a whole quickstart script as ONE command. Microsoft.Data.Sqlite executes every
    /// statement in the command text in order, and its tokenizer knows string literals,
    /// comments and trigger bodies, so the host never splits SQL itself. (A <c>Split(';')</c>
    /// here cut <c>'…the club; bypasses…'</c> in the membership-manager seed into an
    /// unterminated literal.)
    /// </summary>
    public static async Task ExecuteScriptAsync(IDbConnFactory factory, string sql, CancellationToken ct)
    {
        await using var conn = factory.GetConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON;\n" + sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string?> LoadEmbeddedResourceAsync(string resourceName)
    {
        await using var stream = ResourceAssembly.GetManifestResourceStream(resourceName);
        if (stream == null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
