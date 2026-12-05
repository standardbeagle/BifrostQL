using FluentAssertions;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Ngsql;
using Xunit;

namespace BifrostQL.Core.QueryModel;

/// <summary>
/// Comprehensive tests for GqlObjectQuery SQL generation.
/// Tests cover parameterized SQL generation, joins, filters, pagination, and sorting.
/// </summary>
public sealed class GqlObjectQuerySqlTest
{
    private static readonly ISqlDialect Dialect = SqlServerDialect.Instance;

    #region Text-cast for unreadable column types

    [Fact]
    public void AddSqlParameterized_UserDefinedColumn_PostgresCastsToText()
    {
        // Apache AGE columns (graphid/agtype) report data_type 'USER-DEFINED' and
        // cannot be read as object by Npgsql. The SELECT must cast them to text.
        var dbModel = DbModelTestFixture.Create()
            .WithTable("edges", t => t
                .WithPrimaryKey("id")
                .WithColumn("props", "USER-DEFINED")
                .WithColumn("name", "text"))
            .Build();
        var table = dbModel.GetTableFromDbName("edges");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(table)
            .WithColumns("id", "props", "name")
            .Build();
        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        query.AddSqlParameterized(dbModel, PostgresDialect.Instance, sqls, parameters);

        var sql = sqls["edges"].Sql;
        sql.Should().Contain("format('%s', \"props\") END \"props\"");
        sql.Should().NotContain("format('%s', \"name\")");
    }

    [Fact]
    public void AddSqlParameterized_PostgresTemporalColumn_UsesJsonTextExtraction()
    {
        var dbModel = DbModelTestFixture.Create()
            .WithTable("events", t => t
                .WithPrimaryKey("id")
                .WithColumn("starts_at", "timestamp with time zone")
                .WithColumn("name", "text"))
            .Build();
        var table = dbModel.GetTableFromDbName("events");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(table)
            .WithColumns("id", "starts_at", "name")
            .Build();
        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        query.AddSqlParameterized(dbModel, PostgresDialect.Instance, sqls, parameters);

        var sql = sqls["events"].Sql;
        sql.Should().Contain("to_jsonb(\"starts_at\") #>> '{}' \"starts_at\"");
        sql.Should().NotContain("format('%s', \"starts_at\")");
        sql.Should().NotContain("format('%s', \"name\")");
    }

    [Fact]
    public void AddSqlParameterized_PostgresStringMappedNonStringColumn_CastsToText()
    {
        var dbModel = DbModelTestFixture.Create()
            .WithTable("hosts", t => t
                .WithPrimaryKey("id")
                .WithColumn("address", "inet")
                .WithColumn("external_id", "uuid")
                .WithColumn("name", "text"))
            .Build();
        var table = dbModel.GetTableFromDbName("hosts");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(table)
            .WithColumns("id", "address", "external_id", "name")
            .Build();
        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        query.AddSqlParameterized(dbModel, PostgresDialect.Instance, sqls, parameters);

        var sql = sqls["hosts"].Sql;
        sql.Should().Contain("format('%s', \"address\") END \"address\"");
        sql.Should().Contain("format('%s', \"external_id\") END \"external_id\"");
        sql.Should().NotContain("format('%s', \"name\")");
    }

    [Fact]
    public void AddSqlParameterized_UserDefinedColumn_SqlServerDoesNotCast()
    {
        // Only dialects that declare a type unreadable cast it; SQL Server does not.
        var dbModel = DbModelTestFixture.Create()
            .WithTable("edges", t => t
                .WithPrimaryKey("id")
                .WithColumn("props", "USER-DEFINED"))
            .Build();
        var table = dbModel.GetTableFromDbName("edges");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(table)
            .WithColumns("id", "props")
            .Build();
        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        sqls["edges"].Sql.Should().Contain("[props] [props]");
    }

    #endregion

    #region Basic Select Tests

