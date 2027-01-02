namespace BifrostQL.Core.Model.AppSchema;

/// <summary>
/// Detects WordPress database schemas by looking for {prefix}users + {prefix}posts + {prefix}options
/// table patterns. Supports several installations in one database, and a WordPress network, whose
/// further sites have their own tables (<c>wp_2_posts</c>) and share the main site's users.
/// </summary>
public sealed class WordPressDetector : IAppSchemaDetector
{
    public string AppName => "wordpress";

    /// <summary>Signature tables (base names without prefix) — ALL must be present for detection.</summary>
    private static readonly string[] SignatureTables = { "users", "posts", "options" };

    /// <summary>Tables (base names) the sites of a network share: only the main site has them.</summary>
    private static readonly string[] NetworkSharedTables = { "users", "usermeta" };

    /// <summary>Additional tables that strengthen confidence when present.</summary>
    private static readonly string[] SupportingTables =
    {
        "postmeta", "usermeta", "comments", "commentmeta",
        "terms", "termmeta", "term_taxonomy", "term_relationships"
    };

    /// <summary>Action scheduler tables that should be hidden by default.</summary>
    private static readonly string[] HiddenTablePatterns =
    {
        "actionscheduler_actions", "actionscheduler_claims",
        "actionscheduler_groups", "actionscheduler_logs"
    };

    /// <summary>Base table names mapped to the titles people see.</summary>
    private static readonly (string BaseName, string Title)[] TableTitles =
    {
        ("posts", "Posts"),
        ("postmeta", "Post Meta"),
        ("users", "Users"),
        ("usermeta", "User Meta"),
        ("comments", "Comments"),
        ("commentmeta", "Comment Meta"),
        ("options", "Options"),
        ("terms", "Terms"),
        ("termmeta", "Term Meta"),
        ("term_taxonomy", "Term Taxonomy"),
        ("term_relationships", "Term Relationships"),
        ("links", "Links"),
    };

    /// <summary>
    /// WordPress EAV meta tables: (MetaBaseName, ParentBaseName, FkColumn, KeyColumn, ValueColumn).
    /// </summary>
    private static readonly (string Meta, string Parent, string Fk, string Key, string Value)[] EavTables =
    {
        ("postmeta", "posts", "post_id", "meta_key", "meta_value"),
        ("usermeta", "users", "user_id", "meta_key", "meta_value"),
        ("termmeta", "terms", "term_id", "meta_key", "meta_value"),
        ("commentmeta", "comments", "comment_id", "meta_key", "meta_value"),
    };

    /// <summary>WordPress FK relationships expressed as base table names (no prefix).</summary>
    private static readonly SyntheticForeignKey[] WordPressForeignKeys =
    {
        new("posts", "post_author", "users", "ID"),
        new("posts", "post_parent", "posts", "ID"),
        new("postmeta", "post_id", "posts", "ID"),
        new("usermeta", "user_id", "users", "ID"),
        new("comments", "comment_post_ID", "posts", "ID"),
        new("comments", "user_id", "users", "ID"),
        new("commentmeta", "comment_id", "comments", "comment_ID"),
        new("termmeta", "term_id", "terms", "term_id"),
        new("term_taxonomy", "term_id", "terms", "term_id"),
        new("term_relationships", "term_taxonomy_id", "term_taxonomy", "term_taxonomy_id"),
    };

    /// <summary>
    /// Columns that typically contain serialized PHP data in WordPress.
    /// Format: (TableBaseName, ColumnName)
    /// </summary>
    private static readonly (string TableBase, string ColumnName)[] SerializedPhpColumns =
    {
        ("postmeta", "meta_value"),
        ("usermeta", "meta_value"),
        ("termmeta", "meta_value"),
        ("commentmeta", "meta_value"),
        ("options", "option_value"),
    };

    /// <summary>
    /// Columns that hold the web address of an uploaded picture. An attachment's <c>guid</c> is the
    /// address of its file; other posts keep a page address there, which is no picture.
    /// </summary>
    private static readonly (string TableBase, string ColumnName)[] ImageAddressColumns =
    {
        ("posts", "guid"),
    };

