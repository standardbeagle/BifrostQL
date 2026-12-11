using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.QueryModel.VisualQuery;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.SqlServer;
using BifrostQL.Sqlite;
using BifrostQL.Testing;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// SQL Server's default collation (<c>SQL_Latin1_General_CP1_CI_AS</c>) gives emoji and 19,181
/// BMP code points no weight, so <c>_icontains: "😀"</c> was <c>LIKE '%%'</c> and matched every
/// row, and <c>_eq: "ab😀"</c> matched <c>ab</c>. A text filter whose text holds such a character
/// now compares under the column's version-100 <c>_SC</c> collation with the same sensitivity,
/// and a character even that collation ignores (✨) must also occur as given. Text without one
/// leaves the column bare, so an index seek still applies. The engine facts are in
/// <c>SqlServerWeightlessTextFilterTests</c> (integration).
/// </summary>
public sealed class WeightlessCharacterFilterTests
{
    private const string Default = "SQL_Latin1_General_CP1_CI_AS";
    private const string Sc = "[t].[name] COLLATE Latin1_General_100_CI_AS_SC";
    private const string Exact = "CHARINDEX(@p1, CONVERT(nvarchar(max), [t].[name]) COLLATE Latin1_General_100_BIN2) > 0";

    private static ParameterizedSql SqlServer(string op, object? value, string? collation = Default)
        => TableFilter.GetSingleFilterParameterized(SqlServerDialect.Instance, new SqlParameterCollection(), "t", "name", op, value, "nvarchar", collation);

    public static IEnumerable<object[]> SqlServerFragments() => new[]
    {
        new object[] { FilterOperators.IContains, "ABC😀", $"(LOWER({Sc}) LIKE LOWER('%' + @p0 + '%') ESCAPE '\\')" },
        new object[] { FilterOperators.Contains, "😀", $"({Sc} LIKE '%' + @p0 + '%' ESCAPE '\\')" },
        new object[] { FilterOperators.NContains, "😀", $"NOT ({Sc} LIKE '%' + @p0 + '%' ESCAPE '\\')" },
        new object[] { FilterOperators.StartsWith, "😀", $"({Sc} LIKE @p0 + '%' ESCAPE '\\')" },
        new object[] { FilterOperators.NStartsWith, "😀", $"NOT ({Sc} LIKE @p0 + '%' ESCAPE '\\')" },
        new object[] { FilterOperators.EndsWith, "😀", $"({Sc} LIKE '%' + @p0 ESCAPE '\\')" },
        new object[] { FilterOperators.NEndsWith, "😀", $"NOT ({Sc} LIKE '%' + @p0 ESCAPE '\\')" },
        new object[] { FilterOperators.IStartsWith, "😀", $"(LOWER({Sc}) LIKE LOWER(@p0 + '%') ESCAPE '\\')" },
        new object[] { FilterOperators.IEndsWith, "😀", $"(LOWER({Sc}) LIKE LOWER('%' + @p0) ESCAPE '\\')" },
        new object[] { FilterOperators.Like, "%😀%", $"({Sc} LIKE @p0)" },
        new object[] { FilterOperators.NLike, "%😀%", $"NOT ({Sc} LIKE @p0)" },
        new object[] { FilterOperators.Eq, "ab😀", $"({Sc} = @p0)" },
        new object[] { FilterOperators.Neq, "ab😀", $"NOT ({Sc} = @p0)" },
        new object[] { FilterOperators.In, new List<object?> { "ab😀", "plain" }, $"{Sc} IN (@p0,@p1)" },
        new object[] { FilterOperators.NIn, new List<object?> { "ab😀", "plain" }, $"{Sc} NOT IN (@p0,@p1)" },
        // ✨ has no weight under the _SC collation either: it must also occur code unit for code unit.
        new object[] { FilterOperators.IContains, "✨", $"(LOWER({Sc}) LIKE LOWER('%' + @p0 + '%') ESCAPE '\\' AND {Exact})" },
        new object[] { FilterOperators.NContains, "✨", $"NOT ({Sc} LIKE '%' + @p0 + '%' ESCAPE '\\' AND {Exact})" },
        new object[] { FilterOperators.Eq, "a✨", $"({Sc} = @p0 AND {Exact})" },
        new object[] { FilterOperators.Neq, "a✨", $"NOT ({Sc} = @p0 AND {Exact})" },
        new object[] { FilterOperators.Like, "%✨%", $"({Sc} LIKE @p0 AND {Exact})" },
        new object[] { FilterOperators.In, new List<object?> { "a✨", "plain" },
            $"(({Sc} = @p0 AND {Exact}) OR ({Sc} = @p2))" },
        new object[] { FilterOperators.NIn, new List<object?> { "a✨", "plain" },
            $"NOT (({Sc} = @p0 AND {Exact}) OR ({Sc} = @p2))" },
    };

