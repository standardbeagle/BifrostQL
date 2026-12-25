using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Auth;

/// <summary>
/// What model load refuses in <c>fk-requires</c>. The condition grammar is <c>WriteWhenTests</c>'
/// (one parser); the writes are in <c>FkRequiresIntegrationTests</c>.
/// </summary>
public sealed class FkRequiresTests
{
    private static IDbModel Model(bool foreignKey = true, params (string Column, string Key, string Value)[] metadata)
    {
        var fixture = DbModelTestFixture.Create()
            .WithTable("tasks", t => t.WithSchema("public").WithPrimaryKey("id").WithColumn("archived", "bit"))
            .WithTable("time_entries", t =>
            {
                t.WithSchema("public").WithPrimaryKey("id").WithColumn("task_id", "int").WithColumn("note", "varchar");
                foreach (var (column, key, value) in metadata)
                    t.WithColumnMetadata(column, key, value);
            });
        if (foreignKey)
            fixture = fixture.WithForeignKey("FK_entries_task", "time_entries", "task_id", "tasks", "id", schema: "public");
        return fixture.Build();
    }

    private static (string, string, string) Requires(string value, string column = "task_id") => (column, MetadataKeys.Policy.FkRequires, value);

    private static (string, string, string) Code(string value, string column = "task_id") => (column, MetadataKeys.Policy.FkRequiresCode, value);

    private static void Refused(IDbModel model, string reason)
    {
        var act = () => ModelConfigValidator.Validate(model);
        act.Should().Throw<ModelConfigValidationException>().WithMessage($"*{reason}*");
    }

    [Fact]
    public void ModelLoad_AcceptsTheRule()
    {
        var act = () => ModelConfigValidator.Validate(Model(true, Requires("archived = false"), Code("task_not_live")));
        act.Should().NotThrow();
    }

    [Fact]
    public void ModelLoad_ReadsTheConditionAgainstTheParentTable()
        => Refused(Model(true, Requires("note = 'x'"), Code("task_not_live")), "column 'note' does not exist");

    [Fact]
    public void ModelLoad_RefusesAColumnWithNoForeignKey()
    {
        Refused(Model(true, Requires("archived = false", "note"), Code("c", "note")), "not part of a database foreign key");
        Refused(Model(false, Requires("archived = false"), Code("c")), "not part of a database foreign key");
    }

    [Fact]
    public void ModelLoad_RefusesAMissingOrLoneCode()
    {
        Refused(Model(true, Requires("archived = false")), "must be an error code");
        Refused(Model(true, Requires("archived = false"), Code("ACCESS_DENIED")), "one of BifrostQL's own error codes");
        Refused(Model(true, Code("task_not_live")), $"the column has no '{MetadataKeys.Policy.FkRequires}'");
    }
}