    public bool IsEnabled(IDictionary<string, object?> dbMetadata)
    {
        if (dbMetadata.TryGetValue(MetadataKeys.AppSchema.AutoDetect, out var val)
            && string.Equals(val?.ToString(), "disabled", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    public DetectionResult? Detect(IReadOnlyList<IDbTable> tables, IReadOnlyCollection<string> existingSchemas)
    {
        var tableDbNames = new HashSet<string>(tables.Select(t => t.DbName), StringComparer.Ordinal);

        // Find valid prefixes using case-sensitive matching, then merge case-variant prefixes
        // that would produce conflicting GraphQL group names
        var validPrefixes = FindValidPrefixes(tableDbNames);
        validPrefixes = MergeCaseVariantPrefixes(validPrefixes, tableDbNames);
        if (validPrefixes.Count == 0)
            return null;

        // Filter out prefixes whose group name conflicts with existing DB schemas
        var existingSchemasSet = new HashSet<string>(existingSchemas, StringComparer.OrdinalIgnoreCase);
        validPrefixes = validPrefixes
            .Where(p => !existingSchemasSet.Contains(GroupNameFromPrefix(p)))
            .ToList();

        if (validPrefixes.Count == 0)
            return null;

        // Each site's prefix, with the prefix its shared tables have.
        var sites = validPrefixes.Select(p => (Prefix: p, SharedPrefix: p))
            .Concat(FindNetworkSites(validPrefixes, tableDbNames)
                .Where(s => !existingSchemasSet.Contains(GroupNameFromPrefix(s.Prefix))))
            .ToList();

        var prefixGroups = new List<PrefixGroup>();
        var additionalMetadata = new Dictionary<string, IDictionary<string, object?>>();
        var explicitForeignKeys = new List<SyntheticForeignKey>();
        var columnMetadata = new Dictionary<string, IDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);

        // Every schema that holds each table name. One name can live in several schemas (two
        // sites side by side), so metadata is keyed once per schema, never by the bare name.
        var schemasByDbName = tables.ToLookup(t => t.DbName, t => t.TableSchema ?? "", StringComparer.Ordinal);

        // Track total tables and supporting tables found for confidence calculation
        var totalTablesFound = 0;
        var supportingTablesFound = 0;

        foreach (var (prefix, sharedPrefix) in sites)
        {
            // Collect all tables belonging to this prefix using case-sensitive matching
            // so that wp_posts and wP_posts are correctly separated
            var groupTableNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dbName in tableDbNames)
            {
                if (dbName.StartsWith(prefix, StringComparison.Ordinal))
                    groupTableNames.Add(dbName);
            }

            totalTablesFound += groupTableNames.Count;

            // Count supporting tables for confidence calculation
            foreach (var supportingTable in SupportingTables)
            {
                if (groupTableNames.Contains(prefix + supportingTable))
                    supportingTablesFound++;
            }

            var groupName = GroupNameFromPrefix(prefix);
            prefixGroups.Add(new PrefixGroup(prefix, groupName, groupTableNames));

            // Resolve FKs: expand base names to prefixed names, only if both tables exist
            foreach (var fk in WordPressForeignKeys)
            {
                var childFull = prefix + fk.ChildTable;
                var parentFull = (NetworkSharedTables.Contains(fk.ParentTable) ? sharedPrefix : prefix) + fk.ParentTable;
                if (groupTableNames.Contains(childFull) && tableDbNames.Contains(parentFull))
                    explicitForeignKeys.Add(new SyntheticForeignKey(childFull, fk.ChildColumn, parentFull, fk.ParentColumn));
            }

            // Inject metadata: hidden tables
            foreach (var pattern in HiddenTablePatterns)
            {
                var fullName = prefix + pattern;
                if (groupTableNames.Contains(fullName))
                {
                    foreach (var key in TableMetadataKeys(schemasByDbName, fullName))
                        additionalMetadata[key] = new Dictionary<string, object?> { [MetadataKeys.Ui.Visibility] = MetadataKeys.Ui.Hidden };
                }
            }

            // Inject metadata: table titles
            foreach (var (baseName, title) in TableTitles)
            {
                var fullName = prefix + baseName;
                if (groupTableNames.Contains(fullName))
                {
                    foreach (var key in TableMetadataKeys(schemasByDbName, fullName))
                    {
                        if (additionalMetadata.TryGetValue(key, out var existing))
                            existing[MetadataKeys.DataType.Title] = title;
                        else
                            additionalMetadata[key] = new Dictionary<string, object?> { [MetadataKeys.DataType.Title] = title };
                    }
                }
            }

            // Inject metadata: EAV meta table configuration
            foreach (var (meta, parent, fk, keyCol, valueCol) in EavTables)
            {
                var metaFull = prefix + meta;
                var parentFull = prefix + parent;
                if (!groupTableNames.Contains(metaFull) || !groupTableNames.Contains(parentFull))
                    continue;

                // Only where the parent is served: a hidden table takes no _meta field, and
                // model load refuses an eav-parent that names a table it does not serve.
                var servedParents = tables
                    .Where(t => string.Equals(t.DbName, parentFull, StringComparison.Ordinal)
                                && !t.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
                    .ToLookup(_ => metaFull, t => t.TableSchema ?? "", StringComparer.Ordinal);
                foreach (var metadataKey in TableMetadataKeys(schemasByDbName, metaFull)
                             .Intersect(TableMetadataKeys(servedParents, metaFull), StringComparer.Ordinal))
                {
                    if (!additionalMetadata.TryGetValue(metadataKey, out var metaDict))
                    {
                        metaDict = new Dictionary<string, object?>();
                        additionalMetadata[metadataKey] = metaDict;
                    }
                    metaDict[MetadataKeys.Eav.Parent] = parentFull;
                    metaDict[MetadataKeys.Eav.ForeignKey] = fk;
                    metaDict[MetadataKeys.Eav.Key] = keyCol;
                    metaDict[MetadataKeys.Eav.Value] = valueCol;
                }
            }

            // Inject column metadata: serialized PHP columns
            foreach (var (tableBase, columnName) in SerializedPhpColumns)
                foreach (var columnKey in ColumnMetadataKeys(tables, prefix + tableBase, columnName))
                    columnMetadata[columnKey] = new Dictionary<string, object?>
                    {
                        [MetadataKeys.DataType.Type] = MetadataKeys.DataType.PhpSerialized,
                        [MetadataKeys.DataType.Format] = "php",
                    };

            // Inject column metadata: picture addresses
            foreach (var (tableBase, columnName) in ImageAddressColumns)
                foreach (var columnKey in ColumnMetadataKeys(tables, prefix + tableBase, columnName))
                    columnMetadata[columnKey] = new Dictionary<string, object?>
                    {
                        [MetadataKeys.Ui.DisplayFormat] = "image",
                    };
        }

        var schemaResult = new AppSchemaResult(AppName, prefixGroups, additionalMetadata, explicitForeignKeys)
        {
            ColumnMetadata = columnMetadata
        };

        // Calculate confidence score based on supporting tables found
        var confidence = CalculateConfidence(supportingTablesFound, sites.Count);

        return DetectionResult.Create(AppName, confidence, schemaResult);
    }

    /// <summary>
    /// Calculate confidence score based on supporting tables found.
    /// Base confidence of 0.6 for signature tables, increases with supporting tables.
    /// </summary>
    private static double CalculateConfidence(int supportingTablesFound, int prefixCount)
    {
        // Base confidence for having all signature tables
        const double baseConfidence = 0.6;

        // Maximum additional confidence from supporting tables
        const double maxAdditionalConfidence = 0.35;

        // Normalize supporting tables by prefix count
        var normalizedSupportingTables = supportingTablesFound / (double)prefixCount;

        // Calculate additional confidence based on ratio of supporting tables found
        var supportingRatio = normalizedSupportingTables / SupportingTables.Length;
        var additionalConfidence = supportingRatio * maxAdditionalConfidence;

        // Small bonus for multiple prefixes (multisite detection)
        var multisiteBonus = prefixCount > 1 ? 0.05 : 0.0;

        return Math.Min(baseConfidence + additionalConfidence + multisiteBonus, 1.0);
    }

    /// <summary>
    /// Find all prefixes where every signature table exists with that prefix.
    /// Uses case-sensitive matching so that wp_ and wP_ are treated as distinct prefixes.
    /// </summary>
    private static List<string> FindValidPrefixes(HashSet<string> tableDbNames)
    {
        var candidatePrefixes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var name in tableDbNames)
        {
            foreach (var sig in SignatureTables)
            {
                if (name.Length > sig.Length
                    && name.EndsWith(sig, StringComparison.OrdinalIgnoreCase)
                    && name[name.Length - sig.Length - 1] == '_')
                {
                    var prefix = name[..(name.Length - sig.Length)];
                    candidatePrefixes.Add(prefix);
                }
            }
        }

        // Validate: all signature tables must exist for this prefix (case-sensitive)
        return candidatePrefixes
            .Where(prefix => SignatureTables.All(
                sig => tableDbNames.Contains(prefix + sig)))
            .ToList();
    }

    /// <summary>
    /// The further sites of each WordPress network: <c>{prefix}{number}_</c> with posts and options,
    /// but no users table of its own, which would make it an installation of its own.
    /// </summary>
    private static IEnumerable<(string Prefix, string SharedPrefix)> FindNetworkSites(
        List<string> mainPrefixes, HashSet<string> tableDbNames)
    {
        const string posts = "_posts";
        foreach (var main in mainPrefixes)
        foreach (var name in tableDbNames)
        {
            if (name.Length <= main.Length + posts.Length
                || !name.StartsWith(main, StringComparison.Ordinal)
                || !name.EndsWith(posts, StringComparison.Ordinal)
                || !name[main.Length..^posts.Length].All(char.IsAsciiDigit))
                continue;
            var site = name[..^(posts.Length - 1)];
            if (tableDbNames.Contains(site + "options") && !tableDbNames.Contains(site + "users"))
                yield return (site, main);
        }
    }

    /// <summary>
    /// Merge case-variant prefixes that would produce conflicting GraphQL group names.
    /// For example, wp_ and wP_ both produce group name "wp" (case-insensitive),
    /// so they are merged under the prefix that matches the most tables.
    /// </summary>
    private static List<string> MergeCaseVariantPrefixes(List<string> prefixes, HashSet<string> tableDbNames)
    {
        if (prefixes.Count <= 1)
            return prefixes;

        // Group prefixes by their case-insensitive group name
        var groups = prefixes.GroupBy(p => GroupNameFromPrefix(p), StringComparer.OrdinalIgnoreCase);

        var merged = new List<string>();
        foreach (var group in groups)
        {
            var variants = group.ToList();
            if (variants.Count == 1)
            {
                merged.Add(variants[0]);
                continue;
            }

            // Pick the prefix with the most matching tables
            var best = variants
                .OrderByDescending(prefix => tableDbNames.Count(t => t.StartsWith(prefix, StringComparison.Ordinal)))
                .First();
            merged.Add(best);
        }

        return merged;
    }

    private static string GroupNameFromPrefix(string prefix) =>
        prefix.EndsWith('_') ? prefix[..^1] : prefix;

    /// <summary>
    /// The metadata keys for <paramref name="dbName"/>: <c>schema.name</c> for every schema that
    /// holds a table of that name, or the bare name for a table with no schema.
    /// </summary>
    internal static IEnumerable<string> TableMetadataKeys(ILookup<string, string> schemasByDbName, string dbName)
        => schemasByDbName[dbName].Distinct(StringComparer.Ordinal)
            .Select(schema => string.IsNullOrEmpty(schema) ? dbName : $"{schema}.{dbName}");

    /// <summary>
    /// The metadata keys for a column of <paramref name="tableDbName"/>, one per schema whose table
    /// has the column: same table name, possibly different columns.
    /// </summary>
    private static IEnumerable<string> ColumnMetadataKeys(IReadOnlyList<IDbTable> tables, string tableDbName, string columnName)
        => tables
            .Where(t => string.Equals(t.DbName, tableDbName, StringComparison.Ordinal)
                        && t.Columns.Any(c => string.Equals(c.ColumnName, columnName, StringComparison.OrdinalIgnoreCase)))
            .Select(t => string.IsNullOrEmpty(t.TableSchema)
                ? $"{tableDbName}.{columnName}"
                : $"{t.TableSchema}.{tableDbName}.{columnName}");
}