    [Theory]
    [MemberData(nameof(SqlServerFragments))]
    public void SqlServer_TextWithAWeightlessCharacter_ComparesUnderTheScCollation(string op, object value, string expected)
    {
        var result = SqlServer(op, value);

        result.Sql.Should().Be(expected);
        SqlSyntax.AssertValid($"SELECT 1 FROM [t] WHERE {result.Sql}", $"{op} {value}");
    }

    [Theory]
    [MemberData(nameof(SqlServerFragments))]
    public void SqlServer_TextWithoutOne_LeavesTheColumnBare(string op, object value, string _)
    {
        // Control: the same operator on text every collation weighs keeps the column bare
        // (an index seek on it still applies) and binds no extra parameter.
        object plain = value is string ? "abc%" : new List<object?> { "abc", "plain" };
        var result = SqlServer(op, plain);

        result.Sql.Should().NotContain("COLLATE").And.NotContain("CHARINDEX");
        result.Sql.Should().StartWith(op is FilterOperators.IContains or FilterOperators.IStartsWith or FilterOperators.IEndsWith
            ? "LOWER([t].[name]) " : "[t].[name] ");
    }

    /// <summary>
    /// An ordering keeps the column's collation even for text holding an emoji: a keyset cursor
    /// (RESP SCAN's <c>key &gt; @cursor</c>) must compare as its ORDER BY sorts, or it skips rows.
    /// The paired control is the <c>_eq</c> rows of
    /// <see cref="SqlServer_TextWithAWeightlessCharacter_ComparesUnderTheScCollation"/>, which collate.
    /// </summary>
    [Theory]
    [InlineData(FilterOperators.Lt, "[t].[name] < @p0")]
    [InlineData(FilterOperators.Lte, "[t].[name] <= @p0")]
    [InlineData(FilterOperators.Gt, "[t].[name] > @p0")]
    [InlineData(FilterOperators.Gte, "[t].[name] >= @p0")]
    [InlineData(FilterOperators.Between, "[t].[name] BETWEEN @p0 AND @p1")]
    [InlineData(FilterOperators.NBetween, "[t].[name] NOT BETWEEN @p0 AND @p1")]
    public void SqlServer_Ordering_KeepsTheColumnsCollation(string op, string expected)
    {
        object value = op is FilterOperators.Between or FilterOperators.NBetween
            ? new List<object?> { "a😀✨", "b" } : "a😀✨";

        SqlServer(op, value).Sql.Should().Be(expected);
    }

    [Fact]
    public void SqlServer_RequiredCharacter_IsBoundNotSpliced()
    {
        var result = SqlServer(FilterOperators.IContains, "✨");

        result.Parameters.Select(p => p.Value).Should().Equal("✨", "✨");
        result.Sql.Should().NotContain("✨");
    }

    [Fact]
    public void SqlServer_InList_RequiresOnlyEachValuesOwnCharacters()
    {
        var result = SqlServer(FilterOperators.In, new List<object?> { "a✨", "b👍‍x" });

        // ✨ for the first value; the second holds the zero-width joiner, which the _SC
        // collation also ignores, and not ✨.
        result.Parameters.Select(p => p.Value).Should().Equal("a✨", "✨", "b👍‍x", "‍");
        SqlSyntax.AssertValid($"SELECT 1 FROM [t] WHERE {result.Sql}");
    }

    [Fact]
    public void SqlServer_UnknownCollation_LeavesTheColumnBare()
    {
        SqlServer(FilterOperators.IContains, "😀", collation: null).Sql
            .Should().Be("LOWER([t].[name]) LIKE LOWER('%' + @p0 + '%') ESCAPE '\\'");
    }

    // ---- the plan per collation ----------------------------------------------------------