    [Fact]
    public void AddSqlParameterized_BasicSelect_GeneratesCorrectSql()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id", "Name", "Email")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls.Should().ContainSingle();
        var sql = sqls["Users"];
        sql.Sql.Should().Contain("SELECT");
        sql.Sql.Should().Contain("[Id]");
        sql.Sql.Should().Contain("[Name]");
        sql.Sql.Should().Contain("[Email]");
        sql.Sql.Should().Contain("FROM [Users]");
    }

    [Fact]
    public void AddSqlParameterized_WithAlias_UsesAliasAsKey()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithAlias("myUsers")
            .WithColumns("Id")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls.Should().ContainKey("myUsers");
    }

    [Fact]
    public void AddSqlParameterized_WithSchema_IncludesSchemaInTableReference()
    {
        // Arrange
        var dbModel = DbModelTestFixture.Create()
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Name"))
            .Build();

        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithSchema("dbo")
            .WithColumns("Id", "Name")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls["Users"].Sql.Should().Contain("[dbo].[Users]");
    }

    #endregion

    #region Filter Tests

    [Fact]
    public void AddSqlParameterized_WithSimpleFilter_GeneratesWhereClause()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Id", new Dictionary<string, object?> { { "_eq", 42 } } }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id", "Name")
            .WithFilter(filter)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"];
        sql.Sql.Should().Contain("WHERE");
        sql.Sql.Should().Contain("[Id] = @p0");
        sql.Parameters.Should().ContainSingle(p => p.Name == "@p0" && (int)p.Value! == 42);
    }

    [Fact]
    public void AddSqlParameterized_WithAndFilter_GeneratesMultipleConditions()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "and", new object[]
                {
                    new Dictionary<string, object?> { { "Name", new Dictionary<string, object?> { { "_eq", "John" } } } },
                    new Dictionary<string, object?> { { "Email", new Dictionary<string, object?> { { "_contains", "@test.com" } } } }
                }
            }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"];
        sql.Sql.Should().Contain("WHERE");
        sql.Sql.Should().Contain("AND");
        sql.Parameters.Count.Should().Be(2);
    }

    [Fact]
    public void AddSqlParameterized_WithOrFilter_GeneratesOrConditions()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "or", new object[]
                {
                    new Dictionary<string, object?> { { "Name", new Dictionary<string, object?> { { "_eq", "John" } } } },
                    new Dictionary<string, object?> { { "Name", new Dictionary<string, object?> { { "_eq", "Jane" } } } }
                }
            }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"];
        sql.Sql.Should().Contain("WHERE");
        sql.Sql.Should().Contain("OR");
        sql.Parameters.Count.Should().Be(2);
    }

    [Fact]
    public void AddSqlParameterized_WithNullFilter_OmitsWhereClause()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls["Users"].Sql.Should().NotContain("WHERE");
    }

    [Fact]
    public void AddSqlParameterized_WithInFilter_GeneratesInClause()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Id", new Dictionary<string, object?> { { "_in", new object[] { 1, 2, 3, 4, 5 } } } }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"];
        sql.Sql.Should().Contain("IN (");
        sql.Parameters.Count.Should().Be(5);
    }

    [Fact]
    public void AddSqlParameterized_WithBetweenFilter_GeneratesBetweenClause()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Id", new Dictionary<string, object?> { { "_between", new object[] { 10, 20 } } } }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"];
        sql.Sql.Should().Contain("BETWEEN");
        sql.Parameters.Count.Should().Be(2);
    }

    #endregion

    #region Pagination Tests

    [Fact]
    public void AddSqlParameterized_WithLimit_GeneratesTopClause()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithLimit(10)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls["Users"].Sql.Should().Contain("FETCH NEXT 10 ROWS ONLY");
    }

    [Fact]
    public void AddSqlParameterized_WithOffset_GeneratesOffsetClause()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithOffset(5)
            .WithLimit(10)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"].Sql;
        sql.Should().Contain("OFFSET 5 ROWS");
        sql.Should().Contain("FETCH NEXT 10 ROWS ONLY");
    }

    [Fact]
    public void AddSqlParameterized_WithPagination_GeneratesCorrectSql()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithPagination(20, 10)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"].Sql;
        sql.Should().Contain("OFFSET 20 ROWS");
        sql.Should().Contain("FETCH NEXT 10 ROWS ONLY");
    }

    #endregion

    #region Sorting Tests

    [Fact]
    public void AddSqlParameterized_WithAscSort_GeneratesOrderByAsc()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id", "Name")
            .WithSort("Name_asc")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls["Users"].Sql.Should().Contain("ORDER BY [Name] asc");
    }

    [Fact]
    public void AddSqlParameterized_WithDescSort_GeneratesOrderByDesc()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id", "Name")
            .WithSort("Name_desc")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls["Users"].Sql.Should().Contain("ORDER BY [Name] desc");
    }

    [Fact]
    public void AddSqlParameterized_WithMultipleSortColumns_GeneratesMultiColumnOrderBy()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id", "Name", "Email")
            .WithSort("Name_asc", "Email_desc")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"].Sql;
        sql.Should().Contain("ORDER BY [Name] asc, [Email] desc");
    }

    [Fact]
    public void AddSqlParameterized_WithInvalidSortSuffix_ThrowsBifrostExecutionError()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithSort("Name_invalid")
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act & Assert — message names the offending token + supported suffixes.
        Action act = () => query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);
        act.Should().Throw<BifrostQL.Core.Resolvers.BifrostExecutionError>()
            .WithMessage("*Name_invalid*_asc*_desc*");
    }

    #endregion

    #region IncludeResult (Count) Tests

    [Fact]
    public void AddSqlParameterized_WithIncludeResult_GeneratesCountQuery()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .IncludeResult()
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert — unfiltered on SQL Server takes the catalog-backed fast count
        // (sys.partitions), with a true COUNT(*) as an IF-guarded fallback for a
        // caller whose permissions hide the catalog rows. (Not ISNULL: the
        // optimizer evaluates an ISNULL scalar-subquery fallback eagerly.)
        sqls.Should().ContainKey("Users=>count");
        sqls["Users=>count"].Sql.Should().Contain("sys.partitions");
        sqls["Users=>count"].Sql.Should().Contain("SELECT COUNT(*) FROM", "the fallback must be the honest count, never zero");
    }

    [Fact]
    public void AddSqlParameterized_WithIncludeResultAndFilter_CountIncludesFilter()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Name", new Dictionary<string, object?> { { "_contains", "test" } } }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .IncludeResult()
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var countSql = sqls["Users=>count"];
        countSql.Sql.Should().Contain("WHERE");
        countSql.Sql.Should().Contain("LIKE");
    }

    #endregion

    #region GetFilterSqlParameterized Tests

    [Fact]
    public void GetFilterSqlParameterized_WithNullFilter_ReturnsEmpty()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .Build();

        var parameters = new SqlParameterCollection();

        // Act
        var result = query.GetFilterSqlParameterized(dbModel, Dialect, parameters);

        // Assert
        result.Should().Be(ParameterizedSql.Empty);
    }

    [Fact]
    public void GetFilterSqlParameterized_WithFilter_StartsWithWhere()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Id", new Dictionary<string, object?> { { "_eq", 1 } } }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .Build();

        var parameters = new SqlParameterCollection();

        // Act
        var result = query.GetFilterSqlParameterized(dbModel, Dialect, parameters);

        // Assert
        result.Sql.Should().StartWith(" WHERE ");
    }

    [Fact]
    public void GetFilterSqlParameterized_WithAlias_UsesAliasInColumnReference()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Id", new Dictionary<string, object?> { { "_eq", 1 } } }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .Build();

        var parameters = new SqlParameterCollection();

        // Act
        var result = query.GetFilterSqlParameterized(dbModel, Dialect, parameters, "u");

        // Assert
        result.Sql.Should().Contain("[u].[Id]");
    }

    #endregion

    #region Aggregate Column Tests

    [Fact]
    public void AddSqlParameterized_WithAggregateColumn_GeneratesAggregateQuery()
    {
        // Arrange
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var usersTable = dbModel.GetTableFromDbName("Users");

        // Get the link between Users and Orders
        var link = usersTable.MultiLinks["orders"];
        var links = new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) };

        var aggregateColumn = new GqlAggregateColumn(
            links,
            "Total",
            "totalOrderAmount",
            AggregateOperationType.Sum);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithAggregateColumn(aggregateColumn)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        sqls.Should().ContainKey("Users=>agg_totalOrderAmount");
    }

    [Fact]
    public void AddSqlParameterized_AggregateWithLinkFilter_ScopesDestinationTable()
    {
        // Arrange — a tenant/soft-delete style filter on the aggregate's
        // destination table (Orders) must reach the join chain; otherwise the
        // aggregate reads every tenant's rows (a cross-tenant leak).
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var link = usersTable.MultiLinks["orders"];

        var aggregateColumn = new GqlAggregateColumn(
            new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) },
            "Total",
            "totalOrderAmount",
            AggregateOperationType.Sum);
        aggregateColumn.LinkFilters.Add(TableFilterFactory.Equals(dbModel.GetTableFromDbName("Orders"), "Status", "active"));

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithAggregateColumn(aggregateColumn)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert — the destination filter is rendered against the `next` alias
        // and applied as a WHERE within the aggregate SQL, with a bound param.
        var aggregateSql = sqls["Users=>agg_totalOrderAmount"];
        aggregateSql.Sql.Should().Contain("WHERE");
        aggregateSql.Sql.Should().Contain("Status");
        aggregateSql.Sql.Should().Contain("GROUP BY");
        aggregateSql.Parameters.Should().NotBeEmpty();
    }

    [Fact]
    public void AddSqlParameterized_AggregateWithRelationshipLinkFilter_EmitsJoinBeforeWhere()
    {
        // A relationship-shaped link filter (a predicate on a table related to the
        // aggregate's destination) renders an INNER JOIN fragment. Splicing that
        // single-fragment render after the aggregate's hard " WHERE " prefix yields
        // the invalid "WHERE INNER JOIN ...". The link filter must be rendered as
        // parts: joins extend the FROM clause, only the predicate lands in WHERE.
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var link = usersTable.MultiLinks["orders"];

        var aggregateColumn = new GqlAggregateColumn(
            new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) },
            "Total",
            "totalOrderAmount",
            AggregateOperationType.Sum);
        aggregateColumn.LinkFilters.Add(TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "user", new Dictionary<string, object?> { { "Name", new Dictionary<string, object?> { { "_eq", "bob" } } } } }
        }, dbModel.GetTableFromDbName("Orders")));

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id")
            .WithAggregateColumn(aggregateColumn)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert — token-boundary match plus a full grammar parse: a bare Contains
        // check alone cannot catch a join spliced into the WHERE clause.
        var aggregateSql = sqls["Users=>agg_totalOrderAmount"].Sql;
        aggregateSql.Should().Contain("INNER JOIN");
        aggregateSql.Should().NotContain("WHERE INNER JOIN");
        SqlSyntax.AssertValid(aggregateSql, "aggregate link filter emits joins in FROM, predicates in WHERE");
    }

    [Fact]
    public void AddSqlParameterized_AggregateOnKeylessTable_ThrowsClearError()
    {
        // Arrange — a keyless source table (a view / table without a PK).
        // Aggregate correlation reads the parent's key columns, and an
        // aggregate-only selection needs them for its base SELECT; without a
        // fail-fast this surfaced as an opaque KeyNotFoundException deep in
        // ReaderEnum (an HTTP 500), not an actionable message.
        var dbModel = DbModelTestFixture.Create()
            .WithTable("UserView", t => t
                .WithColumn("Id", "int") // NOT a primary key
                .WithColumn("Name", "nvarchar"))
            .WithTable("Orders", t => t
                .WithPrimaryKey("Id")
                .WithColumn("UserId", "int")
                .WithColumn("Total", "decimal"))
            .WithMultiLink("UserView", "Id", "Orders", "UserId", "orders")
            .Build();
        var viewTable = dbModel.GetTableFromDbName("UserView");
        var link = viewTable.MultiLinks["orders"];
        var aggregateColumn = new GqlAggregateColumn(
            new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) },
            "Total",
            "totalOrderAmount",
            AggregateOperationType.Sum);
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(viewTable)
            .WithColumns("Id")
            .WithAggregateColumn(aggregateColumn)
            .Build();

        // Act
        var act = () => query.AddSqlParameterized(
            dbModel, Dialect, new Dictionary<string, ParameterizedSql>(), new SqlParameterCollection());

        // Assert — a clear, named error instead of KeyNotFoundException.
        act.Should().Throw<BifrostExecutionError>()
            .WithMessage("*Aggregate queries require a primary key on table 'UserView'*");
    }

    [Fact]
    public void AddSqlParameterized_AggregateOnlySelectionOnKeylessTable_ThrowsClearError()
    {
        // Arrange — the exact crash shape: `data { _agg { ... } }` with no scalar
        // columns on a keyless table. The key-column base-SELECT fallback cannot
        // apply, so the query must be rejected at build time.
        var dbModel = DbModelTestFixture.Create()
            .WithTable("UserView", t => t
                .WithColumn("Id", "int") // NOT a primary key
                .WithColumn("Name", "nvarchar"))
            .WithTable("Orders", t => t
                .WithPrimaryKey("Id")
                .WithColumn("UserId", "int")
                .WithColumn("Total", "decimal"))
            .WithMultiLink("UserView", "Id", "Orders", "UserId", "orders")
            .Build();
        var viewTable = dbModel.GetTableFromDbName("UserView");
        var link = viewTable.MultiLinks["orders"];
        var aggregateColumn = new GqlAggregateColumn(
            new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) },
            "Total",
            "totalOrderAmount",
            AggregateOperationType.Sum);
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(viewTable)
            .WithAggregateColumn(aggregateColumn)
            .Build();

        // Act
        var act = () => query.AddSqlParameterized(
            dbModel, Dialect, new Dictionary<string, ParameterizedSql>(), new SqlParameterCollection());

        // Assert
        act.Should().Throw<BifrostExecutionError>()
            .WithMessage("*Aggregate queries require a primary key on table 'UserView'*");
    }

    [Fact]
    public void AddSqlParameterized_AggregateOnlySelectionWithPrimaryKey_EmitsKeyBaseSelect()
    {
        // Regression guard for the fail-fast: a keyed table's aggregate-only
        // selection still gets its key-column base SELECT and aggregate SQL.
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var link = usersTable.MultiLinks["orders"];
        var aggregateColumn = new GqlAggregateColumn(
            new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) },
            "Total",
            "totalOrderAmount",
            AggregateOperationType.Sum);
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithAggregateColumn(aggregateColumn)
            .Build();
        var sqls = new Dictionary<string, ParameterizedSql>();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, new SqlParameterCollection());

        // Assert — base result set selects the key column; aggregate SQL emitted.
        sqls.Should().ContainKey("Users");
        sqls["Users"].Sql.Should().Contain("[Id]");
        sqls.Should().ContainKey("Users=>agg_totalOrderAmount");
    }

    [Fact]
    public void AddSqlParameterized_AggregateWithNonKeyScalarSelected_InjectsCorrelationKeyIntoSelect()
    {
        // Regression for `data { name _agg(...) }`: a scalar is selected but the
        // aggregate-correlation key (the parent PK for a OneToMany hop) is NOT. The
        // base SELECT must still project that key so ReaderEnum can probe it —
        // previously it was only injected when NO columns were selected, so this
        // shape threw KeyNotFoundException at read time.
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var link = usersTable.MultiLinks["orders"];
        var aggregateColumn = new GqlAggregateColumn(
            new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) },
            "Total",
            "totalOrderAmount",
            AggregateOperationType.Sum);
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Name") // NON-key scalar only; PK not selected
            .WithAggregateColumn(aggregateColumn)
            .Build();
        var sqls = new Dictionary<string, ParameterizedSql>();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, new SqlParameterCollection());

        // Assert — base SELECT keeps the requested scalar AND injects the key.
        sqls.Should().ContainKey("Users");
        sqls["Users"].Sql.Should().Contain("[Name]");
        sqls["Users"].Sql.Should().Contain("[Id]");
    }

    [Fact]
    public void AddSqlParameterized_AggregateOnCompositePrimaryKeyTable_ThrowsClearError()
    {
        // Aggregate correlation is single-column on both the SQL side (one srcId,
        // GROUP BY that one column) and the reader side (KeyColumns.First()). A
        // composite-PK parent would group by only its first key column, handing
        // every row a value aggregated across all rows sharing that column —
        // silently wrong data. Fail fast instead until composite-aware
        // correlation exists.
        var dbModel = DbModelTestFixture.Create()
            .WithTable("OrderLines", t => t
                .WithColumn("TenantId", "int", isPrimaryKey: true)
                .WithColumn("OrderNo", "int", isPrimaryKey: true)
                .WithColumn("Sku", "nvarchar"))
            .WithTable("Shipments", t => t
                .WithPrimaryKey("Id")
                .WithColumn("OrderNo", "int")
                .WithColumn("Qty", "int"))
            .WithMultiLink("OrderLines", "OrderNo", "Shipments", "OrderNo", "shipments")
            .Build();
        var linesTable = dbModel.GetTableFromDbName("OrderLines");
        var link = linesTable.MultiLinks["shipments"];
        var aggregateColumn = new GqlAggregateColumn(
            new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) },
            "Qty",
            "totalQty",
            AggregateOperationType.Sum);
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(linesTable)
            .WithColumns("Sku")
            .WithAggregateColumn(aggregateColumn)
            .Build();

        var act = () => query.AddSqlParameterized(
            dbModel, Dialect, new Dictionary<string, ParameterizedSql>(), new SqlParameterCollection());

        act.Should().Throw<BifrostExecutionError>()
            .WithMessage("*composite-primary-key table 'OrderLines'*");
    }

    [Fact]
    public void AddSqlParameterized_RelationshipFilter_EmitsJoinBeforeWhere_NotWhereInnerJoin()
    {
        // Arrange — filter Orders by a column on the related Users table. This
        // renders as an INNER JOIN that must sit in the FROM clause, not after
        // WHERE. The old code prepended WHERE onto the join fragment, producing
        // the invalid "WHERE INNER JOIN ...".
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var ordersTable = dbModel.GetTableFromDbName("Orders");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "user", new Dictionary<string, object?> { { "Name", new Dictionary<string, object?> { { "_eq", "bob" } } } } }
        }, ordersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(ordersTable)
            .WithColumns("Id")
            .WithFilter(filter)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var main = sqls["Orders"].Sql;
        main.Should().Contain("INNER JOIN");
        main.Should().NotContain("WHERE INNER JOIN");
        // The generated SQL must actually parse — the old "WHERE INNER JOIN"
        // output failed the grammar; a Contains check alone missed it.
        SqlSyntax.AssertValid(main, "relationship filter emits a valid join");
    }

    #endregion

    #region FullColumnNames Tests

    [Fact]
    public void FullColumnNames_ExcludesMetaColumns()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumn("Id")
            .WithColumn("__typename")
            .WithColumn("Name")
            .Build();

        // Act
        var columns = query.FullColumnNames.ToList();

        // Assert
        columns.Select(c => c.DbDbName).Should().NotContain("__typename");
        columns.Select(c => c.DbDbName).Should().Contain("Id");
        columns.Select(c => c.DbDbName).Should().Contain("Name");
    }

    [Fact]
    public void FullColumnNames_IncludesJoinFromColumns()
    {
        // Arrange
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var ordersTable = dbModel.GetTableFromDbName("Orders");
        var usersTable = dbModel.GetTableFromDbName("Users");

        var userQuery = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id", "Name")
            .Build();

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(ordersTable)
            .WithColumns("Id", "Total")
            .WithJoin(j => j
                .WithName("user")
                .WithFromColumn("UserId")
                .WithConnectedColumn("Id")
                .WithFromTable(new GqlObjectQuery { TableName = "Orders" })
                .WithConnectedTable(userQuery))
            .Build();

        // Act
        var columns = query.FullColumnNames.ToList();

        // Assert
        columns.Select(c => c.DbDbName).Should().Contain("UserId");
    }

    [Fact]
    public void FullColumnNames_DeduplicatesColumns()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumn("Id")
            .WithColumn("Id")
            .WithColumn("Name")
            .Build();

        // Act
        var columns = query.FullColumnNames.ToList();

        // Assert
        columns.Count(c => c.DbDbName == "Id").Should().Be(1);
    }

    #endregion

    #region KeyName Tests

    [Fact]
    public void KeyName_WithoutAlias_ReturnsGraphQlName()
    {
        // Arrange
        var query = GqlObjectQueryBuilder.Create()
            .WithGraphQlName("users")
            .Build();

        // Act & Assert
        query.KeyName.Should().Be("users");
    }

    [Fact]
    public void KeyName_WithAlias_ReturnsAlias()
    {
        // Arrange
        var query = GqlObjectQueryBuilder.Create()
            .WithGraphQlName("users")
            .WithAlias("allUsers")
            .Build();

        // Act & Assert
        query.KeyName.Should().Be("allUsers");
    }

    #endregion

    #region RecurseJoins Tests

    [Fact]
    public void RecurseJoins_WithNoJoins_ReturnsEmpty()
    {
        // Arrange
        var query = GqlObjectQueryBuilder.Create().Build();

        // Act & Assert
        query.RecurseJoins.Should().BeEmpty();
    }

    [Fact]
    public void RecurseJoins_WithNestedJoins_ReturnsAllJoins()
    {
        // Arrange
        var deepestQuery = GqlObjectQueryBuilder.Create()
            .WithTableName("C")
            .Build();

        var middleQuery = GqlObjectQueryBuilder.Create()
            .WithTableName("B")
            .WithJoin(j => j
                .WithName("toC")
                .WithFromColumn("CId")
                .WithConnectedColumn("Id")
                .WithFromTable(new GqlObjectQuery { TableName = "B" })
                .WithConnectedTable(deepestQuery))
            .Build();

        var query = GqlObjectQueryBuilder.Create()
            .WithTableName("A")
            .WithJoin(j => j
                .WithName("toB")
                .WithFromColumn("BId")
                .WithConnectedColumn("Id")
                .WithFromTable(new GqlObjectQuery { TableName = "A" })
                .WithConnectedTable(middleQuery))
            .Build();

        // Act
        var allJoins = query.RecurseJoins.ToList();

        // Assert
        allJoins.Should().HaveCount(2);
        allJoins.Select(j => j.Name).Should().Contain("toB");
        allJoins.Select(j => j.Name).Should().Contain("toC");
    }

    #endregion

    #region GetJoin Tests

    [Fact]
    public void GetJoin_ByName_ReturnsMatchingJoin()
    {
        // Arrange
        var connectedQuery = GqlObjectQueryBuilder.Create()
            .WithTableName("B")
            .Build();

        var query = GqlObjectQueryBuilder.Create()
            .WithTableName("A")
            .WithJoin(j => j
                .WithName("myJoin")
                .WithFromColumn("BId")
                .WithConnectedColumn("Id")
                .WithFromTable(new GqlObjectQuery { TableName = "A" })
                .WithConnectedTable(connectedQuery))
            .Build();

        // Act
        var join = query.GetJoin(null, "myJoin");

        // Assert
        join.Should().NotBeNull();
        join!.Name.Should().Be("myJoin");
    }

    [Fact]
    public void GetJoin_ByAlias_ReturnsMatchingJoin()
    {
        // Arrange
        var connectedQuery = GqlObjectQueryBuilder.Create()
            .WithTableName("B")
            .Build();

        var query = GqlObjectQueryBuilder.Create()
            .WithTableName("A")
            .WithJoin(j => j
                .WithName("myJoin")
                .WithAlias("joinAlias")
                .WithFromColumn("BId")
                .WithConnectedColumn("Id")
                .WithFromTable(new GqlObjectQuery { TableName = "A" })
                .WithConnectedTable(connectedQuery))
            .Build();

        // Act
        var join = query.GetJoin("joinAlias", "differentName");

        // Assert
        join.Should().NotBeNull();
        join!.Alias.Should().Be("joinAlias");
    }

    [Fact]
    public void GetJoin_NotFound_ReturnsNull()
    {
        // Arrange
        var query = GqlObjectQueryBuilder.Create()
            .WithTableName("A")
            .Build();

        // Act
        var join = query.GetJoin(null, "nonExistent");

        // Assert
        join.Should().BeNull();
    }

    #endregion

    #region GetAggregate Tests

    [Fact]
    public void GetAggregate_ByName_ReturnsMatchingAggregate()
    {
        // Arrange
        var dbModel = StandardTestFixtures.UsersWithOrders();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var link = usersTable.MultiLinks["orders"];
        var links = new List<(LinkDirection, TableLinkDto)> { (LinkDirection.OneToMany, link) };

        var aggregate = new GqlAggregateColumn(
            links,
            "Id",
            "userCount",
            AggregateOperationType.Count);

        var query = GqlObjectQueryBuilder.Create()
            .WithTableName("Users")
            .WithAggregateColumn(aggregate)
            .Build();

        // Act
        var result = query.GetAggregate(null, "userCount");

        // Assert
        result.Should().NotBeNull();
        result!.FinalColumnGraphQlName.Should().Be("userCount");
    }

    [Fact]
    public void GetAggregate_NotFound_ReturnsNull()
    {
        // Arrange
        var query = GqlObjectQueryBuilder.Create()
            .WithTableName("Users")
            .Build();

        // Act
        var result = query.GetAggregate(null, "nonExistent");

        // Assert
        result.Should().BeNull();
    }

    #endregion

    #region Integration Tests - Complex Queries

    [Fact]
    public void AddSqlParameterized_ComplexQuery_GeneratesAllComponents()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Name", new Dictionary<string, object?> { { "_contains", "test" } } }
        }, usersTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithColumns("Id", "Name", "Email")
            .WithFilter(filter)
            .WithSort("Name_asc", "Email_desc")
            .WithPagination(10, 20)
            .IncludeResult()
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Users"];
        sql.Sql.Should().Contain("SELECT");
        sql.Sql.Should().Contain("[Id]");
        sql.Sql.Should().Contain("[Name]");
        sql.Sql.Should().Contain("[Email]");
        sql.Sql.Should().Contain("FROM [Users]");
        sql.Sql.Should().Contain("WHERE");
        sql.Sql.Should().Contain("LIKE");
        sql.Sql.Should().Contain("ORDER BY");
        sql.Sql.Should().Contain("OFFSET 10 ROWS");
        sql.Sql.Should().Contain("FETCH NEXT 20 ROWS ONLY");

        sqls.Should().ContainKey("Users=>count");
    }

    [Fact]
    public void AddSqlParameterized_ECommerceQuery_GeneratesValidSql()
    {
        // Arrange
        var dbModel = StandardTestFixtures.ECommerce();
        var productsTable = dbModel.GetTableFromDbName("Products");
        var filter = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "and", new object[]
                {
                    new Dictionary<string, object?> { { "Price", new Dictionary<string, object?> { { "_gte", 10.0 } } } },
                    new Dictionary<string, object?> { { "Stock", new Dictionary<string, object?> { { "_gt", 0 } } } }
                }
            }
        }, productsTable);

        var query = GqlObjectQueryBuilder.Create()
            .WithDbTable(productsTable)
            .WithColumns("Id", "Name", "Price", "Stock")
            .WithFilter(filter)
            .WithSort("Price_asc")
            .WithLimit(50)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        var sql = sqls["Products"];
        sql.Sql.Should().Contain("FROM [Products]");
        sql.Sql.Should().Contain("WHERE");
        sql.Sql.Should().Contain(">= @p0");
        sql.Sql.Should().Contain("> @p1");
        sql.Sql.Should().Contain("ORDER BY");
        sql.Sql.Should().Contain("FETCH NEXT 50 ROWS ONLY");
        sql.Parameters.Count.Should().Be(2);
    }

    #endregion

    #region Parameter Isolation Tests

    [Fact]
    public void AddSqlParameterized_MultipleQueries_ParametersAreIsolated()
    {
        // Arrange
        var dbModel = StandardTestFixtures.SimpleUsers();
        var usersTable = dbModel.GetTableFromDbName("Users");

        var filter1 = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Id", new Dictionary<string, object?> { { "_eq", 1 } } }
        }, usersTable);

        var filter2 = TableFilter.FromObject(new Dictionary<string, object?>
        {
            { "Id", new Dictionary<string, object?> { { "_eq", 2 } } }
        }, usersTable);

        var query1 = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithGraphQlName("query1")
            .WithColumns("Id")
            .WithFilter(filter1)
            .Build();

        var query2 = GqlObjectQueryBuilder.Create()
            .WithDbTable(usersTable)
            .WithGraphQlName("query2")
            .WithColumns("Id")
            .WithFilter(filter2)
            .Build();

        var sqls = new Dictionary<string, ParameterizedSql>();
        var parameters = new SqlParameterCollection();

        // Act
        query1.AddSqlParameterized(dbModel, Dialect, sqls, parameters);
        query2.AddSqlParameterized(dbModel, Dialect, sqls, parameters);

        // Assert
        parameters.Parameters.Should().HaveCount(2);
        parameters.Parameters[0].Name.Should().Be("@p0");
        parameters.Parameters[1].Name.Should().Be("@p1");
        parameters.Parameters[0].Value.Should().Be(1);
        parameters.Parameters[1].Value.Should().Be(2);
    }

    #endregion

    #region ToString Tests

    [Fact]
    public void ToString_ReturnsTableName()
    {
        // Arrange
        var query = GqlObjectQueryBuilder.Create()
            .WithTableName("MyTable")
            .Build();

        // Act & Assert
        query.ToString().Should().Be("MyTable");
    }

    #endregion
}
