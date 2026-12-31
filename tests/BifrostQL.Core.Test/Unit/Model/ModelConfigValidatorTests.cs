using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// Tests for fail-fast metadata validation. The validator runs at the end of
/// <c>DbModelLoader.BuildModel</c>; these tests exercise it directly against
/// fixture-built models (the fixture does not route through the loader).
/// </summary>
public class ModelConfigValidatorTests
{
    [Fact]
    public void Validate_BadComputedColumnDependency_ThrowsWithTableAndValue()
    {
        // Arrange: computed-plugin depends on a column that does not exist.
        var model = DbModelTestFixture.Create()
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Email", "nvarchar")
                .WithMetadata(MetadataKeys.Computed.Provider, "score:Int:risk:depends=Id,nonexistent"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Users").And.Contain("nonexistent")
            .And.Contain(MetadataKeys.Computed.Provider);
    }

    [Fact]
    public void Validate_BadComputedSqlPlaceholder_ThrowsWithTableAndValue()
    {
        // Arrange: computed-sql placeholder references a missing column.
        var model = DbModelTestFixture.Create()
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("First", "nvarchar")
                .WithMetadata(MetadataKeys.Computed.Sql, "full:String:{First} || ' ' || {Last}"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Users").And.Contain("Last")
            .And.Contain(MetadataKeys.Computed.Sql);
    }

    [Fact]
    public void Validate_BadTenantFilterColumn_ThrowsWithTableAndValue()
    {
        // Arrange
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Total", "decimal")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "tenant_id"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders").And.Contain("tenant_id")
            .And.Contain(MetadataKeys.Security.TenantFilter);
    }

    [Fact]
    public void Validate_BadSoftDeleteColumn_ThrowsWithTableAndValue()
    {
        // Arrange
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Total", "decimal")
                .WithMetadata(MetadataKeys.SoftDelete.Column, "deleted_at"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders").And.Contain("deleted_at")
            .And.Contain(MetadataKeys.SoftDelete.Column);
    }

    [Fact]
    public void Validate_SoftDeleteColumn_ByGraphQlNameOnly_Throws()
    {
        // Arrange: the column exists, but soft-delete references its camelCase GraphQL
        // name. Runtime resolves soft-delete through ColumnLookup (the DB name) ONLY, so
        // this would fail at mutation time — the validator must reject it at build.
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("deleted_at", "datetime2", graphQlName: "deletedAt")
                .WithMetadata(MetadataKeys.SoftDelete.Column, "deletedAt"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders").And.Contain("deletedAt")
            .And.Contain(MetadataKeys.SoftDelete.Column);
    }

    [Fact]
    public void Validate_BadAutoFilterColumn_ThrowsWithTableAndValue()
    {
        // Arrange: auto-filter maps a non-existent column to a claim.
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Total", "decimal")
                .WithMetadata(MetadataKeys.Security.AutoFilter, "owner_id:user_id"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders").And.Contain("owner_id")
            .And.Contain(MetadataKeys.Security.AutoFilter);
    }

    [Fact]
    public void Validate_BadStateMachineColumn_ThrowsWithTableAndValue()
    {
        // Arrange: state-machine state column does not exist.
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Total", "decimal")
                .WithMetadata(MetadataKeys.StateMachine.StateColumn, "status")
                .WithMetadata(MetadataKeys.StateMachine.InitialState, "draft")
                .WithMetadata(MetadataKeys.StateMachine.States, "draft,submitted")
                .WithMetadata(MetadataKeys.StateMachine.Transitions, "draft->submitted"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders").And.Contain("status")
            .And.Contain(MetadataKeys.StateMachine.StateColumn);
    }

    [Fact]
    public void Validate_AggregatesMultipleProblems_IntoOneException()
    {
        // Arrange: two distinct problems across two tables.
        var model = DbModelTestFixture.Create()
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "bad_tenant"))
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithMetadata(MetadataKeys.SoftDelete.Column, "bad_deleted"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert: one exception naming both problems.
        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("bad_tenant");
        message.Should().Contain("bad_deleted");
    }

    [Fact]
    public void Validate_ValidModelWithAllConfigs_DoesNotThrow()
    {
        // Arrange: every validated config present and referencing real columns,
        // mixing DB names and GraphQL names to confirm both resolve.
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Audit.UserKey, "user_id")
            .WithModelMetadata(MetadataKeys.RawSql.Enabled, "enabled")
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("tenant_id", "int")
                .WithColumn("owner_id", "int")
                .WithColumn("deleted_at", "datetime2", isNullable: true)
                .WithColumn("deleted_by", "int", isNullable: true)
                .WithColumn("status", "nvarchar")
                .WithColumn("first_name", "nvarchar", graphQlName: "firstName")
                .WithColumn("last_name", "nvarchar", graphQlName: "lastName")
                .WithMetadata(MetadataKeys.Security.TenantFilter, "tenant_id")
                .WithMetadata(MetadataKeys.SoftDelete.Column, "deleted_at")
                .WithMetadata(MetadataKeys.SoftDelete.DeletedBy, "deleted_by")
                .WithMetadata(MetadataKeys.Security.AutoFilter, "owner_id:user_id")
                .WithMetadata(MetadataKeys.Computed.Sql, "fullName:String:{firstName} || ' ' || {lastName}")
                .WithMetadata(MetadataKeys.Computed.Provider, "score:Int:risk:depends=tenant_id,owner_id")
                .WithMetadata(MetadataKeys.StateMachine.StateColumn, "status")
                .WithMetadata(MetadataKeys.StateMachine.InitialState, "draft")
                .WithMetadata(MetadataKeys.StateMachine.States, "draft,submitted")
                .WithMetadata(MetadataKeys.StateMachine.Transitions, "draft->submitted"))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void Validate_RetainKeyWrongCasing_ThrowsHardError()
    {
        // A miscased retention key is silently ignored by the case-sensitive metadata reader,
        // so data would never be purged — a compliance gap. Registering the key in
        // KnownTableKeys makes this a HARD error, not a warning.
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("deleted_at", "datetime2", isNullable: true)
                .WithMetadata(MetadataKeys.SoftDelete.Column, "deleted_at")
                .WithMetadata("Retain", "90d"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders").And.Contain("Retain").And.Contain("casing");
    }

    [Fact]
    public void Validate_BadTtlAnchorColumn_ThrowsWithTableAndKey()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Sessions", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("created_at", "datetime2")
                .WithMetadata(MetadataKeys.Retention.Ttl, "30d after nope"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Sessions").And.Contain("nope")
            .And.Contain(MetadataKeys.Retention.Ttl);
    }

    [Fact]
    public void Validate_ValidRetentionConfig_DoesNotThrow()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("deleted_at", "datetime2", isNullable: true)
                .WithColumn("created_at", "datetime2")
                .WithMetadata(MetadataKeys.SoftDelete.Column, "deleted_at")
                .WithMetadata(MetadataKeys.SoftDelete.HardDeleteRole, "purger")
                .WithMetadata(MetadataKeys.Retention.Retain, "90d"))
            .WithTable("Sessions", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("created_at", "datetime2")
                .WithMetadata(MetadataKeys.Retention.Ttl, "12h after created_at"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    // --- LOW (review-2026-09): numeric write-path metadata must fail at model load ---
    // batch-max-size / bulk-batch-threshold / filtered-update-max-affected previously
    // parsed only per request (BatchMutationPipeline.GetMaxBatchSize et al.), so a typo
    // surfaced as an InvalidOperationException on the first mutation instead of failing
    // model load with an actionable message.

    [Theory]
    [InlineData(MetadataKeys.Batch.MaxSize, "1O0")]
    [InlineData(MetadataKeys.Batch.MaxSize, "0")]
    [InlineData(MetadataKeys.Batch.MaxSize, "-5")]
    [InlineData(MetadataKeys.Batch.BulkThreshold, "soon")]
    [InlineData(MetadataKeys.FilteredUpdate.MaxAffected, "many")]
    [InlineData(MetadataKeys.FilteredUpdate.MaxAffected, "0")]
    public void Validate_InvalidNumericWritePathMetadata_ThrowsWithKey(string key, string value)
    {
        // Arrange
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Total", "decimal")
                .WithMetadata(key, value))
            .Build();

        // Act
        var act = () => ModelConfigValidator.Validate(model);

        // Assert
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders").And.Contain(key).And.Contain(value);
    }

    [Theory]
    [InlineData(MetadataKeys.Batch.MaxSize, "500")]
    [InlineData(MetadataKeys.Batch.BulkThreshold, "0")]  // 0 or negative legally DISABLES the fast path
    [InlineData(MetadataKeys.Batch.BulkThreshold, "-1")]
    [InlineData(MetadataKeys.Batch.BulkThreshold, "50")]
    [InlineData(MetadataKeys.FilteredUpdate.MaxAffected, "100")]
    public void Validate_ValidNumericWritePathMetadata_DoesNotThrow(string key, string value)
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Total", "decimal")
                .WithMetadata(key, value))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    // Runtime backstops: even with validation at load, a model built from a source that
    // skips the validator must still fail the request — as a wire-safe
    // BifrostExecutionError, not a raw InvalidOperationException.
    [Fact]
    public void GetMaxBatchSize_InvalidMetadata_ThrowsBifrostExecutionError()
    {
        var table = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithMetadata(MetadataKeys.Batch.MaxSize, "1O0"))
            .Build().Tables.Single();

        var act = () => BifrostQL.Core.Resolvers.BatchMutationPipeline.GetMaxBatchSize(table);

        act.Should().Throw<BifrostQL.Core.Resolvers.BifrostExecutionError>()
            .Which.Message.Should().Contain(MetadataKeys.Batch.MaxSize);
    }

    [Fact]
    public void GetBulkThreshold_InvalidMetadata_ThrowsBifrostExecutionError()
    {
        var table = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithMetadata(MetadataKeys.Batch.BulkThreshold, "soon"))
            .Build().Tables.Single();

        var act = () => BifrostQL.Core.Resolvers.BulkBatch.BulkBatchPlanBuilder.GetBulkThreshold(table);

        act.Should().Throw<BifrostQL.Core.Resolvers.BifrostExecutionError>()
            .Which.Message.Should().Contain(MetadataKeys.Batch.BulkThreshold);
    }

    [Fact]
    public void FilteredUpdateMaxAffected_InvalidMetadata_ThrowsBifrostExecutionError()
    {
        var table = DbModelTestFixture.Create()
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithMetadata(MetadataKeys.FilteredUpdate.MaxAffected, "many"))
            .Build().Tables.Single();

        var act = () => BifrostQL.Core.Modules.FilteredUpdateConfig.MaxAffected(table);

        act.Should().Throw<BifrostQL.Core.Resolvers.BifrostExecutionError>()
            .Which.Message.Should().Contain(MetadataKeys.FilteredUpdate.MaxAffected);
    }

