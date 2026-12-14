using BifrostQL.Core.QueryModel;
using BifrostQL.Ngsql;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.QueryModel;

public sealed class PostgresDialectTest
{
    private readonly PostgresDialect _sut = PostgresDialect.Instance;

    #region Instance Tests

    [Fact]
    public void Instance_ReturnsSingletonInstance()
    {
        // Act
        var first = PostgresDialect.Instance;
        var second = PostgresDialect.Instance;

        // Assert
        first.Should().BeSameAs(second);
    }

    [Fact]
    public void Instance_ImplementsISqlDialect()
    {
        // Assert
        _sut.Should().BeAssignableTo<ISqlDialect>();
    }

    #endregion

    #region TextCast Tests

    [Fact]
    public void RequiresTextCast_UserDefinedType_ReturnsTrue()
    {
        // Apache AGE columns report data_type 'USER-DEFINED' (graphid, agtype);
        // Npgsql cannot materialize them as object, so they must be cast to text.
        _sut.RequiresTextCast("USER-DEFINED").Should().BeTrue();
        _sut.RequiresTextCast("user-defined").Should().BeTrue();
    }

    [Fact]
    public void RequiresTextCast_TemporalTypes_ReturnsTrue()
    {
        _sut.RequiresTextCast("date").Should().BeTrue();
        _sut.RequiresTextCast("time with time zone").Should().BeTrue();
        _sut.RequiresTextCast("timestamp without time zone").Should().BeTrue();
        _sut.RequiresTextCast("timestamptz").Should().BeTrue();
        _sut.RequiresTextCast("interval").Should().BeTrue();
    }

    [Theory]
    [InlineData("uuid")]
    [InlineData("inet")]
    [InlineData("macaddr")]
    [InlineData("bit")]
    [InlineData("tsvector")]
    public void RequiresTextCast_GraphQlStringWithNonStringProviderTypes_ReturnsTrue(string dataType)
    {
        _sut.RequiresTextCast(dataType, "String").Should().BeTrue();
    }

    [Fact]
    public void RequiresTextCast_Bytea_ReturnsFalse_SoItReadsAsItsBytes()
    {
        // The reader writes a byte[] as base64, like every engine's binary column; the text
        // cast read PostgreSQL's \x hex instead.
        _sut.RequiresTextCast("bytea", "String").Should().BeFalse();
        _sut.RequiresTextCast("bytea").Should().BeFalse();
    }

    [Fact]
    public void RequiresTextCast_KnownType_ReturnsFalse()
    {
        _sut.RequiresTextCast("text").Should().BeFalse();
        _sut.RequiresTextCast("varchar").Should().BeFalse();
        _sut.RequiresTextCast("integer").Should().BeFalse();
        _sut.RequiresTextCast("jsonb").Should().BeFalse();
    }

    // X-22: a citext column reaches a filter by its catalog type name. Cast to text, its
    // `_contains` compared case-sensitively ("desig" missed "Designer"); uncast, the pattern
    // compares as the column does. An enum's catalog name still casts.
    [Theory]
    [InlineData("\"public\".\"citext\"")]
    [InlineData("\"extensions\".\"citext\"")]
    [InlineData("citext")]
    public void RequiresTextCast_CitextByAnyName_ReturnsFalse(string dataType)
    {
        _sut.RequiresTextCast(dataType).Should().BeFalse();
        _sut.RequiresTextCast(dataType, "String").Should().BeFalse();
    }

    // Only citext is uncast by its catalog name: a user type merely named like another engine's
    // character type (clob, sysname, nvarchar) has no LIKE, and an escaped quote inside a name is
    // part of that name, not a schema separator.
    [Theory]
    [InlineData("\"public\".\"clob\"")]
    [InlineData("\"public\".\"sysname\"")]
    [InlineData("\"public\".\"nvarchar\"")]
    [InlineData("\"public\".\"longtext\"")]
    [InlineData("\"public\".\"x\"\".\"\"citext\"")]
    [InlineData("\"public\".\"CITEXT\"")]
    public void RequiresTextCast_AUserTypeThatIsNotCitext_ReturnsTrue(string dataType)
    {
        _sut.RequiresTextCast(dataType, "String").Should().BeTrue();
    }

