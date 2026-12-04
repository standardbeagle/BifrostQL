using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.Testing;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Auth;

/// <summary>
/// <c>policy-write-scope</c>: the grammar (the five product's own lines from data.md §5), model
/// load refusals, who it binds, and the SQL it compiles to on every dialect, parsed by each
/// engine's grammar. Values are parameters; identifiers come from the model.
/// </summary>
public sealed class WriteScopeTests
{
    // The policy lines data.md §5 writes, verbatim.
    private const string TimeEntriesScope =
        "person_id = {person_id} | person_id in public.person_managers(person_id: manager_id = {person_id}) | " +
        "project_id in public.project_people(project_id: person_id = {person_id}, manages)";
    private const string WeekSubmissionsScope =
        "person_id = {person_id} | person_id in public.person_managers(person_id: manager_id = {person_id})";
    private const string ProjectChildScope =
        "project_id in public.project_people(project_id: person_id = {person_id}, manages)";
    private const string ProjectsScope =
        "id in public.project_people(project_id: person_id = {person_id}, manages)";
    private const string PeopleScope = "id = {person_id}";

    public static IEnumerable<object[]> AllDialects => new[]
    {
        new object[] { SqlServerDialect.Instance, "dbo", SqlFlavor.SqlServer },
        new object[] { PostgresDialect.Instance, "public", SqlFlavor.Postgres },
        new object[] { MySqlDialect.Instance, "mydb", SqlFlavor.MySql },
        new object[] { SqliteDialect.Instance, "main", SqlFlavor.Sqlite },
    };