    // --- M7 (review-2026-09): deferrable requires history to record update+delete ---
    // HistoryMutationHook captures the before-image only for operations the table's
    // history records; on a deferrable table whose history omits update or delete,
    // DeferredDeltaMutationHook then throws "No before-image was captured" on EVERY
    // update/delete — a load-time misconfiguration surfacing per request.

    private static void WithHistoryContractColumns(DbModelTestFixture.TableBuilder t)
    {
        t.WithSchema("dbo").WithPrimaryKey(MetadataKeys.History.Column.Id);
        foreach (var col in MetadataKeys.History.HistoryColumns)
        {
            if (string.Equals(col, MetadataKeys.History.Column.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            t.WithColumn(col, "nvarchar", isNullable: true);
        }
    }

    private static void WithChangeSetColumns(DbModelTestFixture.TableBuilder t)
    {
        t.WithSchema("dbo").WithPrimaryKey(MetadataKeys.Deferred.ChangeSet.Column.Id);
        foreach (var col in MetadataKeys.Deferred.ChangeSet.Columns)
        {
            if (string.Equals(col, MetadataKeys.Deferred.ChangeSet.Column.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            t.WithColumn(col, "nvarchar", isNullable: true);
        }
    }

    private static void WithChangeSetDeltaColumns(DbModelTestFixture.TableBuilder t)
    {
        t.WithSchema("dbo").WithPrimaryKey(MetadataKeys.Deferred.ChangeSetDelta.Column.Id);
        foreach (var col in MetadataKeys.Deferred.ChangeSetDelta.Columns)
        {
            if (string.Equals(col, MetadataKeys.Deferred.ChangeSetDelta.Column.Id, StringComparison.OrdinalIgnoreCase))
                continue;
            t.WithColumn(col, "nvarchar", isNullable: true);
        }
    }

    // A fully valid deferrable model except for the history operation subset under
    // test: concurrency token, history target, and both deferred stores all satisfy
    // their contracts, so only the op-subset guard can fail validation.
    private static IDbModel BuildDeferrableModel(string historyOps, bool withToken = true)
        => DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.History.Table, "dbo.__history")
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithColumn("version", "int", isNullable: true)
                .WithMetadata(MetadataKeys.Deferred.Deferrable, MetadataKeys.Deferred.Enabled)
                .WithMetadata(MetadataKeys.Deferred.UndoWindow, "90d")
                .WithMetadata(withToken ? MetadataKeys.Concurrency.Token : "label", "version")
                .WithMetadata(MetadataKeys.History.Enabled, historyOps))
            .WithTable("__history", WithHistoryContractColumns)
            .WithTable("change_sets", WithChangeSetColumns)
            .WithTable("change_set_deltas", WithChangeSetDeltaColumns)
            .Build();

    [Theory]
    [InlineData("insert,delete")] // update not recorded: no before-image for updates
    [InlineData("insert,update")] // delete not recorded: no before-image for deletes
    [InlineData("insert")]        // neither recorded
    public void Validate_Deferrable_HistoryMissingUpdateOrDeleteOp_Throws(string historyOps)
    {
        var model = BuildDeferrableModel(historyOps);

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders")
            .And.Contain(MetadataKeys.Deferred.Deferrable)
            .And.Contain(MetadataKeys.History.Enabled)
            .And.Contain("update").And.Contain("delete");
    }

    // Undo matches an inserted row by its primary key and the captured concurrency token
    // alone (DeferredUndoEngine), so the token is the only drift check an undo has: a
    // deferrable table without one must fail model load, not undo blind.
    [Fact]
    public void Validate_Deferrable_WithoutConcurrencyToken_Throws()
    {
        var model = BuildDeferrableModel("enabled", withToken: false);

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("dbo.Orders")
            .And.Contain(MetadataKeys.Deferred.Deferrable)
            .And.Contain($"requires '{MetadataKeys.Concurrency.Token}'");
    }

    [Theory]
    [InlineData("update,delete")]
    [InlineData("enabled")] // all operations
    public void Validate_Deferrable_HistoryRecordsUpdateAndDelete_DoesNotThrow(string historyOps)
    {
        var model = BuildDeferrableModel(historyOps);

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    // ---- policy-self-deny / policy-self-column (S6b) ----

    private static DbModelTestFixture SelfDenyModel(string selfDeny, string? selfColumn, bool withUserIdColumn)
    {
        return DbModelTestFixture.Create().WithTable("users", t =>
        {
            t.WithSchema("public").WithPrimaryKey("id")
                .WithColumn("permission_profile_id", "int")
                .WithMetadata(MetadataKeys.Policy.Actions, "read,update")
                .WithMetadata(MetadataKeys.Policy.SelfDeny, selfDeny);
            if (withUserIdColumn)
                t.WithColumn("user_id", "int");
            if (selfColumn is not null)
                t.WithMetadata(MetadataKeys.Policy.SelfColumn, selfColumn);
        });
    }

    [Fact]
    public void Validate_SelfDenyNamesMissingColumn_Throws()
    {
        var model = SelfDenyModel("permission_profile_id, nonexistent", "id", withUserIdColumn: false).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("public.users").And.Contain("nonexistent")
            .And.Contain(MetadataKeys.Policy.SelfDeny);
    }

    [Fact]
    public void Validate_SelfColumnNamesMissingColumn_Throws()
    {
        var model = SelfDenyModel("permission_profile_id", "owner_id", withUserIdColumn: false).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("public.users").And.Contain("owner_id")
            .And.Contain(MetadataKeys.Policy.SelfColumn);
    }

    [Fact]
    public void Validate_DefaultSelfColumnUserIdMissing_Throws()
    {
        // No policy-self-column: the effective self column is the user_id default,
        // and a table without that column cannot express the rule — fail at load.
        var model = SelfDenyModel("permission_profile_id", selfColumn: null, withUserIdColumn: false).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("public.users").And.Contain("user_id")
            .And.Contain(MetadataKeys.Policy.SelfColumn);
    }

    [Fact]
    public void Validate_SelfDenyWithExistingColumns_Passes()
    {
        var model = SelfDenyModel("permission_profile_id", selfColumn: null, withUserIdColumn: true).Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().NotThrow();
    }

    // ---- writable-values literal coercibility (S6a follow-up) ----

    private static IDbModel WritableValuesModel(string columnType, string literals) =>
        DbModelTestFixture.Create().WithTable("profiles", t => t
            .WithSchema("public").WithPrimaryKey("id").WithColumn("level", columnType)
            .WithMetadata(MetadataKeys.Policy.Actions, "create,update")
            .WithColumnMetadata("level", MetadataKeys.Policy.WritableValues, literals))
            .Build();

    [Theory]
    [InlineData("int", "false")]
    [InlineData("boolean", "banana")]
    public void Validate_WritableValuesLiteralNotCoercible_ThrowsNamingKeyColumnAndLiteral(
        string columnType, string literal)
    {
        // A literal the coercer cannot convert to the column type would otherwise load
        // fine and throw on every write; fail at load, naming what to fix.
        var act = () => ModelConfigValidator.Validate(WritableValuesModel(columnType, literal));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("public.profiles")
            .And.Contain(MetadataKeys.Policy.WritableValues)
            .And.Contain("level")
            .And.Contain(literal);
    }

    [Theory]
    [InlineData("int", "0, 1")]
    [InlineData("boolean", "false")]
    public void Validate_WritableValuesLiteralsCoercible_Passes(string columnType, string literals)
    {
        var act = () => ModelConfigValidator.Validate(WritableValuesModel(columnType, literals));

        act.Should().NotThrow();
    }
    private static IDbModel MaxQueryRowsModel(string maxQueryRows) =>
        DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Model.MaxQueryRows, maxQueryRows)
            .WithTable("Users", t => t.WithSchema("dbo").WithPrimaryKey("Id"))
            .Build();

    [Theory]
    [InlineData("1")]
    [InlineData("0")]
    public void Validate_MaxQueryRowsBelowTwo_ThrowsNamingTheKey(string maxQueryRows)
    {
        // A ceiling of 1 leaves a probe page of 0 rows (the one fetched row is the
        // truncation sentinel), so OData and gRPC List return an empty page with no
        // continuation. Reject it at load, like a non-positive value.
        var act = () => ModelConfigValidator.Validate(MaxQueryRowsModel(maxQueryRows));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(":root")
            .And.Contain(MetadataKeys.Model.MaxQueryRows)
            .And.Contain($"'{maxQueryRows}'");
    }

    [Fact]
    public void Validate_MaxQueryRowsOfTwo_Passes()
    {
        var act = () => ModelConfigValidator.Validate(MaxQueryRowsModel("2"));

        act.Should().NotThrow();
    }
    [Theory]
    [InlineData("sp-include")]
    [InlineData("sp-exclude")]
    [InlineData("stored-procedure-role")]
    public void Validate_RetiredStoredProcedureKey_FailsAsUnrecognized(string key)
    {
        // BifrostQL never loaded stored procedures; these keys were accepted and did nothing.
        // With the inert model removed they are unknown keys, so a config still setting one
        // fails at load instead of implying procedures are filtered or role-gated.
        var model = DbModelTestFixture.Create()
            .WithTable("Users", t => t.WithSchema("dbo").WithPrimaryKey("Id"))
            .WithModelMetadata(key, ".*")
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain($":root [{key}]: unrecognized database metadata key");
    }
}
