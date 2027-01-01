using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>Which table is the approval queue in a model that gates no table: the name and the queue's columns decide.</summary>
public sealed class ApprovalQueueShapeTests
{
    public static TheoryData<string, string, bool> Tables()
    {
        var queue = PendingChangeStore.Columns.Select(c => $"\"{c}\" TEXT").ToArray();
        var data = new TheoryData<string, string, bool>
        {
            { "pending_changes", string.Join(", ", queue), true },
            { "pending_changes", string.Join(", ", queue.Append("app_note TEXT")), true },
            { "PENDING_CHANGES", string.Join(", ", queue).ToUpperInvariant(), true },
            { "pending_changes", "id TEXT, page TEXT, \"state\" TEXT", false },
            { "pending_changes_log", string.Join(", ", queue), false },
        };
        foreach (var missing in PendingChangeStore.Columns)
            data.Add("pending_changes", string.Join(", ", queue.Where(c => !c.StartsWith($"\"{missing}\""))), false);
        return data;
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task TheQueue_IsKnownByNameAndColumns_WithoutAGatedTable(string name, string columns, bool isQueue)
    {
        var cs = $"Data Source=queue_shape_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync();
        await using (var cmd = new SqliteCommand($"CREATE TABLE {name} ({columns})", conn))
            await cmd.ExecuteNonQueryAsync();
        var model = await new DbModelLoader(new SqliteDbConnFactory(cs), new MetadataLoader(Array.Empty<string>())).LoadAsync();
        var table = model.Tables.Single();

        PendingChangeStore.IsApprovalQueue(model, table).Should().Be(isQueue);
        var write = () => TableMutationPipeline.GuardNotHistoryTarget(table, model);
        if (isQueue)
            write.Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        else
            write.Should().NotThrow();
    }
}
