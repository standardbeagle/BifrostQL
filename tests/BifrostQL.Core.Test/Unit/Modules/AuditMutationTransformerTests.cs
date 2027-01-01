using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.QueryModel.TestFixtures;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

public class AuditMutationTransformerTests
{
    #region Insert Tests

    [Fact]
    public async Task Insert_SetsCreatedOnTimestamp()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, EmptyUserContext()));

        Assert.True(data.ContainsKey("created_at"));
        Assert.IsType<DateTime>(data["created_at"]);
        var timestamp = (DateTime)data["created_at"]!;
        Assert.Equal(DateTimeKind.Utc, timestamp.Kind);
    }

    [Fact]
    public async Task Insert_SetsUpdatedOnTimestamp()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, EmptyUserContext()));

        Assert.True(data.ContainsKey("updated_at"));
        Assert.IsType<DateTime>(data["updated_at"]);
    }

    [Fact]
    public async Task Insert_SetsCreatedByFromUserContext()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, UserContextWithId("user-42")));

        Assert.Equal("user-42", data["created_by_user_id"]);
    }

    [Fact]
    public async Task Insert_SetsUpdatedByFromUserContext()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, UserContextWithId("user-42")));

        Assert.Equal("user-42", data["updated_by_user_id"]);
    }

    [Fact]
    public async Task Insert_OverwritesClientProvidedTimestamp()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var spoofedTime = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var data = new Dictionary<string, object?>
        {
            ["Name"] = "Alice",
            ["created_at"] = spoofedTime
        };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, EmptyUserContext()));

        var actual = (DateTime)data["created_at"]!;
        Assert.NotEqual(spoofedTime, actual);
        Assert.True(actual > spoofedTime);
    }

    [Fact]
    public async Task Insert_OverwritesClientProvidedUserColumn()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?>
        {
            ["Name"] = "Alice",
            ["created_by_user_id"] = "spoofed-user"
        };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, UserContextWithId("real-user")));

        Assert.Equal("real-user", data["created_by_user_id"]);
    }

    [Fact]
    public async Task Insert_DoesNotSetUserColumnsWhenNoAuditKey()
    {
        var model = CreateAuditModelWithoutAuditKey();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, UserContextWithId("user-42")));

        Assert.False(data.ContainsKey("created_by_user_id"));
        Assert.False(data.ContainsKey("updated_by_user_id"));
    }

    [Fact]
    public async Task Insert_SetsTimestampsEvenWithoutAuditKey()
    {
        var model = CreateAuditModelWithoutAuditKey();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, EmptyUserContext()));

        Assert.True(data.ContainsKey("created_at"));
        Assert.True(data.ContainsKey("updated_at"));
    }

    [Fact]
    public async Task Insert_DoesNotSetDeletedColumns()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, UserContextWithId("user-42")));

        Assert.False(data.ContainsKey("deleted_at"));
        Assert.False(data.ContainsKey("deleted_by_user_id"));
    }

    [Fact]
    public async Task Insert_ReturnsNoErrors()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        var result = await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, EmptyUserContext()));

        Assert.Empty(result.Errors);
        Assert.Equal(MutationType.Insert, result.MutationType);
    }

    [Fact]
    public async Task Insert_HandlesNullUserContextValueGracefully()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };
        var userContext = new Dictionary<string, object?> { ["id"] = null };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, userContext));

        Assert.Null(data["created_by_user_id"]);
    }

    [Fact]
    public async Task Insert_HandlesMissingAuditKeyInUserContext()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };
        var userContext = new Dictionary<string, object?> { ["other_key"] = "value" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, userContext));

        Assert.Null(data["created_by_user_id"]);
    }

    #endregion

    #region Update Tests

    [Fact]
    public async Task Update_SetsUpdatedOnTimestamp()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Bob" };

        await transformer.TransformAsync(table, MutationType.Update, data, Context(model, EmptyUserContext()));

        Assert.True(data.ContainsKey("updated_at"));
        Assert.IsType<DateTime>(data["updated_at"]);
    }

    [Fact]
    public async Task Update_SetsUpdatedByFromUserContext()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Bob" };

        await transformer.TransformAsync(table, MutationType.Update, data, Context(model, UserContextWithId("user-99")));

        Assert.Equal("user-99", data["updated_by_user_id"]);
    }

    [Fact]
    public async Task Update_DoesNotSetCreatedColumns()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Bob" };

        await transformer.TransformAsync(table, MutationType.Update, data, Context(model, UserContextWithId("user-99")));

        Assert.False(data.ContainsKey("created_at"));
        Assert.False(data.ContainsKey("created_by_user_id"));
    }

    [Fact]
    public async Task Update_DropsClientProvidedCreatedColumns()
    {
        // created-on/created-by are stamped once, on insert. An update that carries them is a
        // client rewriting who created the row and when; the transformer must not let it through.
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?>
        {
            ["Name"] = "Bob",
            ["created_at"] = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            ["created_by_user_id"] = "spoofed-user",
        };

        await transformer.TransformAsync(table, MutationType.Update, data, Context(model, UserContextWithId("user-99")));

        Assert.False(data.ContainsKey("created_at"));
        Assert.False(data.ContainsKey("created_by_user_id"));
        Assert.Equal("Bob", data["Name"]);
    }

    [Fact]
    public async Task Update_DoesNotSetDeletedColumns()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Bob" };

        await transformer.TransformAsync(table, MutationType.Update, data, Context(model, UserContextWithId("user-99")));

        Assert.False(data.ContainsKey("deleted_at"));
        Assert.False(data.ContainsKey("deleted_by_user_id"));
    }

    [Fact]
    public async Task Update_OverwritesClientProvidedTimestamp()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var spoofedTime = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var data = new Dictionary<string, object?>
        {
            ["Name"] = "Bob",
            ["updated_at"] = spoofedTime
        };

        await transformer.TransformAsync(table, MutationType.Update, data, Context(model, EmptyUserContext()));

        var actual = (DateTime)data["updated_at"]!;
        Assert.NotEqual(spoofedTime, actual);
    }

    [Fact]
    public async Task Update_ReturnsNoErrors()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Bob" };

        var result = await transformer.TransformAsync(table, MutationType.Update, data, Context(model, EmptyUserContext()));

        Assert.Empty(result.Errors);
        Assert.Equal(MutationType.Update, result.MutationType);
    }

    #endregion

    #region Delete Tests

    [Fact]
    public async Task Delete_SetsUpdatedOnTimestamp()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, EmptyUserContext()));

        Assert.True(data.ContainsKey("updated_at"));
        Assert.IsType<DateTime>(data["updated_at"]);
    }

    [Fact]
    public async Task Delete_SetsDeletedOnTimestamp()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, EmptyUserContext()));

        Assert.True(data.ContainsKey("deleted_at"));
        Assert.IsType<DateTime>(data["deleted_at"]);
    }

    [Fact]
    public async Task Delete_SetsUpdatedByFromUserContext()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, UserContextWithId("admin-1")));

        Assert.Equal("admin-1", data["updated_by_user_id"]);
    }

    [Fact]
    public async Task Delete_SetsDeletedByFromUserContext()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, UserContextWithId("admin-1")));

        Assert.Equal("admin-1", data["deleted_by_user_id"]);
    }

    [Fact]
    public async Task Delete_DoesNotSetCreatedColumns()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, UserContextWithId("admin-1")));

        Assert.False(data.ContainsKey("created_at"));
        Assert.False(data.ContainsKey("created_by_user_id"));
    }

    [Fact]
    public async Task Delete_ReturnsNoErrors()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        var result = await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, EmptyUserContext()));

        Assert.Empty(result.Errors);
        Assert.Equal(MutationType.Delete, result.MutationType);
    }

    #endregion

    #region Table Without Audit Columns

    [Fact]
    public void AppliesTo_NoAuditColumns_ReturnsFalse()
    {
        var model = StandardTestFixtures.SimpleUsers();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");

        Assert.False(transformer.AppliesTo(table, MutationType.Insert, Context(model, EmptyUserContext())));
        Assert.False(transformer.AppliesTo(table, MutationType.Update, Context(model, EmptyUserContext())));
        Assert.False(transformer.AppliesTo(table, MutationType.Delete, Context(model, EmptyUserContext())));
    }

    [Fact]
    public void AppliesTo_WithAuditColumns_ReturnsTrue()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");

        Assert.True(transformer.AppliesTo(table, MutationType.Insert, Context(model, EmptyUserContext())));
        Assert.True(transformer.AppliesTo(table, MutationType.Update, Context(model, EmptyUserContext())));
        Assert.True(transformer.AppliesTo(table, MutationType.Delete, Context(model, EmptyUserContext())));
    }

    [Fact]
    public async Task Insert_NoAuditColumns_DataUnchanged()
    {
        var model = StandardTestFixtures.SimpleUsers();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, UserContextWithId("user-1")));

        Assert.Single(data);
        Assert.Equal("Alice", data["Name"]);
    }

    [Fact]
    public async Task Update_NoAuditColumns_DataUnchanged()
    {
        var model = StandardTestFixtures.SimpleUsers();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Bob" };

        await transformer.TransformAsync(table, MutationType.Update, data, Context(model, UserContextWithId("user-1")));

        Assert.Single(data);
        Assert.Equal("Bob", data["Name"]);
    }

    [Fact]
    public async Task Delete_NoAuditColumns_DataUnchanged()
    {
        var model = StandardTestFixtures.SimpleUsers();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, UserContextWithId("user-1")));

        Assert.Single(data);
        Assert.Equal(1, data["Id"]);
    }

    #endregion

    #region Module Metadata

    [Fact]
    public void ModuleName_IsAudit()
    {
        Assert.Equal("audit", new AuditMutationTransformer().ModuleName);
    }

    [Fact]
    public void Priority_RunsBeforeSoftDeleteConversion()
    {
        // Audit must run before the soft-delete transformer (priority 100) so it sees
        // the original DELETE intent and stamps deleted-* before DELETE→UPDATE rewrite.
        var priority = new AuditMutationTransformer().Priority;
        Assert.True(priority < 100, "audit must precede soft-delete (100)");
    }

    #endregion

    #region Soft-Delete Pipeline Interaction

    [Fact]
    public async Task Pipeline_SoftDeleteWithAudit_StampsDeletedColumnsOnDelete()
    {
        // Regression: in the legacy IMutationModule system, audit's Delete() ran on the
        // soft-delete (DELETE→UPDATE) path and stamped deleted-*. The transformer port
        // must preserve that — audit (50) runs before soft-delete (100), so a DELETE on a
        // soft-delete + audit table still stamps deleted_at/deleted_by even though the
        // mutation is ultimately rewritten to an UPDATE.
        var model = CreateSoftDeleteAuditModel();
        var table = model.GetTableFromDbName("Users");
        var pipeline = new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[]
            {
                new SoftDeleteMutationTransformer(),
                new AuditMutationTransformer(),
            },
        };
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        var result = await pipeline.TransformAsync(table, MutationType.Delete, data, Context(model, UserContextWithId("admin-1")));

        // DELETE rewritten to UPDATE by soft-delete...
        Assert.Equal(MutationType.Update, result.MutationType);
        Assert.Empty(result.Errors);
        // ...yet audit's deleted-* stamps survived. deleted_by_user_id is the decisive
        // proof: soft-delete only sets it when soft-delete-by metadata is configured
        // (it isn't here), so this value can only come from audit's DELETE branch.
        Assert.Equal("admin-1", result.Data["deleted_by_user_id"]);
        Assert.NotNull(result.Data["deleted_at"]); // set by both; soft-delete writes last
        Assert.True(result.Data.ContainsKey("updated_at"));
        Assert.Equal("admin-1", result.Data["updated_by_user_id"]);
    }

    #endregion

    #region Timestamp Consistency

    [Fact]
    public async Task Insert_CreatedOnAndUpdatedOnUseSameTimestamp()
    {
        var model = CreateAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Name"] = "Alice" };

        await transformer.TransformAsync(table, MutationType.Insert, data, Context(model, EmptyUserContext()));

        var createdAt = (DateTime)data["created_at"]!;
        var updatedAt = (DateTime)data["updated_at"]!;
        Assert.Equal(createdAt, updatedAt);
    }

    [Fact]
    public async Task Delete_UpdatedOnAndDeletedOnUseSameTimestamp()
    {
        var model = CreateFullAuditModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var data = new Dictionary<string, object?> { ["Id"] = 1 };

        await transformer.TransformAsync(table, MutationType.Delete, data, Context(model, EmptyUserContext()));

        var updatedAt = (DateTime)data["updated_at"]!;
        var deletedAt = (DateTime)data["deleted_at"]!;
        Assert.Equal(updatedAt, deletedAt);
    }

    #endregion

    #region Deletion Columns

    // No column is marked with populate: the table's soft-delete keys name both.
    private static IDbModel CreateSoftDeleteOnlyModel()
    {
        return DbModelTestFixture.Create()
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithMetadata("soft-delete", "deleted_at")
                .WithMetadata("soft-delete-by", "deleted_by")
                .WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithColumn("deleted_at", "datetime2", isNullable: true)
                .WithColumn("deleted_by", "nvarchar", isNullable: true))
            .Build();
    }

    private static Dictionary<string, object?> DeletionValues() => new()
    {
        ["Id"] = 1,
        ["Name"] = "Bob",
        ["deleted_at"] = new DateTime(2020, 1, 1),
        ["deleted_by"] = "somebody",
    };

    [Theory]
    [InlineData(MutationType.Insert)]
    [InlineData(MutationType.Update)]
    public async Task SoftDeleteColumns_AreDropped(MutationType mutationType)
    {
        var model = CreateSoftDeleteOnlyModel();
        var transformer = new AuditMutationTransformer();
        var table = model.GetTableFromDbName("Users");
        var context = Context(model, EmptyUserContext());

        Assert.True(transformer.AppliesTo(table, mutationType, context));
        var result = await transformer.TransformAsync(table, mutationType, DeletionValues(), context);

        Assert.Empty(result.Errors);
        Assert.Equal(new[] { "Id", "Name" }, result.Data.Keys.Order());
    }

    [Theory]
    [InlineData(MutationType.Insert)]
    [InlineData(MutationType.Update)]
    public async Task DeletedPopulators_AreDropped(MutationType mutationType)
    {
        var model = CreateFullAuditModel();
        var data = new Dictionary<string, object?>
        {
            ["Name"] = "Bob",
            ["deleted_at"] = new DateTime(2020, 1, 1),
            ["deleted_by_user_id"] = "somebody",
        };

        var result = await new AuditMutationTransformer().TransformAsync(
            model.GetTableFromDbName("Users"), mutationType, data, Context(model, UserContextWithId("user-99")));

        Assert.False(result.Data.ContainsKey("deleted_at"));
        Assert.False(result.Data.ContainsKey("deleted_by_user_id"));
        Assert.Equal("Bob", result.Data["Name"]);
    }

    [Theory]
    [InlineData(MutationType.Update, true)]
    [InlineData(MutationType.Insert, false)]
    public async Task Restore_KeepsTheDeletionColumns(MutationType mutationType, bool softDeleted)
    {
        var model = CreateSoftDeleteOnlyModel();
        var context = new MutationTransformContext
        {
            Model = model,
            UserContext = EmptyUserContext(),
            RestoreSoftDeleted = softDeleted,
            RestoreHardDeleted = !softDeleted,
        };

        var result = await new AuditMutationTransformer().TransformAsync(
            model.GetTableFromDbName("Users"), mutationType, DeletionValues(), context);

        Assert.Equal(new DateTime(2020, 1, 1), result.Data["deleted_at"]);
        Assert.Equal("somebody", result.Data["deleted_by"]);
    }

    [Fact]
    public async Task Update_OfNothingButServerColumns_IsRefused_AndAKeyAloneIsNot()
    {
        var model = CreateSoftDeleteOnlyModel();
        var transformer = new MutationTransformersWrap { Transformers = new IMutationTransformer[] { new AuditMutationTransformer() } };
        var table = model.GetTableFromDbName("Users");
        var data = DeletionValues();
        data.Remove("Name");

        var refused = await transformer.TransformAsync(table, MutationType.Update, data, Context(model, EmptyUserContext()));
        // The row-scope probe sends the key alone; it has to come back with its filter.
        var probe = await transformer.TransformAsync(
            table, MutationType.Update, new Dictionary<string, object?> { ["Id"] = 1 }, Context(model, EmptyUserContext()));

        Assert.Equal(MutationArgumentBinder.NoUpdateColumnsCode, refused.ErrorCode);
        Assert.Equal(new[] { MutationArgumentBinder.NoUpdateColumnsMessage }, refused.Errors);
        Assert.Empty(probe.Errors);
    }

    [Theory]
    [InlineData("Id,deleted_at", true)]
    [InlineData("deleted_at", true)]
    [InlineData("Id,deleted_at,tenant_id,version,updated_at,created_at", true)]
    [InlineData("Id", false)]
    [InlineData("Id,version", false)]
    [InlineData("Id,updated_at", false)]
    [InlineData("Id,Name,deleted_at", false)]
    [InlineData("Id,unknown,deleted_at", false)]
    public void SetsOnlyServerColumns_NeedsADroppedColumn_AndNoneOfTheCallers(string columns, bool expected)
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithMetadata("soft-delete", "deleted_at")
                .WithMetadata("tenant-filter", "tenant_id")
                .WithMetadata("concurrency-token", "version")
                .WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithColumn("tenant_id", "int")
                .WithColumn("version", "int")
                .WithColumn("deleted_at", "datetime2", isNullable: true)
                .WithColumn("created_at", "datetime2")
                .WithColumnMetadata("created_at", "populate", "created-on")
                .WithColumn("updated_at", "datetime2")
                .WithColumnMetadata("updated_at", "populate", "updated-on"))
            .Build();

        Assert.Equal(expected, AuditMutationTransformer.SetsOnlyServerColumns(model.GetTableFromDbName("Users"), columns.Split(',')));
    }

    [Fact]
    public async Task Update_ThatADeleteWasRewrittenInto_KeepsTheDeletionColumns()
    {
        var model = CreateSoftDeleteOnlyModel();
        var context = Context(model, EmptyUserContext());
        context.RequestedAction = MutationType.Delete;

        var result = await new AuditMutationTransformer().TransformAsync(
            model.GetTableFromDbName("Users"), MutationType.Update, DeletionValues(), context);

        Assert.True(result.Data.ContainsKey("deleted_at"));
    }

    #endregion

    #region Column Metadata Verification

    [Fact]
    public void AuditColumns_HaveCorrectPopulateMetadata()
    {
        var model = CreateAuditModel();
        var table = model.GetTableFromDbName("Users");

        var createdAtCol = table.ColumnLookup["created_at"];
        var createdByCol = table.ColumnLookup["created_by_user_id"];
        var updatedAtCol = table.ColumnLookup["updated_at"];
        var updatedByCol = table.ColumnLookup["updated_by_user_id"];

        Assert.True(createdAtCol.CompareMetadata("populate", "created-on"));
        Assert.True(createdByCol.CompareMetadata("populate", "created-by"));
        Assert.True(updatedAtCol.CompareMetadata("populate", "updated-on"));
        Assert.True(updatedByCol.CompareMetadata("populate", "updated-by"));
    }

    #endregion

    #region Helper Methods

    private static MutationTransformContext Context(IDbModel model, IDictionary<string, object?> userContext)
    {
        return new MutationTransformContext { Model = model, UserContext = userContext };
    }

    private static IDbModel CreateAuditModel()
    {
        return DbModelTestFixture.Create()
            .WithModelMetadata("user-audit-key", "id")
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithColumn("created_at", "datetime2")
                .WithColumnMetadata("created_at", "populate", "created-on")
                .WithColumn("created_by_user_id", "nvarchar")
                .WithColumnMetadata("created_by_user_id", "populate", "created-by")
                .WithColumn("updated_at", "datetime2")
                .WithColumnMetadata("updated_at", "populate", "updated-on")
                .WithColumn("updated_by_user_id", "nvarchar")
                .WithColumnMetadata("updated_by_user_id", "populate", "updated-by"))
            .Build();
    }

    private static IDbModel CreateAuditModelWithoutAuditKey()
    {
        return DbModelTestFixture.Create()
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithColumn("created_at", "datetime2")
                .WithColumnMetadata("created_at", "populate", "created-on")
                .WithColumn("created_by_user_id", "nvarchar")
                .WithColumnMetadata("created_by_user_id", "populate", "created-by")
                .WithColumn("updated_at", "datetime2")
                .WithColumnMetadata("updated_at", "populate", "updated-on")
                .WithColumn("updated_by_user_id", "nvarchar")
                .WithColumnMetadata("updated_by_user_id", "populate", "updated-by"))
            .Build();
    }

    private static IDbModel CreateFullAuditModel()
    {
        return DbModelTestFixture.Create()
            .WithModelMetadata("user-audit-key", "id")
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithColumn("created_at", "datetime2")
                .WithColumnMetadata("created_at", "populate", "created-on")
                .WithColumn("created_by_user_id", "nvarchar")
                .WithColumnMetadata("created_by_user_id", "populate", "created-by")
                .WithColumn("updated_at", "datetime2")
                .WithColumnMetadata("updated_at", "populate", "updated-on")
                .WithColumn("updated_by_user_id", "nvarchar")
                .WithColumnMetadata("updated_by_user_id", "populate", "updated-by")
                .WithColumn("deleted_at", "datetime2", isNullable: true)
                .WithColumnMetadata("deleted_at", "populate", "deleted-on")
                .WithColumn("deleted_by_user_id", "nvarchar", isNullable: true)
                .WithColumnMetadata("deleted_by_user_id", "populate", "deleted-by"))
            .Build();
    }

    private static IDbModel CreateSoftDeleteAuditModel()
    {
        return DbModelTestFixture.Create()
            .WithModelMetadata("user-audit-key", "id")
            .WithTable("Users", t => t
                .WithSchema("dbo")
                .WithMetadata("soft-delete", "deleted_at")
                .WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithColumn("updated_at", "datetime2")
                .WithColumnMetadata("updated_at", "populate", "updated-on")
                .WithColumn("updated_by_user_id", "nvarchar")
                .WithColumnMetadata("updated_by_user_id", "populate", "updated-by")
                .WithColumn("deleted_at", "datetime2", isNullable: true)
                .WithColumnMetadata("deleted_at", "populate", "deleted-on")
                .WithColumn("deleted_by_user_id", "nvarchar", isNullable: true)
                .WithColumnMetadata("deleted_by_user_id", "populate", "deleted-by"))
            .Build();
    }

    private static IDictionary<string, object?> EmptyUserContext()
    {
        return new Dictionary<string, object?>();
    }

    private static IDictionary<string, object?> UserContextWithId(string userId)
    {
        return new Dictionary<string, object?> { ["id"] = userId };
    }

    #endregion
}