    [Fact]
    public void RequiresTextCast_AnEnumsCatalogName_StillReturnsTrue()
    {
        _sut.RequiresTextCast("\"public\".\"mood\"", "String").Should().BeTrue();
        _sut.RequiresTextCast("\"trading\".\"Order Side\"", "String").Should().BeTrue();
    }

    [Fact]
    public void TextCast_WrapsExpressionInFormatOutputFunction()
    {
        // format('%s', ...) — not ::text — so non-scalar agtype (map/list) serializes
        // without raising "agtype argument must resolve to a scalar value".
        _sut.TextCast("\"properties\"").Should().Be("CASE WHEN \"properties\" IS NULL THEN NULL ELSE format('%s', \"properties\") END");
    }

    [Fact]
    public void TextCast_TemporalType_UsesJsonTextExtraction()
    {
        _sut.TextCast("\"started_at\"", "timestamptz").Should().Be("to_jsonb(\"started_at\") #>> '{}'");
    }

    #endregion

    #region EscapeIdentifier Tests

    [Fact]
    public void EscapeIdentifier_WrapsInDoubleQuotes()
    {
        // Arrange
        const string identifier = "TableName";

        // Act
        var result = _sut.EscapeIdentifier(identifier);

        // Assert
        result.Should().Be("\"TableName\"");
    }

    [Fact]
    public void EscapeIdentifier_WithColumnName_WrapsCorrectly()
    {
        // Arrange
        const string identifier = "ColumnName";

        // Act
        var result = _sut.EscapeIdentifier(identifier);

        // Assert
        result.Should().Be("\"ColumnName\"");
    }

    [Fact]
    public void EscapeIdentifier_WithSpaces_PreservesSpaces()
    {
        // Arrange
        const string identifier = "Table Name";

        // Act
        var result = _sut.EscapeIdentifier(identifier);

        // Assert
        result.Should().Be("\"Table Name\"");
    }

    [Fact]
    public void EscapeIdentifier_WithSpecialCharacters_PreservesCharacters()
    {
        // Arrange
        const string identifier = "Table-Name_123";

        // Act
        var result = _sut.EscapeIdentifier(identifier);

        // Assert
        result.Should().Be("\"Table-Name_123\"");
    }

    [Fact]
    public void EscapeIdentifier_WithReservedWord_WrapsCorrectly()
    {
        // Arrange
        const string identifier = "SELECT";

        // Act
        var result = _sut.EscapeIdentifier(identifier);

        // Assert
        result.Should().Be("\"SELECT\"");
    }

    [Fact]
    public void EscapeIdentifier_WithEmptyString_ReturnsEmptyQuotes()
    {
        // Arrange
        const string identifier = "";

        // Act
        var result = _sut.EscapeIdentifier(identifier);

        // Assert
        result.Should().Be("\"\"");
    }

    #endregion

    #region TableReference Tests

    [Fact]
    public void TableReference_WithSchemaAndTable_ReturnsSchemaQualifiedName()
    {
        // Arrange
        const string schema = "public";
        const string table = "Users";

        // Act
        var result = _sut.TableReference(schema, table);

        // Assert
        result.Should().Be("\"public\".\"Users\"");
    }

    [Fact]
    public void TableReference_WithNullSchema_ReturnsTableOnly()
    {
        // Arrange
        const string table = "Users";

        // Act
        var result = _sut.TableReference(null, table);

        // Assert
        result.Should().Be("\"Users\"");
    }

    [Fact]
    public void TableReference_WithEmptySchema_ReturnsTableOnly()
    {
        // Arrange
        const string table = "Users";

        // Act
        var result = _sut.TableReference("", table);

        // Assert
        result.Should().Be("\"Users\"");
    }

    [Fact]
    public void TableReference_WithWhitespaceSchema_ReturnsTableOnly()
    {
        // Arrange
        const string table = "Users";

        // Act
        var result = _sut.TableReference("   ", table);

        // Assert
        result.Should().Be("\"Users\"");
    }

    [Fact]
    public void TableReference_WithCustomSchema_ReturnsCorrectFormat()
    {
        // Arrange
        const string schema = "sales";
        const string table = "Orders";

        // Act
        var result = _sut.TableReference(schema, table);

        // Assert
        result.Should().Be("\"sales\".\"Orders\"");
    }

