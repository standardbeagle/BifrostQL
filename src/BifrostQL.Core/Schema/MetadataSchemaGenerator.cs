using System.Text;

namespace BifrostQL.Core.Schema;

/// <summary>
/// Generates GraphQL schema types for database metadata introspection.
/// </summary>
public static class MetadataSchemaGenerator
{
    /// <summary>
    /// Generates all metadata-related schema types.
    /// </summary>
    public static string Generate()
    {
        var sb = new StringBuilder();

        sb.AppendLine("type dbTableSchema {");
        sb.AppendLine("\tschema: String!");
        sb.AppendLine("\tdbName: String!");
        sb.AppendLine("\tgraphQlName: String!");
        sb.AppendLine("\tprimaryKeys: [String!]");
        sb.AppendLine("\tlabelColumn: String!");
        sb.AppendLine("\tisEditable: Boolean!");
        // Per-caller actions resolved via PolicyEvaluator.CanAct (S3). isEditable only
        // means "the table has a key" — authorization lives here.
        sb.AppendLine("\t\"Actions the caller may perform on this table: resolved per caller from its policy, without the writes the database login holds no grant for.\"\n\tallowedActions: [String!]!");
        sb.AppendLine("\t\"Raw metadata pairs. Admin callers get every pair; other callers get only the display-format, display-format-preview and title pairs, when configured, and the concurrency-token pair when they may read the column it names.\"\n\tmetadata: [dbMetadataSchema!]!");
        sb.AppendLine("\tmultiJoins: [dbJoinSchema!]!");
        sb.AppendLine("\tsingleJoins: [dbJoinSchema!]!");
        sb.AppendLine("\tmanyToManyJoins: [dbManyToManyJoinSchema!]!");
        sb.AppendLine("\tcolumns: [dbColumnSchema!]!");
        sb.AppendLine("\tindexes: [dbIndexSchema!]!");
        sb.AppendLine("}");

        // Access-path metadata: lets a client choose a sort an index can serve
        // (leading column first). On big tables an unindexed ORDER BY re-sorts
        // the whole table per page; the leading column of any index pages in
        // milliseconds.
        sb.AppendLine("type dbIndexSchema {");
        sb.AppendLine("\tname: String!");
        sb.AppendLine("\tisUnique: Boolean!");
        sb.AppendLine("\tisClustered: Boolean!");
        sb.AppendLine("\tisPrimaryKey: Boolean!");
        sb.AppendLine("\tcolumns: [String!]!");
        sb.AppendLine("}");

        sb.AppendLine("type dbManyToManyJoinSchema {");
        sb.AppendLine("\tname: String!");
        sb.AppendLine("\ttargetTable: String!");
        sb.AppendLine("\tjunctionTable: String!");
        sb.AppendLine("\tjunctionTargetField: String!");
        sb.AppendLine("\tsourceColumnNames: [String!]!");
        sb.AppendLine("\tjunctionSourceColumnNames: [String!]!");
        sb.AppendLine("\tjunctionTargetColumnNames: [String!]!");
        sb.AppendLine("\ttargetColumnNames: [String!]!");
        sb.AppendLine("\thasPayload: Boolean!");
        sb.AppendLine("}");

        sb.AppendLine("type dbJoinSchema {");
        sb.AppendLine("\tname: String!");
        sb.AppendLine("\tfieldName: String!");
        sb.AppendLine("\tsourceColumnNames: [String!]!");
        sb.AppendLine("\tdestinationTable: String!");
        sb.AppendLine("\tdestinationColumnNames: [String!]!");
        // Provenance is deliberately part of the introspection contract: UI
        // consumers must not guess whether a link was inferred by naming.
        sb.AppendLine("\trelationshipKind: String!");
        // What deleting a parent row does to the child rows, from the database's own key:
        // the editor's delete confirm says "will be deleted" / "will be unlinked" / "refused".
        sb.AppendLine("\t\"The foreign key's ON DELETE rule: CASCADE, SET NULL, SET DEFAULT, RESTRICT or NO ACTION. Null for a link that is not a database foreign key, or when the database did not report the rule.\"\n\tonDelete: String");
        sb.AppendLine("\t\"Always an empty list: a join carries no metadata pairs.\"\n\tmetadata: [dbMetadataSchema!]!");
        // Polymorphic child links (e.g. a shared notes table joined via a
        // discriminator). Null on ordinary joins.
        sb.AppendLine("\tisPolymorphic: Boolean");
        sb.AppendLine("\tpolymorphicTypeColumn: String");
        sb.AppendLine("\tpolymorphicTypeValue: String");
        sb.AppendLine("}");

        sb.AppendLine("type dbColumnSchema {");
        sb.AppendLine("\tdbName: String!");
        sb.AppendLine("\tgraphQlName: String!");
        sb.AppendLine("\t\"False when the caller may not read this column's values. A masked column is readable:false yet stays selectable — the selection succeeds with the value nulled.\"\n\treadable: Boolean!");
        sb.AppendLine("\t\"False when the caller may not write this column (write-requires or write-deny).\"\n\twritable: Boolean!");
        sb.AppendLine("\tparamType: String!");
        sb.AppendLine("\tdbType: String!");
        sb.AppendLine("\tisNullable: Boolean!");
        sb.AppendLine("\tisReadOnly: Boolean!");
        sb.AppendLine("\tisPrimaryKey: Boolean!");
        sb.AppendLine("\tisUnique: Boolean!");
        sb.AppendLine("\tisIdentity: Boolean!");
        sb.AppendLine("\tisCreatedOnColumn: Boolean!");
        sb.AppendLine("\tisCreatedByColumn: Boolean!");
        sb.AppendLine("\tisUpdatedOnColumn: Boolean!");
        sb.AppendLine("\tisUpdatedByColumn: Boolean!");
        sb.AppendLine("\tisDeletedOnColumn: Boolean!");
        sb.AppendLine("\tisDeletedColumn: Boolean!");
        // Dialect-decided LOB semantics: true when the value may be arbitrarily large
        // (fetch on demand). Postgres text / SQLite TEXT are ordinary strings -> false.
        sb.AppendLine("\tisLargeValue: Boolean!");
        sb.AppendLine("\t\"True when <table>Aggregate(groupByGrain:) can bucket this column by year, quarter, month, week, day or hour.\"\n\tsupportsDateGrain: Boolean!");
        sb.AppendLine("\tmaxLength: Int");
        sb.AppendLine("\tminLength: Int");
        sb.AppendLine("\t\"What maxLength and minLength count, as the database enforces the column's length: codePoints (MySQL, PostgreSQL, SQLite: characters), utf16CodeUnits (SQL Server nvarchar: a character outside the Basic Multilingual Plane, such as an emoji, counts two) or utf8Bytes (SQL Server varchar under a UTF-8 collation). Server validation counts a value the same way.\"\n\tlengthUnit: String!");
        // min/max/step are strings: bounds may be numeric ("0.01") or dates ("2020-01-01")
        sb.AppendLine("\tmin: String");
        sb.AppendLine("\tmax: String");
        sb.AppendLine("\tstep: String");
        sb.AppendLine("\trequired: Boolean!");
        sb.AppendLine("\tprecision: Float");
        sb.AppendLine("\tscale: Float");
        sb.AppendLine("\tpattern: String");
        sb.AppendLine("\tpatternMessage: String");
        sb.AppendLine("\tinputType: String");
        sb.AppendLine("\tdefaultValue: String");
        sb.AppendLine("\tenumValues: [String!]");
        sb.AppendLine("\tenumLabels: [String!]");
        sb.AppendLine("\t\"A file column's upload limits, as _fileUpload enforces them; null when the column is not a file column.\"\n\tfile: dbFileColumnSchema");
        sb.AppendLine("\t\"Raw metadata pairs. Admin callers get every pair; other callers get only the display-format, display-format-preview and label pairs, when configured.\"\n\tmetadata: [dbMetadataSchema!]!");
        sb.AppendLine("}");

        sb.AppendLine("type dbMetadataSchema { key: String! value: String! }");
        sb.AppendLine("\"The limits an upload to a file column is held to.\"");
        sb.AppendLine("type dbFileColumnSchema {");
        sb.AppendLine("\t\"Largest upload accepted, in bytes: the smaller of the column's maxSize and its storage bucket's.\"\n\tmaxSize: Float!");
        sb.AppendLine("\t\"Content types an upload may carry (image/png, image/*): the column's accept, else the bucket's allowedMimeTypes. Null accepts any type.\"\n\taccept: [String!]");
        sb.AppendLine("}");

        sb.AppendLine("enum AggregateOperations {");
        // None is the query model's "not an aggregate" marker, not an operation a client can ask for.
        sb.AppendLine(string.Join(',', Enum.GetNames(typeof(AggregateOperationType))
            .Where(name => name != nameof(AggregateOperationType.None))));
        sb.AppendLine("}");

        return sb.ToString();
    }
}
