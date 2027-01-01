using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Model
{
    public sealed class ColumnDto : ISchemaNames
    {
        public string TableCatalog { get; init; } = null!;
        public string TableSchema { get; init; } = null!;
        public string TableName { get; init; } = null!;
        public string ColumnName { get; init; } = null!;
        public string DbName => ColumnName;
        // Explicit backing fields only for the two members a copy may replace, so
        // CopyWith can clone every other member structurally (MemberwiseClone)
        // instead of hand-listing properties that drift when one is added.
        private string _graphQlName = null!;
        private MetadataDictionary _metadata = new();

        public string GraphQlName { get => _graphQlName; init => _graphQlName = value; }
        public string NormalizedName { get; init; } = null!;
        
        /// <summary>
        /// The detected prefix for this column, if any (e.g., "user_" for "user_id").
        /// Set during prefix detection phase.
        /// </summary>
        public string? DetectedPrefix { get; init; }
        
        /// <summary>
        /// The column name with the detected prefix stripped.
        /// Returns the original column name if no prefix was detected.
        /// </summary>
        public string NameWithoutPrefix => DetectedPrefix != null 
            ? ColumnPrefixDetector.StripPrefix(ColumnName, DetectedPrefix) 
            : ColumnName;
        
        /// <summary>
        /// Suggests a GraphQL name with prefix stripped for cleaner schema.
        /// </summary>
        public string SuggestStrippedGraphQlName(string? prefixToStrip = null)
        {
            var effectivePrefix = prefixToStrip ?? DetectedPrefix;
            if (effectivePrefix == null)
                return GraphQlName;
            
            var stripped = ColumnPrefixDetector.StripPrefix(ColumnName, effectivePrefix);
            return stripped.ToGraphQl("col");
        }
        
        public ColumnRef ColumnRef { get; init; } = null!;
        public string DataType { get; init; } = null!;
        /// <summary>
        /// Returns the effective data type, checking for metadata type override (e.g., "type: json"),
        /// then <see cref="NativeDataType"/>, then <see cref="DataType"/>.
        /// Use this instead of DataType for schema generation and type mapping.
        /// </summary>
        public string EffectiveDataType => GetMetadataValue(MetadataKeys.DataType.Type) ?? NativeDataType ?? DataType;

        /// <summary>
        /// The engine's own fuller spelling of the column type, set by a schema reader only where
        /// <see cref="DataType"/> is too coarse for the dialect's type mapper to type the column:
        /// MySQL's <c>tinyint(1)</c> (its BOOL), <c>int unsigned</c>, <c>bit(8)</c>. Null otherwise.
        /// <see cref="EffectiveDataType"/> prefers it, so type mapping sees it; SQL rendering keeps
        /// using <see cref="DataType"/>. Read from the optional <c>NATIVE_DATA_TYPE</c> column.
        /// </summary>
        public string? NativeDataType { get; init; }

        /// <summary>
        /// The quoted, schema-qualified name of a PostgreSQL user-defined column type (an enum, a
        /// domain over one, a composite), such as <c>"public"."order_side"</c>, read from
        /// <c>udt_schema</c>/<c>udt_name</c> when <see cref="DataType"/> is <c>USER-DEFINED</c>;
        /// and of an array whose element type has no built-in spelling (an extension type such as
        /// <c>citext</c>, an enum), such as <c>"public"."_citext"</c>, the array type's own name.
        /// Null for every other column and on every other engine.
        /// </summary>
        public string? UserDefinedTypeName { get; init; }

        /// <summary>
        /// The type a parameter written to or compared with this column is cast to:
        /// <see cref="UserDefinedTypeName"/> when there is one, so a text value reaches an enum
        /// column as that enum, otherwise <see cref="DataType"/>. Pass it wherever SQL renders a
        /// parameter for this column (<see cref="QueryModel.ISqlDialect.CastParameterReference"/>).
        /// </summary>
        public string ParameterDataType => UserDefinedTypeName ?? DataType;

        /// <summary>
        /// The values a native enum column accepts, in declaration order: a PostgreSQL enum type's
        /// labels (<c>pg_enum</c>, read as the optional <c>ENUM_VALUES</c> text array) or a MySQL
        /// <c>ENUM(...)</c> column's members (parsed from the optional <c>ENUM_COLUMN_TYPE</c>, the
        /// column's <c>COLUMN_TYPE</c>). Null for every other column. An <c>enum-values</c> rule on
        /// the column overrides it (<see cref="Modules.Validation.ValidationRules.ForColumn"/>).
        /// </summary>
        public IReadOnlyList<string>? NativeEnumValues { get; init; }

        /// <summary>
        /// The column's collation as the engine names it (<c>SQL_Latin1_General_CP1_CI_AS</c>,
        /// <c>utf8mb4_general_ci</c>), read from the optional <c>COLLATION_NAME</c> column. Null
        /// for a non-text column, a column on the database default where the engine reports none,
        /// and on SQLite. Text filters pass it to
        /// <see cref="QueryModel.ISqlDialect.PlanTextComparison"/>.
        /// </summary>
        public string? Collation { get; init; }

        /// <summary>
        /// Declared maximum length in characters (character types) or bytes (binary
        /// types), from INFORMATION_SCHEMA CHARACTER_MAXIMUM_LENGTH or the SQLite
        /// declared type. Null for unbounded (MAX/text/blob) and non-length types.
        /// </summary>
        public int? CharacterMaxLength { get; init; }

        /// <summary>
        /// What <see cref="CharacterMaxLength"/> counts for a text column, as the engine enforces
        /// it: code points (the default: MySQL, PostgreSQL, SQLite), or what a SQL Server reader
        /// reports in its optional <c>TEXT_LENGTH_UNIT</c> column (<c>utf16</c> for
        /// <c>nvarchar</c>, <c>utf8</c> for a <c>varchar</c> under a UTF-8 collation). Length
        /// validation measures values in this unit (<see cref="TextLength.Measure"/>).
        /// </summary>
        public TextLengthUnit TextLengthUnit { get; init; } = TextLengthUnit.CodePoints;

        /// <summary>
        /// True for a SQL Server <c>varchar(max)</c>, <c>nvarchar(max)</c> or <c>varbinary(max)</c>
        /// column. The catalog reports such a column's type as the bare <c>varchar</c> /
        /// <c>nvarchar</c> / <c>varbinary</c> with a length of -1, which
        /// <see cref="CharacterMaxLength"/> keeps as null (no bound), so without this flag the MAX
        /// is lost and the column reads like a short one.
        /// </summary>
        public bool IsMaxLength { get; init; }

        /// <summary>
        /// The column type as it was declared, as far as the type mappers and clients need it:
        /// <see cref="DataType"/>, with <c>(max)</c> appended for an <see cref="IsMaxLength"/>
        /// column (<c>varbinary(max)</c>). Pass it wherever a decision depends on the column being
        /// a MAX type, such as <see cref="ITypeMapper.IsLargeValue"/>.
        /// </summary>
        public string DeclaredDataType => IsMaxLength && !DataType.Contains('(') ? $"{DataType}(max)" : DataType;

        /// <summary>
        /// Declared precision for exact numeric types (decimal/numeric), from
        /// INFORMATION_SCHEMA NUMERIC_PRECISION or the SQLite declared type. Null
        /// for non-numeric columns. Deliberately not captured for approximate or
        /// integer types, whose "precision" is a storage fact, not a write bound.
        /// </summary>
        public int? NumericPrecision { get; init; }

        /// <summary>Declared scale paired with <see cref="NumericPrecision"/>.</summary>
        public int? NumericScale { get; init; }

        public bool IsNullable { get; init; }

        /// <summary>
        /// True for a MySQL date column whose declared default is the zero date
        /// (<c>'0000-00-00 00:00:00'</c>), so its rows hold that value where there is no date. Such
        /// a cell reads as null, even when the column is NOT NULL. Read from the optional
        /// <c>ZERO_DATE_DEFAULT</c> column.
        /// </summary>
        public bool MayHoldZeroDate { get; init; }

        /// <summary>
        /// Whether a read of this column can return null: it is nullable, or it may hold a zero
        /// date. Describes a value read; <see cref="IsNullable"/> says whether null can be written.
        /// </summary>
        public bool ReadsNull => IsNullable || MayHoldZeroDate;

        public int OrdinalPosition { get; init; }
        public bool IsIdentity { get; init; } = false;
        /// <summary>
        /// The database computes this column's value (SQL Server computed column,
        /// Postgres/MySQL/SQLite generated column). It is never a write input.
        /// </summary>
        public bool IsComputed { get; init; } = false;
        /// <summary>
        /// The database supplies a value when an INSERT omits this column: a
        /// declared DEFAULT, a Postgres identity, a MySQL auto-increment or
        /// DEFAULT_GENERATED, or a SQL Server rowversion. A NOT NULL column with a
        /// default is optional in the insert input type.
        /// </summary>
        public bool HasDefault { get; init; } = false;

        /// <summary>
        /// True when an INSERT must carry a client value for this column: it is NOT
        /// NULL and the database cannot fill it (no default, not identity, not
        /// computed). The one column-level requiredness rule, read by both the GraphQL
        /// insert input (<c>TableSchemaGenerator.GetMutationParameterType</c>) and the
        /// form/meta hint (<c>ValidationRules.RequiredImplied</c>) so they cannot
        /// drift. Metadata overlays (auto-populate, tenant pinning, write grants) are
        /// applied by each caller on top.
        /// </summary>
        public bool RequiresInsertValue => !IsNullable && !HasDefault && !IsIdentity && !IsComputed;
        public bool IsPrimaryKey { get; init; } = false;
        public bool IsUnique { get; init; } = false;
        public IDictionary<string, object?> Metadata { get => _metadata; init => _metadata = MetadataDictionary.ShareOrCopy(value); }
        public string? GetMetadataValue(string property) => Metadata.TryGetValue(property, out var v) ? v?.ToString() : null;
        public bool GetMetadataBool(string property, bool defaultValue) => Utils.MetadataSwitch.Parse(GetMetadataValue(property), defaultValue);
        public bool CompareMetadata(string property, string value)
        {
            if (!Metadata.TryGetValue(property, out var v)) return false;
            return string.Equals(v?.ToString(), value, StringComparison.InvariantCultureIgnoreCase);
        }

        public override string ToString()
        {
            return $"[{TableSchema}].[{TableName}].[{ColumnName}]({DataType} {(IsNullable ? "NULL" : "NOT NULL")}){{{(IsIdentity ? "id " : "")}{(IsPrimaryKey ? "PK " : "")}{(IsUnique ? "UQ " : "")}{(IsComputed ? "computed " : "")}{(HasDefault ? "default " : "")}}}";
        }

        public static ColumnDto FromReader(IDataReader reader, Dictionary<ColumnRef, List<ColumnConstraintDto>> constraints)
        {
            string catalog = (string)reader["TABLE_CATALOG"];
            string schema = (string)reader["TABLE_SCHEMA"];
            string table = (string)reader["TABLE_NAME"];
            string column = (string)reader["COLUMN_NAME"];
            var columnRef = new ColumnRef(catalog, schema, table, column);
            var isPrimary = constraints.TryGetValue(columnRef, out var con) && con.Any(c => c.ConstraintType == "PRIMARY KEY");
            var graphQlName = column.ToGraphQl("col");
            var dataType = ResolveDataType(reader);

            return new ColumnDto
            {
                TableCatalog = catalog,
                TableSchema = schema,
                TableName = table,
                ColumnName = column,
                GraphQlName = graphQlName,
                NormalizedName = NormalizeColumn(column),
                ColumnRef = columnRef,
                DataType = dataType,
                NativeDataType = HasColumn(reader, "NATIVE_DATA_TYPE") && !reader.IsDBNull(reader.GetOrdinal("NATIVE_DATA_TYPE"))
                    ? (string)reader["NATIVE_DATA_TYPE"] : null,
                UserDefinedTypeName = ResolveUserDefinedTypeName(reader, dataType),
                NativeEnumValues = ReadNativeEnumValues(reader),
                Collation = ReadOptionalString(reader, "COLLATION_NAME"),
                TextLengthUnit = TextLength.Parse(ReadOptionalString(reader, "TEXT_LENGTH_UNIT")),
                // INFORMATION_SCHEMA facts the readers already select. SQL Server
                // reports -1 for MAX types and MySQL reports lengths beyond
                // int.MaxValue for LONGTEXT/LONGBLOB; both mean "unbounded" → null.
                CharacterMaxLength = ReadBoundedInt(reader, "CHARACTER_MAXIMUM_LENGTH", minimum: 1),
                IsMaxLength = ReportsMaxLength(reader),
                NumericPrecision = IsExactNumeric((string)reader["DATA_TYPE"])
                    ? ReadBoundedInt(reader, "NUMERIC_PRECISION", minimum: 1) : null,
                // Scale 0 is a real declaration (DECIMAL(10,0) stores whole numbers).
                NumericScale = IsExactNumeric((string)reader["DATA_TYPE"])
                    ? ReadBoundedInt(reader, "NUMERIC_SCALE", minimum: 0) : null,
                IsNullable = ((string)reader["IS_NULLABLE"]) == "YES",
                MayHoldZeroDate = ReadOptionalString(reader, "ZERO_DATE_DEFAULT") == "1",
                OrdinalPosition = Convert.ToInt32(reader["ORDINAL_POSITION"]),
                IsIdentity = Convert.ToInt32(reader["IS_IDENTITY"]) == 1,
                // Each reader derives these two flags in SQL from its own
                // catalog (see its columns query); both columns are required.
                IsComputed = Convert.ToInt32(reader["IS_COMPUTED"]) == 1,
                HasDefault = Convert.ToInt32(reader["HAS_DEFAULT"]) == 1,
                IsPrimaryKey = isPrimary,
                IsUnique = constraints.TryGetValue(columnRef, out var uniqueCons) && uniqueCons.Any(c => c.ConstraintType == "UNIQUE"),
            };
        }

        private static string ResolveDataType(IDataReader reader)
        {
            var dataType = (string)reader["DATA_TYPE"];
            if (!string.Equals(dataType, "ARRAY", StringComparison.OrdinalIgnoreCase)
                || !HasColumn(reader, "UDT_NAME") || reader.IsDBNull(reader.GetOrdinal("UDT_NAME")))
                return dataType;

            var udtName = reader["UDT_NAME"]?.ToString();
            if (udtName is not { Length: > 1 } || udtName[0] != '_')
                return dataType;

            return udtName[1..].ToLowerInvariant() switch
            {
                "text" => "text[]",
                "int2" => "smallint[]",
                "int4" => "integer[]",
                "int8" => "bigint[]",
                "bool" => "boolean[]",
                "float4" => "real[]",
                "float8" => "double precision[]",
                "numeric" => "numeric[]",
                "uuid" => "uuid[]",
                _ => dataType,
            };
        }

        // PostgreSQL's information_schema reports an enum (or other user-defined) column as
        // data_type 'USER-DEFINED'; its real type is udt_schema.udt_name. Quoted here, once, so the
        // dialect can cast to it. An array whose element ResolveDataType does not name (an extension
        // type such as citext, an enum, a domain) is data_type 'ARRAY' and udt_name the array type
        // itself (_citext), which PostgreSQL accepts as a cast target, so it is named the same way:
        // a text literal such as {a,b} then reaches the column as the column's own array type.
        private static string? ResolveUserDefinedTypeName(IDataReader reader, string resolvedDataType)
        {
            var dataType = (string)reader["DATA_TYPE"];
            var isUnresolvedArray = string.Equals(dataType, "ARRAY", StringComparison.OrdinalIgnoreCase)
                && string.Equals(resolvedDataType, dataType, StringComparison.Ordinal);
            if ((!isUnresolvedArray && !string.Equals(dataType, "USER-DEFINED", StringComparison.OrdinalIgnoreCase))
                || !HasColumn(reader, "UDT_SCHEMA") || !HasColumn(reader, "UDT_NAME")
                || reader.IsDBNull(reader.GetOrdinal("UDT_SCHEMA")) || reader.IsDBNull(reader.GetOrdinal("UDT_NAME")))
                return null;
            static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
            return $"{Quote((string)reader["UDT_SCHEMA"])}.{Quote((string)reader["UDT_NAME"])}";
        }

        private static IReadOnlyList<string>? ReadNativeEnumValues(IDataReader reader)
        {
            if (HasColumn(reader, "ENUM_VALUES") && !reader.IsDBNull(reader.GetOrdinal("ENUM_VALUES"))
                && reader["ENUM_VALUES"] is System.Collections.IEnumerable labels and not string)
            {
                var values = labels.Cast<object?>().Select(v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToArray();
                return values.Length > 0 ? values : null;
            }
            return ParseEnumColumnType(ReadOptionalString(reader, "ENUM_COLUMN_TYPE"));
        }

        /// <summary>
        /// The members of a MySQL/MariaDB <c>enum('a','b')</c> column type, as the catalog prints
        /// it in <c>COLUMN_TYPE</c>: each member single-quoted, a quote inside one doubled
        /// (<c>'it''s'</c>) and a backslash escaping the next character (<c>\\</c> for a backslash,
        /// <c>\n</c> for a newline). Null for anything that is not an enum type, or that does not parse.
        /// </summary>
        public static IReadOnlyList<string>? ParseEnumColumnType(string? columnType)
        {
            if (columnType is null)
                return null;
            var text = columnType.Trim();
            if (!text.StartsWith("enum(", StringComparison.OrdinalIgnoreCase) || !text.EndsWith(')'))
                return null;
            var body = text[5..^1];
            var values = new List<string>();
            var i = 0;
            while (i < body.Length)
            {
                if (body[i] != '\'')
                    return null;
                i++;
                var value = new System.Text.StringBuilder();
                while (true)
                {
                    if (i >= body.Length)
                        return null;
                    if (body[i] == '\'')
                    {
                        if (i + 1 < body.Length && body[i + 1] == '\'')
                        {
                            value.Append('\'');
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    if (body[i] == '\\')
                    {
                        // The server escapes as append_unescaped does: \\ \0 \n \r \Z.
                        if (i + 1 >= body.Length)
                            return null;
                        value.Append(body[i + 1] switch
                        {
                            '0' => '\0',
                            'n' => '\n',
                            'r' => '\r',
                            'Z' => '\x1A',
                            var other => other,
                        });
                        i += 2;
                        continue;
                    }
                    value.Append(body[i]);
                    i++;
                }
                values.Add(value.ToString());
                if (i == body.Length)
                    break;
                if (body[i] != ',')
                    return null;
                i++;
            }
            return values.Count > 0 ? values : null;
        }

        private static string? ReadOptionalString(IDataReader reader, string name)
        {
            for (var i = 0; i < reader.FieldCount; i++)
                if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase))
                    return reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
            return null;
        }

        private static bool HasColumn(IDataReader reader, string name)
        {
            for (var i = 0; i < reader.FieldCount; i++)
                if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>
        /// Exact numeric types whose declared precision/scale bound what a write may
        /// hold. Approximate (float/real/double) and integer types also report a
        /// NUMERIC_PRECISION in INFORMATION_SCHEMA, but there it describes storage,
        /// not a declarable bound, so it is deliberately not captured.
        /// </summary>
        public static bool IsExactNumeric(string dataType)
        {
            var normalized = StringNormalizer.NormalizeType(dataType);
            var paren = normalized.IndexOf('(');
            if (paren >= 0)
                normalized = normalized[..paren].TrimEnd();
            return normalized is "decimal" or "numeric" or "dec" or "money" or "smallmoney";
        }

        /// <summary>
        /// SQL Server reports -1 as the length of a MAX type (and of xml, which takes no length).
        /// Only the types that are declared with <c>(max)</c> count.
        /// </summary>
        private static bool ReportsMaxLength(IDataReader reader)
        {
            var ordinal = reader.GetOrdinal("CHARACTER_MAXIMUM_LENGTH");
            if (reader.IsDBNull(ordinal) || Convert.ToInt64(reader.GetValue(ordinal)) != -1)
                return false;
            return StringNormalizer.NormalizeType((string)reader["DATA_TYPE"]) is "varchar" or "nvarchar" or "varbinary";
        }

        private static int? ReadBoundedInt(IDataReader reader, string columnName, int minimum)
        {
            var ordinal = reader.GetOrdinal(columnName);
            if (reader.IsDBNull(ordinal))
                return null;
            var raw = Convert.ToInt64(reader.GetValue(ordinal));
            // SQL Server reports -1 for MAX types; MySQL reports LONGTEXT/LONGBLOB
            // lengths beyond int.MaxValue. Both mean "no declared bound".
            if (raw < minimum || raw > int.MaxValue)
                return null;
            return (int)raw;
        }

        /// <summary>
        /// Creates a copy of this ColumnDto with a new GraphQL name.
        /// Used for deduplicating GraphQL names within a table; the copy shares
        /// this column's metadata dictionary.
        /// </summary>
        public ColumnDto WithGraphQlName(string newGraphQlName) => CopyWith(newGraphQlName, _metadata);

        /// <summary>
        /// Copy for one model build: every member is preserved and the metadata
        /// dictionary is a fresh copy, because <c>DbModel.FromTables</c> applies
        /// metadata to its input in place and each build must own its state.
        /// </summary>
        internal ColumnDto CloneForBuild() => CopyWith(GraphQlName, MetadataDictionary.CopyOf(_metadata));

        /// <summary>
        /// The one column copy routine. Structural, so a member added to this
        /// type is carried by every copy without a second property list to update.
        /// </summary>
        private ColumnDto CopyWith(string graphQlName, MetadataDictionary metadata)
        {
            var copy = (ColumnDto)MemberwiseClone();
            copy._graphQlName = graphQlName;
            copy._metadata = metadata;
            return copy;
        }

        /// <summary>
        /// Makes GraphQL names unique within a collection of columns by appending numeric suffixes to duplicates.
        /// Returns a new list with deduplicated column DTOs.
        /// </summary>
        public static List<ColumnDto> DeduplicateGraphQlNames(IEnumerable<ColumnDto> columns)
        {
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var result = new List<ColumnDto>();
            
            foreach (var column in columns)
            {
                var baseName = column.GraphQlName;
                if (seen.TryGetValue(baseName, out var count))
                {
                    count++;
                    seen[baseName] = count;
                    result.Add(column.WithGraphQlName($"{baseName}_{count}"));
                }
                else
                {
                    seen[baseName] = 0;
                    result.Add(column);
                }
            }
            
            return result;
        }

        internal static string NormalizeColumn(string column)
        {
            if (string.Equals("id", column, StringComparison.InvariantCultureIgnoreCase))
                return "id";
            if (column.EndsWith("id", StringComparison.InvariantCultureIgnoreCase))
            {
                var tableName = column.Substring(0, column.Length - 2).TrimEnd('_', '-');
                return DbModel.Pluralizer.Singularize(tableName);
            }
            return column;
        }
    }
}
