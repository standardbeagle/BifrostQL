using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// Fail-fast validation coverage for the temporal-history metadata contract (slice 1).
/// A history-enabled table must resolve to an existing history table — its own
/// <c>history-table</c> override or the model-level shared default — that carries the
/// full history column contract. Otherwise the diff writer (a later slice) would abort
/// a real production write on the first mutation instead of failing at model load.
/// </summary>
public class HistoryMetadataValidationTests
{
    // Builds a fixture table carrying every column of the history contract. Mirrors the
    // documented DDL; the same shape serves a shared or a per-table history table.
    private static void WithHistoryColumns(DbModelTestFixture.TableBuilder t)
    {
        t.WithSchema("dbo").WithPrimaryKey(MetadataKeys.History.Column.Id);
        foreach (var col in MetadataKeys.History.HistoryColumns)
        {
            if (string.Equals(col, MetadataKeys.History.Column.Id, StringComparison.OrdinalIgnoreCase))
                continue; // added as PK above
            t.WithColumn(col, "nvarchar", isNullable: true);
        }
    }

    [Fact]
    public void Validate_SharedHistoryTable_DoesNotThrow()
    {
        // Arrange: orders records history; the model-level shared __history table exists.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithColumn("Total", "decimal")
                .WithMetadata(MetadataKeys.History.Enabled, MetadataKeys.History.AllOperations)
                .WithMetadata(MetadataKeys.History.Columns, "Status,Total"))
            .WithTable("__history", WithHistoryColumns)
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_PerTableHistoryTableOverride_DoesNotThrow()
    {
        // Arrange: no model-level default; orders points at its own history table.
        var model = DbModelTestFixture.Create()
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update")
                .WithMetadata(MetadataKeys.History.Table, "dbo.orders_history"))
            .WithTable("orders_history", WithHistoryColumns)
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_HistoryWithoutAnyHistoryTable_Throws()
    {
        // Arrange: opted in, but neither the table nor the model names a target.
        var model = DbModelTestFixture.Create()
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.History.Table)
            .And.Contain("nowhere to be written");
    }

    [Fact]
    public void Validate_HistoryTableDoesNotExist_Throws()
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.__history").And.Contain("does not name an existing table");
    }

    [Fact]
    public void Validate_HistoryTableInWrongSchema_Throws_NoNameOnlyFallback()
    {
        // Arrange: history-table names dbo.__history, but the only __history table lives in
        // the 'audit' schema. A name-only fallback would silently record the trail into the
        // wrong schema's table while reporting success.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", t =>
            {
                t.WithSchema("audit").WithPrimaryKey(MetadataKeys.History.Column.Id);
                foreach (var col in MetadataKeys.History.HistoryColumns)
                {
                    if (string.Equals(col, MetadataKeys.History.Column.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    t.WithColumn(col, "nvarchar", isNullable: true);
                }
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.__history").And.Contain("does not name an existing table");
    }

    [Fact]
    public void Validate_HistoryTableMissingColumn_ThrowsNamingColumn()
    {
        // Arrange: history table exists but has no 'changed_columns' column, so the diff
        // writer would fail on the first tracked mutation.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey(MetadataKeys.History.Column.Id);
                foreach (var col in MetadataKeys.History.HistoryColumns)
                {
                    if (string.Equals(col, MetadataKeys.History.Column.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(col, MetadataKeys.History.Column.ChangedColumns, StringComparison.OrdinalIgnoreCase)) continue; // hole
                    t.WithColumn(col, "nvarchar", isNullable: true);
                }
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("missing required").And.Contain(MetadataKeys.History.Column.ChangedColumns);
    }

    [Fact]
    public void Validate_HistoryEnabledTableWithoutPrimaryKey_Throws()
    {
        // Arrange: the table opts into history but has no key column. The writer names
        // every trail row by the full primary key, so at runtime every insert would fail
        // at read-back and every update/delete would be vetoed — the config is unusable
        // and must be rejected at model load.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", WithHistoryColumns)
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.orders").And.Contain("primary-key");
    }

    [Fact]
    public void Validate_DuplicateHistoryColumns_Throws()
    {
        // Arrange: 'status' is listed twice (differing only in case). The writer projects
        // images into a case-insensitive dictionary keyed by the tracked columns, so the
        // duplicate would crash every recorded write; reject it at model load instead of
        // silently deduplicating a config whose intent is ambiguous.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update")
                .WithMetadata(MetadataKeys.History.Columns, "status,Status"))
            .WithTable("__history", WithHistoryColumns)
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("orders").And.Contain("Status").And.Contain("more than once");
    }

    [Fact]
    public void Validate_HistoryColumnDoesNotExist_Throws()
    {
        // Arrange: history-columns names a column the table does not have; its changes
        // would silently never be recorded.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update")
                .WithMetadata(MetadataKeys.History.Columns, "Status,statuss"))
            .WithTable("__history", WithHistoryColumns)
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("statuss").And.Contain(MetadataKeys.History.Columns);
    }

    [Fact]
    public void Validate_HistoryTableIsTheTrackedTableItself_Throws()
    {
        // Arrange: self-reference — every recorded change would write into the table it tracks.
        var model = DbModelTestFixture.Create()
            .WithTable("orders", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey(MetadataKeys.History.Column.Id);
                foreach (var col in MetadataKeys.History.HistoryColumns)
                {
                    if (string.Equals(col, MetadataKeys.History.Column.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    t.WithColumn(col, "nvarchar", isNullable: true);
                }
                t.WithMetadata(MetadataKeys.History.Enabled, "update")
                 .WithMetadata(MetadataKeys.History.Table, "dbo.orders");
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("names the tracked table itself");
    }

    [Fact]
    public void Validate_HistoryTableItselfRecordsHistory_Throws()
    {
        // Arrange: the shared history table is itself history-enabled — writing a history
        // row would record a change of its own, recursing into the trail.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", t =>
            {
                WithHistoryColumns(t);
                t.WithMetadata(MetadataKeys.History.Enabled, "update");
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("cannot be tracked");
    }

    [Fact]
    public void Validate_HistoryColumnsWithoutHistoryOptIn_Throws()
    {
        // Arrange: history-columns without 'history' records nothing — the author believes
        // the table is tracked and it is not.
        var model = DbModelTestFixture.Create()
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Columns, "Status"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.History.Columns)
            .And.Contain($"set without '{MetadataKeys.History.Enabled}'");
    }

    [Fact]
    public void Validate_TenantFilteredTable_HistoryTableCarriesTenantColumn_DoesNotThrow()
    {
        // Arrange: orders is tenant-filtered and its history table carries the same
        // tenant column, so trail rows can materialize the scope value.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithColumn("TenantId", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "TenantId")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", t =>
            {
                WithHistoryColumns(t);
                t.WithColumn("TenantId", "int", isNullable: true);
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_TenantFilteredTable_HistoryTableMissingTenantColumn_Throws()
    {
        // Arrange: orders is tenant-filtered, but the history table has no TenantId
        // column, so its trail rows could not carry the scope value that history reads
        // will be authorized by. The error must name the tracked table, the history
        // table, and the missing column.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithColumn("TenantId", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "TenantId")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", WithHistoryColumns)
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.orders")
            .And.Contain("dbo.__history")
            .And.Contain("TenantId")
            .And.Contain(MetadataKeys.Security.TenantFilter);
    }

    [Fact]
    public void Validate_SharedHistoryTable_CarryingEveryTenantColumnName_DoesNotThrow()
    {
        // Arrange: two tenant-filtered tables with DIFFERENT tenant column names share
        // one history table that carries both columns (nullable) — valid.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("TenantId", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "TenantId")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("customers", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("OrgId", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "OrgId")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", t =>
            {
                WithHistoryColumns(t);
                t.WithColumn("TenantId", "int", isNullable: true);
                t.WithColumn("OrgId", "int", isNullable: true);
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_SharedHistoryTable_MissingOneTenantColumnName_Throws_WithOverrideGuidance()
    {
        // Arrange: the shared history table carries orders' TenantId but not customers'
        // OrgId. The error must name the missing column and point at the per-table
        // history-table override as the way out.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("TenantId", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "TenantId")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("customers", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("OrgId", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "OrgId")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", t =>
            {
                WithHistoryColumns(t);
                t.WithColumn("TenantId", "int", isNullable: true);
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.customers")
            .And.Contain("OrgId")
            .And.Contain(MetadataKeys.History.Table);
    }

    [Fact]
    public void Validate_NonTenantHistoryTable_RequiresNoScopeColumn()
    {
        // A tracked table without tenant-filter metadata needs nothing extra on its
        // history table — the base contract alone is sufficient.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", WithHistoryColumns)
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_TenantColumnNamedLikeAContractColumn_Throws()
    {
        // Arrange: the tracked table's tenant column is literally named 'op' — one of
        // the fixed history contract names. Materializing it would silently overwrite
        // the trail row's own 'op' value, so the config must be rejected even though
        // the target trivially "has" a column of that name. A per-table history-table
        // override cannot help: the contract names are the same on every target.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithColumn("op", "int")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "op")
                .WithMetadata(MetadataKeys.History.Enabled, "update"))
            .WithTable("__history", WithHistoryColumns)
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.orders")
            .And.Contain(MetadataKeys.Security.TenantFilter)
            .And.Contain("'op'")
            .And.Contain("history column contract")
            .And.Contain("Rename the tenant column or disable history");
    }

    [Fact]
    public void Validate_NoHistoryConfigured_HistoryTableOptional()
    {
        // No table opts in → a history table is not required and validation passes.
        var model = DbModelTestFixture.Create()
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_HistoryTableWithBadPolicyAction_ReportsTheCombinedList()
    {
        // The history pass re-reads the table's policy. A bad policy-actions token is already
        // in the error list (ValidatePolicy); the re-read must not throw the collector's raw
        // exception over the combined report, which would drop the second problem below.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Status", "nvarchar")
                .WithMetadata(MetadataKeys.History.Enabled, MetadataKeys.History.AllOperations)
                .WithMetadata(MetadataKeys.Policy.Actions, "reed"))
            .WithTable("__history", WithHistoryColumns)
            .WithTable("invoices", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithMetadata(MetadataKeys.Policy.SelfColumn, "no_such_column")
                .WithMetadata(MetadataKeys.Policy.SelfDeny, "Id"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().StartWith("Invalid BifrostQL metadata configuration:")
            .And.Contain("reed")
            .And.Contain("no_such_column");
    }

    // orders filtered on region, recorded in a history table with the given extra columns.
    private static IDbModel AutoFilteredOrders(
        string filter, string? requireScope = null, Action<DbModelTestFixture.TableBuilder>? historyTable = null)
    {
        var fixture = DbModelTestFixture.Create().WithModelMetadata(MetadataKeys.History.Table, "dbo.__history");
        if (requireScope is not null)
            fixture = fixture.WithModelMetadata(MetadataKeys.History.RequireScope, requireScope);
        return fixture
            .WithTable("orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Region", "nvarchar", isNullable: true)
                .WithColumn("Op", "nvarchar", isNullable: true)
                .WithMetadata(MetadataKeys.Security.AutoFilter, filter)
                .WithMetadata(MetadataKeys.History.Enabled, MetadataKeys.History.AllOperations))
            .WithTable("__history", t =>
            {
                WithHistoryColumns(t);
                historyTable?.Invoke(t);
            })
            .Build();
    }

    [Theory]
    [InlineData("Region:region", "'Region'")]
    [InlineData("Region:region | Op:ops", "'Region', 'Op'")]
    public void AutoFilteredTable_HistoryTableWithoutItsColumns_IsAnAdvisory_AndAnErrorWhenScopeIsRequired(string filter, string columns)
    {
        var lenient = AutoFilteredOrders(filter);
        ModelConfigValidator.Validate(lenient);
        ModelConfigValidator.HistoryScopeAdvisories(lenient).Should().ContainSingle()
            .Which.Should().Contain("dbo.orders").And.Contain("dbo.__history").And.Contain(columns)
            .And.Contain(MetadataKeys.History.RequireScope);

        var strict = () => ModelConfigValidator.Validate(AutoFilteredOrders(filter, "enabled"));
        strict.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("dbo.orders").And.Contain(columns);
    }

    [Fact]
    public void AutoFilteredTable_ColumnNamedLikeAContractColumn_IsNotCarried()
    {
        // The history table has an 'op' column: the contract's, not the row's.
        var model = AutoFilteredOrders("Op:ops");
        ModelConfigValidator.HistoryScopeAdvisories(model).Should().ContainSingle().Which.Should().Contain("'Op'");
    }

    [Fact]
    public void AutoFilteredTable_HistoryTableThatCarriesOrFiltersTheScope_HasNoAdvisory()
    {
        var models = new[]
        {
            AutoFilteredOrders("Region:region", "enabled", t => t.WithColumn("region", "nvarchar", isNullable: true)),
            AutoFilteredOrders("Region:region", "enabled", t => t
                .WithColumn("area", "nvarchar", isNullable: true).WithMetadata(MetadataKeys.Security.AutoFilter, "area:area")),
        };
        foreach (var model in models)
        {
            ModelConfigValidator.Validate(model);
            ModelConfigValidator.HistoryScopeAdvisories(model).Should().BeEmpty();
        }
    }

    [Fact]
    public void RequireScope_ThatIsNotASwitch_Throws()
    {
        var act = () => ModelConfigValidator.Validate(AutoFilteredOrders("Region:region", "maybe"));
        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(MetadataKeys.History.RequireScope);
    }

    [Fact]
    public void AutoFilteredTable_ScopeColumnThatCannotTakeEveryValue_IsNotCarried()
    {
        foreach (var historyTable in new Action<DbModelTestFixture.TableBuilder>[]
                 {
                     t => t.WithColumn("region", "nvarchar", isNullable: false),
                     t => t.WithColumn("region", "int", isNullable: true),
                 })
            ModelConfigValidator.HistoryScopeAdvisories(AutoFilteredOrders("Region:region", historyTable: historyTable))
                .Should().ContainSingle().Which.Should().Contain("'Region'");
    }

    [Fact]
    public void ProfileThatStopsTheTrailFromFollowingTheAutoFilter_Widens()
    {
        static void Carrying(DbModelTestFixture.TableBuilder t) => t.WithColumn("region", "nvarchar", isNullable: true);
        var scoped = AutoFilteredOrders("Region:region", historyTable: Carrying);
        var replaced = AutoFilteredOrders("Region:region", historyTable: t =>
        {
            Carrying(t);
            t.WithMetadata(MetadataKeys.Security.AutoFilter, "actor:sub");
        });

        BifrostQL.Core.Schema.ProfileOverlayGuard.FindWidening(scoped, scoped).Should().BeEmpty();
        BifrostQL.Core.Schema.ProfileOverlayGuard.FindWidening(scoped, replaced)
            .Should().ContainSingle().Which.Should().Contain("dbo.orders").And.Contain(MetadataKeys.Security.AutoFilter);
    }

    [Theory]
    [InlineData(null, null, "tenant_id : Int!")]
    [InlineData("tenant_id", null, "tenant_id : Int\n")]
    [InlineData("tenant_id", "guest", "tenant_id : Int\n")]
    public void HistoryTableColumn_IsNullableWhenTheTrackedTableWithholdsIt(string? readDeny, string? deniedRoles, string field)
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("orders", t =>
            {
                t.WithSchema("dbo").WithPrimaryKey("Id").WithColumn("tenant_id", "int")
                    .WithMetadata(MetadataKeys.History.Enabled, MetadataKeys.History.AllOperations);
                if (readDeny is not null)
                    t.WithMetadata(MetadataKeys.Policy.ReadDeny, readDeny);
                if (deniedRoles is not null)
                    t.WithMetadata(MetadataKeys.Policy.ReadDenyRoles, deniedRoles);
            })
            .WithTable("__history", t =>
            {
                WithHistoryColumns(t);
                t.WithColumn("tenant_id", "int");
            })
            .Build();

        var sdl = new BifrostQL.Core.Schema.TableSchemaGenerator(model.GetTableFromDbName("__history")).GetTableTypeDefinition(model);
        sdl.ReplaceLineEndings("\n").Should().Contain(field);
    }
}