    private static IDbModel Model(string schema = "public", string? scope = null, string? exempt = null, string flagType = "boolean")
        => DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Policy.AdminRole, "admin")
            .WithTable("time_entries", t =>
            {
                t.WithSchema(schema).WithPrimaryKey("id")
                    .WithColumn("person_id", "int")
                    .WithColumn("project_id", "int")
                    .WithColumn("note", "varchar")
                    .WithMetadata(MetadataKeys.Policy.WriteScope, scope ?? TimeEntriesScope.Replace("public.", schema + "."));
                if (exempt is not null)
                    t.WithMetadata(MetadataKeys.Policy.WriteScopeExempt, exempt);
            })
            .WithTable("person_managers", t => t.WithSchema(schema).WithPrimaryKey("id")
                .WithColumn("person_id", "int").WithColumn("manager_id", "int"))
            .WithTable("project_people", t => t.WithSchema(schema).WithPrimaryKey("id")
                .WithColumn("project_id", "int").WithColumn("person_id", "int").WithColumn("manages", flagType))
            .Build();

    private static Dictionary<string, object?> Caller(object? personId, params string[] roles)
    {
        var context = new Dictionary<string, object?> { ["roles"] = roles };
        if (personId is not null)
            context["person_id"] = personId;
        return context;
    }

    // ---- grammar ------------------------------------------------------------------------------

    [Fact]
    public void Parse_AcceptsEveryLineOfDataMd()
    {
        var terms = WriteScope.Parse(TimeEntriesScope);
        terms.Should().Equal(
            new WriteScopeTerm("person_id", "person_id"),
            new WriteScopeTerm("person_id", "person_id", "public.person_managers", "person_id", "manager_id"),
            new WriteScopeTerm("project_id", "person_id", "public.project_people", "project_id", "person_id", "manages"));

        WriteScope.Parse(WeekSubmissionsScope).Should().HaveCount(2);
        WriteScope.Parse(ProjectChildScope).Should().ContainSingle()
            .Which.Should().Be(new WriteScopeTerm("project_id", "person_id", "public.project_people", "project_id", "person_id", "manages"));
        WriteScope.Parse(ProjectsScope).Should().ContainSingle()
            .Which.Should().Be(new WriteScopeTerm("id", "person_id", "public.project_people", "project_id", "person_id", "manages"));
        WriteScope.Parse(PeopleScope).Should().Equal(new WriteScopeTerm("id", "person_id"));
    }

    [Theory]
    [InlineData("person_id = {person_id} || id = {person_id}", "empty term")]
    [InlineData("person_id == {person_id}", "must be 'column = {key}'")]
    [InlineData("person_id = person_id", "must be 'column = {key}'")]
    [InlineData("person_id = {}", "must be 'column = {key}'")]
    [InlineData("person_id in public.pm(person_id manager_id = {person_id})", "must be 'column = {key}'")]
    [InlineData("person_id in public.pm(person_id: manager_id = 5)", "must be 'column = {key}'")]
    [InlineData("person_id in public.pm(person_id: manager_id = {person_id}, a, b)", "must be 'column = {key}'")]
    [InlineData("person_id in (select 1)(person_id: manager_id = {person_id})", "must be 'column = {key}'")]
    [InlineData("person_id = {person_id}; DROP TABLE x", "must be 'column = {key}'")]
    [InlineData("  ", "at least one term")]
    public void Parse_RefusesMalformedTerms(string raw, string reason)
    {
        var act = () => WriteScope.Parse(raw);
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*");
    }

    // ---- model load ---------------------------------------------------------------------------

    [Fact]
    public void ModelLoad_AcceptsTheDataMdShape()
    {
        var act = () => ModelConfigValidator.Validate(Model(exempt: "time.edit_others"));
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("nope = {person_id}", "column 'nope' does not exist on the table")]
    [InlineData("person_id in public.missing(person_id: manager_id = {person_id})", "membership table 'public.missing' does not exist")]
    [InlineData("person_id in other.person_managers(person_id: manager_id = {person_id})", "membership table 'other.person_managers' does not exist")]
    [InlineData("person_id in public.person_managers(nope: manager_id = {person_id})", "column 'nope' does not exist on 'public.person_managers'")]
    [InlineData("person_id in public.person_managers(person_id: nope = {person_id})", "column 'nope' does not exist on 'public.person_managers'")]
    [InlineData("project_id in public.project_people(project_id: person_id = {person_id}, nope)", "flag column 'nope' does not exist")]
    [InlineData("project_id in public.project_people(project_id: person_id = {person_id}, person_id)", "must be boolean")]
    [InlineData("person_id = {person_id} |", "empty term")]
    public void ModelLoad_RefusesAnUnknownNameOrAMalformedTerm(string scope, string reason)
    {
        var act = () => ModelConfigValidator.Validate(Model(scope: scope));
        act.Should().Throw<ModelConfigValidationException>()
            .WithMessage($"*public.time_entries [{MetadataKeys.Policy.WriteScope}]*{reason}*");
    }

    [Fact]
    public void ModelLoad_RefusesAnExemptListWithoutAScope()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("t", t => t.WithSchema("public").WithPrimaryKey("id")
                .WithMetadata(MetadataKeys.Policy.WriteScopeExempt, "x.y"))
            .Build();
        var act = () => ModelConfigValidator.Validate(model);
        act.Should().Throw<ModelConfigValidationException>().WithMessage("*no policy-write-scope on the table*");
    }

    // ---- who it binds -------------------------------------------------------------------------

    [Fact]
    public void Binds_EveryNonExemptCaller_AndNotTheAdminOrAnExemptGrant()
    {
        var table = Model(exempt: "time.edit_others, timesheets.approve").GetTableFromDbName("time_entries");

        WriteScope.Binds(table, Caller(1, "member")).Should().BeTrue();
        WriteScope.Binds(table, Caller(1, "admin")).Should().BeFalse("the model admin role bypasses like every policy grant");
        WriteScope.Binds(table, Caller(1, "timesheets.approve")).Should().BeFalse("a role is a grant");
        var permission = Caller(1, "member");
        permission[MetadataKeys.Auth.DefaultPermissionsContextKey] = new[] { "time.edit_others" };
        WriteScope.Binds(table, permission).Should().BeFalse("a permission is a grant");

        var unscoped = DbModelTestFixture.Create().WithTable("t", t => t.WithPrimaryKey("id")).Build().GetTableFromDbName("t");
        WriteScope.Binds(unscoped, Caller(1, "member")).Should().BeFalse("no scope, nothing to bind");
    }

    [Fact]
    public void ScopeKeys_AreSecurityContextKeys_AndExemptGrantsAreReferencedGrants()
    {
        var model = Model(exempt: "time.edit_others");
        SecurityContextKeyCollector.Collect(model).Should().Contain("person_id",
            "a wire-supplied entry must never fill a key the write scope reads");
        PolicyConfigCollector.ReferencedGrants(model).Should().Contain("time.edit_others");
    }

    // ---- compiled SQL -------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void StoredRow_CompilesToOredTermsWithAnAliasedMembershipSubquery(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = Model(schema);
        var table = model.GetTableFromDbName("time_entries");
        var terms = WriteScope.Resolve(model, table);
        var parameters = new SqlParameterCollection();

        var sql = WriteScope.Render(terms, WriteScope.ContextValues(model, table, terms, Caller(7)), WriteScope.StoredRow, dialect, parameters);

        string Q(string id) => dialect.EscapeIdentifier(id);
        var pm = dialect.TableReference(schema, "person_managers");
        var pp = dialect.TableReference(schema, "project_people");
        sql.Should().Be(
            $"({Q("person_id")} = @p0) OR " +
            $"({Q("person_id")} IN (SELECT {Q("bws1")}.{Q("person_id")} FROM {pm} {Q("bws1")} WHERE {Q("bws1")}.{Q("manager_id")} = @p1)) OR " +
            $"({Q("project_id")} IN (SELECT {Q("bws2")}.{Q("project_id")} FROM {pp} {Q("bws2")} WHERE {Q("bws2")}.{Q("person_id")} = @p2 AND {Q("bws2")}.{Q("manages")} = @p3))");
        parameters.Parameters.Select(p => p.Value).Should().Equal(7, 7, 7, true);

        SqlSyntax.AssertValid($"SELECT CASE WHEN ({sql}) THEN 1 ELSE 0 END;", flavor, "insert/probe form");
        var update = MutationCommandExecutor.BuildUpdateSql(dialect, table, dialect.TableReference(schema, "time_entries"),
            new[] { "note" }, new Dictionary<string, object?> { ["id"] = 1 }, $" AND ({sql})");
        SqlSyntax.AssertValid(update, flavor, "update with the scope in its WHERE");
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void NewRow_ReadsWrittenColumnsAsParameters_AndTheRestFromTheStoredRow(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = Model(schema, scope: "person_id = {person_id} | project_id in " + schema +
            ".project_people(project_id: person_id = {person_id}, manages)");
        var table = model.GetTableFromDbName("time_entries");
        var terms = WriteScope.Resolve(model, table);
        var values = WriteScope.ContextValues(model, table, terms, Caller(7));
        string Q(string id) => dialect.EscapeIdentifier(id);

        // Update moving person_id: person_id reads the bound value, project_id the stored row.
        var parameters = new SqlParameterCollection();
        var updated = WriteScope.Render(terms, values,
            WriteScope.NewRow(new Dictionary<string, object?> { ["id"] = 1, ["person_id"] = 9 }), dialect, parameters);
        updated.Should().StartWith("(@p0 = @p1) OR (" + Q("project_id") + " IN (SELECT");
        parameters.Parameters.Select(p => p.Value).Should().Equal(9, 7, 7, true);
        SqlSyntax.AssertValid(
            $"SELECT CASE WHEN ({updated}) THEN 1 ELSE 0 END FROM {dialect.TableReference(schema, "time_entries")};", flavor);
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void CanProjection_IsTheStoredRowPredicate_QualifiedByTheReadsAlias(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = Model(schema);
        var table = model.GetTableFromDbName("time_entries");
        var terms = WriteScope.Resolve(model, table);
        var values = WriteScope.ContextValues(model, table, terms, Caller(7));
        string Q(string id) => dialect.EscapeIdentifier(id);
        var tableRef = dialect.TableReference(schema, "time_entries");

        // The guard's stored-row predicate and the projection render through one builder.
        var guardParameters = new SqlParameterCollection();
        var stored = WriteScope.Render(terms, values, WriteScope.StoredRow, dialect, guardParameters);

        // The column the read adds for a node selecting _can (RowCapabilityProvider.ProjectPredicates).
        var can = BifrostQL.Core.Modules.ComputedColumns.ComputedColumnConfigCollector.FromTable(table)
            .Single(c => c.Name == RowCapabilityProvider.FieldName);
        var query = new GqlObjectQuery { DbTable = table, ScalarColumns = { new GqlObjectColumn(can, can.Name) } };
        RowCapabilityProvider.ProjectPredicates(query, model, Caller(7));
        var column = query.ProjectedPredicates.Should().ContainSingle().Subject;
        column.GraphQlDbName.Should().Be(RowCapabilityProvider.WriteScopeColumn);

        foreach (var alias in new[] { null, "b" })
        {
            var parameters = new SqlParameterCollection();
            var select = column.ToSelectSql(model, table, dialect, parameters, alias, useAsKeyword: true);

            var target = alias is null ? Q("person_id") : $"{Q("b")}.{Q("person_id")}";
            select.Should().StartWith($"CASE WHEN (({target} = @p0) OR ({target} IN (SELECT ");
            select.Should().EndWith($") THEN 1 ELSE 0 END AS {Q(RowCapabilityProvider.WriteScopeColumn)}");
            if (alias is null)
                select.Should().Be($"CASE WHEN ({stored}) THEN 1 ELSE 0 END AS {Q(RowCapabilityProvider.WriteScopeColumn)}");
            parameters.Parameters.Select(p => p.Value).Should().Equal(guardParameters.Parameters.Select(p => p.Value));
            SqlSyntax.AssertValid($"SELECT {select} FROM {tableRef}{(alias is null ? "" : " " + Q(alias))};", flavor);
        }
    }

    // ---- the inserted row's key ---------------------------------------------------------------

    private static IDbTable KeyTable(bool identity, params string[] keys)
    {
        var model = DbModelTestFixture.Create()
            .WithTable("projects", t =>
            {
                t.WithSchema("public");
                foreach (var key in keys)
                    t.WithColumn(key, "int", isPrimaryKey: true, isIdentity: identity);
                t.WithColumn("name", "varchar");
            })
            .Build();
        return model.GetTableFromDbName("projects");
    }

    [Fact]
    public void InsertedKey_AnIdentityKey_IsTheIdentityReadBack()
    {
        var key = MutationCommandExecutor.InsertedKey(SqlServerDialect.Instance, KeyTable(identity: true, "id"),
            new Dictionary<string, object?> { ["name"] = "n" }, 41m);
        key.Should().Equal(new Dictionary<string, object?> { ["id"] = 41L });
    }

    [Fact]
    public void InsertedKey_ANonIdentityKey_IsTheReturnedKeyColumnOnlyWhereTheDialectReturnsIt()
    {
        var table = KeyTable(identity: false, "id");
        // PostgreSQL returns the key column itself (RETURNING "id"), so a default-filled key is known.
        MutationCommandExecutor.InsertedKey(PostgresDialect.Instance, table, new Dictionary<string, object?>(), 7)
            .Should().Equal(new Dictionary<string, object?> { ["id"] = 7 });
        // LAST_INSERT_ID / SCOPE_IDENTITY / rowid name no row of a non-identity key (MySQL's
        // still holds an EARLIER insert's value): the written key wins, and none means unknown.
        MutationCommandExecutor.InsertedKey(MySqlDialect.Instance, table, new Dictionary<string, object?> { ["id"] = 5 }, 99UL)
            .Should().Equal(new Dictionary<string, object?> { ["id"] = 5 });
        MutationCommandExecutor.InsertedKey(SqliteDialect.Instance, table, new Dictionary<string, object?>(), 99L)
            .Should().BeNull();
        MutationCommandExecutor.InsertedKey(SqlServerDialect.Instance, table, new Dictionary<string, object?>(), 99m)
            .Should().BeNull();
    }

    [Fact]
    public void InsertedKey_ACompositeKey_IsTheWrittenValues_OrUnknown()
    {
        var table = KeyTable(identity: false, "a", "b");
        MutationCommandExecutor.InsertedKey(PostgresDialect.Instance, table, new Dictionary<string, object?> { ["a"] = 0, ["b"] = 2 }, 9L)
            .Should().Equal(new Dictionary<string, object?> { ["a"] = 0, ["b"] = 2 });
        MutationCommandExecutor.InsertedKey(PostgresDialect.Instance, table, new Dictionary<string, object?> { ["a"] = 1 }, 9L)
            .Should().BeNull("lastval() names no composite key");
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void ArrayKey_IsAnIn_AndAnEmptyArrayMatchesNothing(ISqlDialect dialect, string schema, SqlFlavor flavor)
    {
        var model = Model(schema, scope: "person_id = {ids} | person_id in " + schema + ".person_managers(person_id: manager_id = {ids})");
        var table = model.GetTableFromDbName("time_entries");
        var terms = WriteScope.Resolve(model, table);
        string Q(string id) => dialect.EscapeIdentifier(id);

        var parameters = new SqlParameterCollection();
        var two = WriteScope.Render(terms, WriteScope.ContextValues(model, table, terms,
            new Dictionary<string, object?> { ["ids"] = new object[] { 1, 2 } }), WriteScope.StoredRow, dialect, parameters);
        two.Should().StartWith($"({Q("person_id")} IN (@p0, @p1)) OR");
        two.Should().Contain($"{Q("manager_id")} IN (@p2, @p3)");
        SqlSyntax.AssertValid($"SELECT CASE WHEN ({two}) THEN 1 ELSE 0 END;", flavor);

        var emptyParameters = new SqlParameterCollection();
        var none = WriteScope.Render(terms, WriteScope.ContextValues(model, table, terms,
            new Dictionary<string, object?> { ["ids"] = new List<object?>() }), WriteScope.StoredRow, dialect, emptyParameters);
        none.Should().Be("(1 = 0) OR (1 = 0)");
        emptyParameters.Parameters.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrNullKey_FailsClosedWithAccessDenied(bool present)
    {
        var model = Model();
        var table = model.GetTableFromDbName("time_entries");
        var terms = WriteScope.Resolve(model, table);
        var context = Caller(null, "member");
        if (present)
            context["person_id"] = null;

        var act = () => WriteScope.ContextValues(model, table, terms, context);

        act.Should().Throw<BifrostExecutionError>()
            .Where(e => e.ErrorCode == BifrostExecutionError.AccessDeniedCode)
            .WithMessage(WriteScope.MissingContextMessage);
    }

    [Fact]
    public void ContextValue_IsBound_NeverSpliced()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("notes", t => t.WithSchema("public").WithPrimaryKey("id").WithColumn("owner", "varchar")
                .WithMetadata(MetadataKeys.Policy.WriteScope, "owner = {sub}"))
            .Build();
        var table = model.GetTableFromDbName("notes");
        var terms = WriteScope.Resolve(model, table);
        var parameters = new SqlParameterCollection();
        const string hostile = "x' OR '1'='1";

        var sql = WriteScope.Render(terms, WriteScope.ContextValues(model, table, terms,
            new Dictionary<string, object?> { ["sub"] = hostile }), WriteScope.StoredRow, PostgresDialect.Instance, parameters);

        sql.Should().NotContain(hostile);
        parameters.Parameters.Single().Value.Should().Be(hostile);
    }

    // ---- the wrap -----------------------------------------------------------------------------

    [Theory]
    [InlineData(MutationType.Insert)]
    [InlineData(MutationType.Update)]
    [InlineData(MutationType.Delete)]
    public async Task Wrap_WithoutTheWriteTransaction_RefusesInsteadOfWavingThrough(MutationType type)
    {
        var model = Model();
        var table = model.GetTableFromDbName("time_entries");
        var wrap = new MutationTransformersWrap();

        var result = await wrap.TransformAsync(table, type,
            new Dictionary<string, object?> { ["id"] = 1, ["person_id"] = 7, ["note"] = "n" },
            new MutationTransformContext { Model = model, UserContext = Caller(7, "member") });

        result.Errors.Should().Equal(WriteScope.DeniedMessage);
        result.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);

        // Control: an exempt caller is not judged at all.
        var exemptResult = await wrap.TransformAsync(table, type,
            new Dictionary<string, object?> { ["id"] = 1, ["person_id"] = 7, ["note"] = "n" },
            new MutationTransformContext { Model = model, UserContext = Caller(7, "admin") });
        exemptResult.Errors.Should().BeEmpty();
    }
}