    [Theory]
    // Before version 100: the language's _100_ _SC collation with the same sensitivity.
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "😀", "Latin1_General_100_CI_AS_SC", "")]
    [InlineData("SQL_Latin1_General_CP1_CS_AS", "😀", "Latin1_General_100_CS_AS_SC", "")]
    [InlineData("SQL_Latin1_General_CP1_CI_AI", "😀", "Latin1_General_100_CI_AI_SC", "")]
    [InlineData("SQL_Latin1_General_Pref_CP1_CI_AS", "😀", "Latin1_General_100_CI_AS_SC", "")]
    [InlineData("Latin1_General_CS_AS_KS_WS", "😀", "Latin1_General_100_CS_AS_KS_WS_SC", "")]
    [InlineData("Finnish_Swedish_CI_AI", "😀", "Finnish_Swedish_100_CI_AI_SC", "")]
    [InlineData("Modern_Spanish_CI_AS", "a✨", "Modern_Spanish_100_CI_AS_SC", "✨")]
    // A symbol the default ignores but version 100 weighs (U+2047 DOUBLE QUESTION MARK).
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "\u2047", "Latin1_General_100_CI_AS_SC", "")]
    // No sibling of the same name, or another code page: keep the collation, require the characters.
    [InlineData("Danish_Norwegian_CI_AS", "a😀✨", null, "😀✨")]
    [InlineData("SQL_Czech_CP1250_CI_AS", "😀", null, "😀")]
    // Version 100: emoji are weighed; only what it still ignores is required.
    [InlineData("Latin1_General_100_CI_AS", "😀", null, "")]
    [InlineData("Latin1_General_100_CI_AS_SC", "a✨", null, "✨")]
    [InlineData("Latin1_General_100_CI_AS_SC_UTF8", "👨‍👩", null, "‍")]
    // Untouched: binary, version 140, unknown names, text every collation weighs.
    [InlineData("Latin1_General_100_BIN2", "😀", null, "")]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", "Zoë ÉCOLE مرحبا", null, "")]
    [InlineData("Japanese_XJIS_140_CI_AS", "😀", null, "")]
    [InlineData("Latin1_General_CI_AS]; DROP TABLE t; --", "😀", null, "")]
    [InlineData("Klingon_CI_AS", "😀", null, "😀")]
    public void SqlServer_Plan(string collation, string text, string? expectedCollation, string expectedRequired)
    {
        var plan = SqlServerDialect.Instance.PlanTextComparison(collation, new[] { text });

        plan.Collation.Should().Be(expectedCollation);
        string.Concat(plan.RequiredCharacters).Should().Be(expectedRequired);
    }

    [Fact]
    public void SqlServer_PlannedCollation_IsAlwaysAnAllowListMember()
    {
        // 79 languages × 16 sensitivities, the version-100 _SC names sys.fn_helpcollations() lists.
        SqlServerCollations.SupplementaryCollations.Should().HaveCount(1264);
        var names = SqlServerCollations.Languages
            .SelectMany(l => SqlServerCollations.Sensitivities.Select(s => $"{l}_{s}"))
            .Concat(new[] { "SQL_Latin1_General_CP1_CI_AS", "SQL_Latin1_General_CP1_CS_AS", "Latin1_General_100_CI_AS" });
        foreach (var name in names)
        {
            var plan = SqlServerDialect.Instance.PlanTextComparison(name, new[] { "😀" });
            if (plan.Collation is not null)
                SqlServerCollations.SupplementaryCollations.Should().Contain(plan.Collation);
        }
    }

    [Fact]
    public void SqlServer_WeightlessSets_HaveTheMeasuredSizes()
    {
        static int Count(int[] ranges) => Enumerable.Range(0, ranges.Length / 2).Sum(i => ranges[2 * i + 1] - ranges[2 * i] + 1);

        Count(SqlServerCollations.Weightless80Ranges).Should().Be(19181);
        Count(SqlServerCollations.Weightless100Ranges).Should().Be(5070);
        SqlServerCollations.IsWeightlessBefore100(0x1F600).Should().BeTrue("😀");
        SqlServerCollations.IsWeightlessIn100(0x1F600).Should().BeFalse("😀 under _SC");
        SqlServerCollations.IsWeightlessBefore100('✨').Should().BeTrue();
        SqlServerCollations.IsWeightlessIn100('✨').Should().BeTrue();
        SqlServerCollations.IsWeightlessBefore100('a').Should().BeFalse();
        SqlServerCollations.IsWeightlessBefore100('é').Should().BeFalse();
    }

    // ---- MySQL -------------------------------------------------------------------------

    [Theory]
    [InlineData("utf8mb4_general_ci", "😀", "utf8mb4_unicode_520_ci", "")]
    [InlineData("utf8mb4_unicode_ci", "a😀", "utf8mb4_unicode_520_ci", "")]
    [InlineData("utf8mb4_general_nopad_ci", "😀", "utf8mb4_unicode_520_nopad_ci", "")]
    [InlineData("utf8mb4_german2_ci", "a😀b🚀", null, "😀🚀")]
    [InlineData("utf8mb4_general_ci", "✨ ÉCOLE", null, "")]
    [InlineData("utf8mb4_0900_ai_ci", "😀", null, "")]
    [InlineData("utf8mb4_unicode_520_ci", "😀", null, "")]
    [InlineData("utf8mb4_uca1400_ai_ci", "😀", null, "")]
    [InlineData("utf8mb4_bin", "😀", null, "")]
    [InlineData("utf8mb3_general_ci", "😀", null, "")]
    public void MySql_Plan(string collation, string text, string? expectedCollation, string expectedRequired)
    {
        var plan = MySqlDialect.Instance.PlanTextComparison(collation, new[] { text });

        plan.Collation.Should().Be(expectedCollation);
        string.Concat(plan.RequiredCharacters).Should().Be(expectedRequired);
    }

    [Fact]
    public void MySql_Fragments()
    {
        TableFilter.GetSingleFilterParameterized(MySqlDialect.Instance, new SqlParameterCollection(), "t", "name",
                FilterOperators.IContains, "😀", "varchar", "utf8mb4_general_ci").Sql
            .Should().Be("(LOWER(`t`.`name` COLLATE utf8mb4_unicode_520_ci) LIKE LOWER(CONCAT('%', @p0, '%')) ESCAPE '\\\\')");
        TableFilter.GetSingleFilterParameterized(MySqlDialect.Instance, new SqlParameterCollection(), "t", "name",
                FilterOperators.Eq, "😀", "varchar", "utf8mb4_german2_ci").Sql
            .Should().Be("(`t`.`name` = @p0 AND LOCATE(@p1, `t`.`name` COLLATE utf8mb4_bin) > 0)");
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlite")]
    public void PostgresAndSqlite_CompareEveryCharacter_AndKeepTheColumn(string name)
    {
        ISqlDialect dialect = name == "postgres" ? PostgresDialect.Instance : SqliteDialect.Instance;

        dialect.PlanTextComparison("en_US.utf8", new[] { "😀✨" }).Should().BeSameAs(TextComparisonPlan.Unchanged);
        TableFilter.GetSingleFilterParameterized(dialect, new SqlParameterCollection(), "t", "name", FilterOperators.Eq, "😀", "text", "C").Sql
            .Should().NotContain("COLLATE");
    }

    // ---- other text comparisons ------------------------------------------------------------

    [Fact]
    public void KeyComparison_TextKeyWithAWeightlessCharacter_ComparesUnderTheScCollation()
    {
        var table = DbModelTestFixture.Create()
            .WithTable("tags", t => t.WithSchema("dbo").WithColumn("code", "nvarchar", isPrimaryKey: true, collation: Default))
            .Build().GetTableFromDbName("tags");

        DbParameterBinder.KeyComparison(SqlServerDialect.Instance, table, "code", "k😀")
            .Should().Be("[code] COLLATE Latin1_General_100_CI_AS_SC=@code");
        DbParameterBinder.KeyComparison(SqlServerDialect.Instance, table, "code", "k")
            .Should().Be("[code]=@code", "a key every collation weighs keeps the bare column");
    }

    [Fact]
    public void VisualQuery_TextWithAWeightlessCharacter_ComparesUnderTheScCollation()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("users", t => t.WithSchema("dbo").WithPrimaryKey("id")
                .WithColumn("name", "nvarchar", isNullable: true, collation: Default))
            .Build();
        VisualFilter Leaf(string op, object value) => new(VisualFilterOp.Leaf, null, new VisualCriterion("dbo.users", "name", op, value));
        string Where(VisualFilter filter)
        {
            var sql = VisualQueryBuilder.Build(
                new VisualQuerySpec([new VisualTable("dbo.users", null)], [new VisualColumn("dbo.users", "id", null, true, VisualSort.None, null)], [], filter, null),
                model, SqlServerDialect.Instance).Sql;
            SqlSyntax.AssertValid(sql);
            return sql[(sql.IndexOf(" WHERE ", StringComparison.Ordinal) + 7)..sql.IndexOf(" ORDER BY ", StringComparison.Ordinal)].TrimEnd();
        }

        const string vsc = "[t0].[name] COLLATE Latin1_General_100_CI_AS_SC";
        const string exact = "CHARINDEX(@p1, CONVERT(nvarchar(max), [t0].[name]) COLLATE Latin1_General_100_BIN2) > 0";
        Where(Leaf(FilterOperators.Eq, "ab😀")).Should().Be($"{vsc} = @p0");
        Where(Leaf(FilterOperators.Contains, "😀")).Should().Be($"{vsc} LIKE '%' + @p0 + '%' ESCAPE '\\'");
        Where(Leaf(FilterOperators.Eq, "a✨")).Should().Be($"({vsc} = @p0 AND {exact})");
        Where(Leaf(FilterOperators.Neq, "a✨")).Should().Be($"NOT ({vsc} = @p0 AND {exact})");
        Where(Leaf(FilterOperators.In, new List<object?> { "a✨", "b" })).Should().Be($"(({vsc} = @p0 AND {exact}) OR ({vsc} = @p2))");
        Where(Leaf(FilterOperators.Eq, "abc")).Should().Be("[t0].[name] = @p0", "control: text every collation weighs");
        // An ordering keeps the column's collation, as it sorts.
        Where(Leaf(FilterOperators.Gt, "a😀✨")).Should().Be("[t0].[name] > @p0");
        Where(Leaf(FilterOperators.Between, new List<object?> { "a😀", "b" })).Should().Be("[t0].[name] BETWEEN @p0 AND @p1");
    }
}