    #endregion

    #region Pagination Tests

    [Fact]
    public void Pagination_WithNoSortColumns_OmitsOrderBy()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, 0, 10);

        // Assert
        result.Should().NotContain("ORDER BY");
    }

    [Fact]
    public void Pagination_WithEmptySortColumns_OmitsOrderBy()
    {
        // Arrange & Act
        var result = _sut.Pagination(Array.Empty<string>(), 0, 10);

        // Assert
        result.Should().NotContain("ORDER BY");
    }

    [Fact]
    public void Pagination_WithSingleSortColumn_UsesColumn()
    {
        // Arrange
        var sortColumns = new[] { "\"Name\" ASC" };

        // Act
        var result = _sut.Pagination(sortColumns, 0, 10);

        // Assert
        result.Should().Contain("ORDER BY \"Name\" ASC");
    }

    [Fact]
    public void Pagination_WithMultipleSortColumns_JoinsWithComma()
    {
        // Arrange
        var sortColumns = new[] { "\"Name\" ASC", "\"Age\" DESC" };

        // Act
        var result = _sut.Pagination(sortColumns, 0, 10);

        // Assert
        result.Should().Contain("ORDER BY \"Name\" ASC, \"Age\" DESC");
    }

    [Fact]
    public void Pagination_WithZeroOffset_OmitsOffsetClause()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, 0, 10);

        // Assert
        result.Should().NotContain("OFFSET");
    }

    [Fact]
    public void Pagination_WithNullOffset_OmitsOffsetClause()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, null, 10);

        // Assert
        result.Should().NotContain("OFFSET");
    }

    [Fact]
    public void Pagination_WithOffset_UsesOffset()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, 50, 10);

        // Assert
        result.Should().Contain("OFFSET 50");
    }

    [Fact]
    public void Pagination_WithLimit_UsesLimitClause()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, 0, 25);

        // Assert
        result.Should().Contain("LIMIT 25");
    }

    [Fact]
    public void Pagination_WithNullLimit_DefaultsTo100()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, 0, null);

        // Assert
        result.Should().Contain("LIMIT 100");
    }

    [Fact]
    public void Pagination_WithLimitMinusOne_NoLimitClause()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, 0, -1);

        // Assert
        result.Should().NotContain("LIMIT");
    }

    [Fact]
    public void Pagination_NoLimitWithOffset_EmitsValidOffset()
    {
        // PostgreSQL accepts a bare OFFSET, but the shared sentinel also emits an
        // effectively-unlimited LIMIT within bigint range — a harmless superset
        // that keeps the cross-dialect output uniform and valid.
        var result = _sut.Pagination(null, 25, -1);

        result.Should().Contain("OFFSET 25");
        result.IndexOf("LIMIT", StringComparison.Ordinal)
            .Should().BeLessThan(result.IndexOf("OFFSET", StringComparison.Ordinal));
    }

    [Fact]
    public void Pagination_FullExample_GeneratesCorrectSql()
    {
        // Arrange
        var sortColumns = new[] { "\"CreatedAt\" DESC", "\"Id\" ASC" };

        // Act
        var result = _sut.Pagination(sortColumns, 20, 10);

        // Assert
        result.Should().Be(" ORDER BY \"CreatedAt\" DESC, \"Id\" ASC LIMIT 10 OFFSET 20");
    }

    [Fact]
    public void Pagination_WithLargeOffset_HandlesCorrectly()
    {
        // Arrange & Act
        var result = _sut.Pagination(null, 1000000, 50);

        // Assert
        result.Should().Contain("OFFSET 1000000");
        result.Should().Contain("LIMIT 50");
    }

    [Fact]
    public void Pagination_LimitBeforeOffset_InPostgresConvention()
    {
        // PostgreSQL convention: LIMIT comes before OFFSET
        // Arrange
        var sortColumns = new[] { "\"Id\" ASC" };

        // Act
        var result = _sut.Pagination(sortColumns, 10, 5);

        // Assert
        var limitIndex = result.IndexOf("LIMIT", StringComparison.Ordinal);
        var offsetIndex = result.IndexOf("OFFSET", StringComparison.Ordinal);
        limitIndex.Should().BeLessThan(offsetIndex);
    }

    #endregion

    #region ParameterPrefix Tests

    [Fact]
    public void ParameterPrefix_ReturnsAtSymbol()
    {
        // Act
        var result = _sut.ParameterPrefix;

        // Assert
        result.Should().Be("@");
    }

    #endregion

    #region LastInsertedIdentity Tests

    [Fact]
    public void LastInsertedIdentity_ReturnsLastval()
    {
        // Act
        var result = _sut.LastInsertedIdentity;

        // Assert
        result.Should().Be("lastval()");
    }

    #endregion

    #region LikePattern Tests

    [Fact]
    public void LikePattern_Contains_UsesConcatenationOperator()
    {
        // Arrange
        const string paramName = "@p0";

        // Act
        var result = _sut.LikePattern(paramName, LikePatternType.Contains);

        // Assert
        result.Should().Be("'%' || @p0 || '%'");
    }

    [Fact]
    public void LikePattern_StartsWith_AppendWildcard()
    {
        // Arrange
        const string paramName = "@p0";

        // Act
        var result = _sut.LikePattern(paramName, LikePatternType.StartsWith);

        // Assert
        result.Should().Be("@p0 || '%'");
    }

    [Fact]
    public void LikePattern_EndsWith_PrependWildcard()
    {
        // Arrange
        const string paramName = "@p0";

        // Act
        var result = _sut.LikePattern(paramName, LikePatternType.EndsWith);

        // Assert
        result.Should().Be("'%' || @p0");
    }

    [Fact]
    public void LikePattern_WithDifferentParamNames_SubstitutesCorrectly()
    {
        // Arrange
        const string paramName = "@searchTerm";

        // Act
        var contains = _sut.LikePattern(paramName, LikePatternType.Contains);
        var startsWith = _sut.LikePattern(paramName, LikePatternType.StartsWith);
        var endsWith = _sut.LikePattern(paramName, LikePatternType.EndsWith);

        // Assert
        contains.Should().Be("'%' || @searchTerm || '%'");
        startsWith.Should().Be("@searchTerm || '%'");
        endsWith.Should().Be("'%' || @searchTerm");
    }

    [Theory]
    [InlineData(LikePatternType.Contains, "'%' || @p || '%'")]
    [InlineData(LikePatternType.StartsWith, "@p || '%'")]
    [InlineData(LikePatternType.EndsWith, "'%' || @p")]
    public void LikePattern_AllTypes_GenerateCorrectPatterns(LikePatternType patternType, string expected)
    {
        // Act
        var result = _sut.LikePattern("@p", patternType);

        // Assert
        result.Should().Be(expected);
    }

    #endregion

    #region GetOperator Tests

    [Theory]
    [InlineData("_eq", "=")]
    [InlineData("_neq", "!=")]
    [InlineData("_lt", "<")]
    [InlineData("_lte", "<=")]
    [InlineData("_gt", ">")]
    [InlineData("_gte", ">=")]
    public void GetOperator_ComparisonOperators_ReturnCorrectSql(string op, string expected)
    {
        // Act
        var result = _sut.GetOperator(op);

        // Assert
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("_contains", "LIKE")]
    [InlineData("_starts_with", "LIKE")]
    [InlineData("_ends_with", "LIKE")]
    [InlineData("_like", "LIKE")]
    public void GetOperator_LikeOperators_ReturnLike(string op, string expected)
    {
        // Act
        var result = _sut.GetOperator(op);

        // Assert
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("_ncontains", "NOT LIKE")]
    [InlineData("_nstarts_with", "NOT LIKE")]
    [InlineData("_nends_with", "NOT LIKE")]
    [InlineData("_nlike", "NOT LIKE")]
    public void GetOperator_NotLikeOperators_ReturnNotLike(string op, string expected)
    {
        // Act
        var result = _sut.GetOperator(op);

        // Assert
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("_in", "IN")]
    [InlineData("_nin", "NOT IN")]
    public void GetOperator_InOperators_ReturnCorrectSql(string op, string expected)
    {
        // Act
        var result = _sut.GetOperator(op);

        // Assert
        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("_between", "BETWEEN")]
    [InlineData("_nbetween", "NOT BETWEEN")]
    public void GetOperator_BetweenOperators_ReturnCorrectSql(string op, string expected)
    {
        // Act
        var result = _sut.GetOperator(op);

        // Assert
        result.Should().Be(expected);
    }

    [Fact]
    public void GetOperator_UnknownOperator_Throws()
    {
        // Arrange
        const string unknownOp = "_unknown";

        // Act
        var act = () => _sut.GetOperator(unknownOp);

        // Assert — a silent fallback to "=" would match the wrong rows, and a
        // programmatic caller must get a classified execution error with a
        // client-shape code, not an ambient ArgumentException.
        act.Should().Throw<BifrostQL.Core.Resolvers.BifrostExecutionError>()
            .Which.ErrorCode.Should().Be("INVALID_FILTER_OPERATOR");
    }

    [Fact]
    public void GetOperator_EmptyString_DefaultsToEquals()
    {
        // Act
        var result = _sut.GetOperator("");

        // Assert
        result.Should().Be("=");
    }

    [Fact]
    public void GetOperator_CaseSensitive_MustMatchExactly()
    {
        // Act
        var lower = _sut.GetOperator("_eq");
        var upper = () => _sut.GetOperator("_EQ");

        // Assert — matching is case-sensitive; a wrong-case operator is unknown
        // and throws rather than silently falling back to "=".
        lower.Should().Be("=");
        upper.Should().Throw<BifrostQL.Core.Resolvers.BifrostExecutionError>();
    }

    #endregion

    #region Integration / Usage Pattern Tests

    [Fact]
    public void BuildingSelectQuery_WithDialect_GeneratesValidSql()
    {
        // Arrange
        var dialect = PostgresDialect.Instance;
        var tableName = dialect.TableReference("public", "Users");
        var columnId = dialect.EscapeIdentifier("Id");
        var columnName = dialect.EscapeIdentifier("Name");

        // Act
        var sql = $"SELECT {columnId}, {columnName} FROM {tableName}";

        // Assert
        sql.Should().Be("SELECT \"Id\", \"Name\" FROM \"public\".\"Users\"");
    }

    [Fact]
    public void BuildingWhereClause_WithOperators_GeneratesValidSql()
    {
        // Arrange
        var dialect = PostgresDialect.Instance;
        var eq = dialect.GetOperator("_eq");
        var gt = dialect.GetOperator("_gt");
        var like = dialect.GetOperator("_contains");

        // Act
        var whereClause = $"WHERE Status {eq} @p0 AND Age {gt} @p1 AND Name {like} {dialect.LikePattern("@p2", LikePatternType.Contains)}";

        // Assert
        whereClause.Should().Be("WHERE Status = @p0 AND Age > @p1 AND Name LIKE '%' || @p2 || '%'");
    }

    [Fact]
    public void BuildingPaginatedQuery_WithDialect_GeneratesValidSql()
    {
        // Arrange
        var dialect = PostgresDialect.Instance;
        var table = dialect.TableReference(null, "Products");
        var pagination = dialect.Pagination(new[] { "\"Price\" DESC" }, 10, 5);

        // Act
        var sql = $"SELECT * FROM {table}{pagination}";

        // Assert
        sql.Should().Be("SELECT * FROM \"Products\" ORDER BY \"Price\" DESC LIMIT 5 OFFSET 10");
    }

    [Fact]
    public void BuildingInsertQuery_WithIdentity_GeneratesValidSql()
    {
        // Arrange
        var dialect = PostgresDialect.Instance;
        var table = dialect.TableReference("public", "Users");
        var identity = dialect.LastInsertedIdentity;

        // Act
        var sql = $"INSERT INTO {table} (Name) VALUES (@p0); SELECT {identity};";

        // Assert
        sql.Should().Be("INSERT INTO \"public\".\"Users\" (Name) VALUES (@p0); SELECT lastval();");
    }

    #endregion

    #region ISqlDialect Interface Compliance Tests

    [Fact]
    public void AllInterfaceMethods_AreImplemented()
    {
        // Arrange
        ISqlDialect dialect = PostgresDialect.Instance;

        // Act & Assert - all methods should be callable
        dialect.EscapeIdentifier("test").Should().NotBeNull();
        dialect.TableReference("public", "test").Should().NotBeNull();
        dialect.Pagination(null, 0, 10).Should().NotBeNull();
        dialect.ParameterPrefix.Should().NotBeNull();
        dialect.LastInsertedIdentity.Should().NotBeNull();
        dialect.LikePattern("@p", LikePatternType.Contains).Should().NotBeNull();
        dialect.GetOperator("_eq").Should().NotBeNull();
    }

    #endregion

    #region PostgreSQL-Specific Behavior Tests

    [Fact]
    public void UsesDoubleQuotes_NotSquareBrackets()
    {
        // Verify PostgreSQL uses double-quote identifiers, not SQL Server square brackets
        var result = _sut.EscapeIdentifier("test");

        result.Should().StartWith("\"").And.EndWith("\"");
        result.Should().NotContain("[").And.NotContain("]");
    }

    [Fact]
    public void UsesLimitOffset_NotFetchNext()
    {
        // Verify PostgreSQL uses LIMIT/OFFSET, not OFFSET/FETCH NEXT
        var result = _sut.Pagination(new[] { "\"Id\" ASC" }, 10, 5);

        result.Should().Contain("LIMIT");
        result.Should().Contain("OFFSET");
        result.Should().NotContain("FETCH NEXT");
        result.Should().NotContain("ROWS ONLY");
    }

    [Fact]
    public void UsesConcatenation_NotPlusOperator_ForLikePatterns()
    {
        // Verify PostgreSQL uses || for string concatenation, not +
        var result = _sut.LikePattern("@p0", LikePatternType.Contains);

        result.Should().Contain("||");
        result.Should().NotContain(" + ");
    }

    [Fact]
    public void UsesLastval_NotScopeIdentity()
    {
        // Verify PostgreSQL uses lastval(), not SCOPE_IDENTITY()
        _sut.LastInsertedIdentity.Should().Be("lastval()");
        _sut.LastInsertedIdentity.Should().NotBe("SCOPE_IDENTITY()");
    }

    #endregion

    #region ReturningIdentityClause Tests

    [Fact]
    public void ReturningIdentityClause_IsNull_UsesLastvalFallback()
    {
        // PostgresDialect intentionally returns null for the appended
        // RETURNING clause because the literal `RETURNING id AS ID`
        // assumes every table uses an `id` column — wrong for the common
        // `<table>_id` convention. The resolver falls back to
        // `SELECT lastval() ID`.
        _sut.ReturningIdentityClause.Should().BeNull();
        _sut.LastInsertedIdentity.Should().Be("lastval()");
    }

    [Fact]
    public void BuildingInsertQuery_UsesLastvalFallback()
    {
        var dialect = PostgresDialect.Instance;
        var table = dialect.TableReference("public", "Users");

        var sql = $"INSERT INTO {table} (\"Name\") VALUES (@Name);SELECT {dialect.LastInsertedIdentity} ID;";

        sql.Should().Be("INSERT INTO \"public\".\"Users\" (\"Name\") VALUES (@Name);SELECT lastval() ID;");
    }

    [Fact]
    public void ReturningIdentityClause_SqlServerDialect_IsNull_UsesScopeIdentityFallback()
    {
        // SQL Server's OUTPUT clause cannot sit where the resolver appends
        // ReturningIdentityClause (after VALUES), so SqlServerDialect returns
        // null and the resolver falls back to SCOPE_IDENTITY().
        ISqlDialect dialect = SqlServerDialect.Instance;

        dialect.ReturningIdentityClause.Should().BeNull();
        dialect.LastInsertedIdentity.Should().Be("SCOPE_IDENTITY()");
    }

    [Fact]
    public void UsesLastval_ForInsertIdentity_BecauseReturningIdHardcodesWrongColumn()
    {
        // PostgreSQL technically supports RETURNING, but the dialect cannot
        // emit a static `RETURNING id AS ID` because real tables use
        // `<table>_id` primary keys, not literal `id`. So the dialect uses
        // the universal `SELECT lastval()` fallback.
        _sut.ReturningIdentityClause.Should().BeNull();
        _sut.LastInsertedIdentity.Should().Be("lastval()");
    }

    #endregion
}
