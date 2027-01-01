using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A host that creates <see cref="ApprovalDecisionService"/> without its <c>Reader</c> cannot check that a
/// purge is still due, so it cannot approve one.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class ApprovalPurgeWithoutReaderTests : IAsyncLifetime
{
    private readonly string _connString = $"Data Source=bifrost_purge_reader_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            "CREATE TABLE sessions (id INTEGER PRIMARY KEY, seen DATETIME NOT NULL);" +
            "INSERT INTO sessions (id, seen) VALUES (1, '2000-01-01 00:00:00');" +
            "CREATE TABLE pending_changes (id INTEGER PRIMARY KEY, \"table\" TEXT NOT NULL, op TEXT NOT NULL, " +
            "intended_payload TEXT NOT NULL, requester TEXT NULL, tenant TEXT NULL, requester_context TEXT NULL, " +
            "\"state\" TEXT NOT NULL, approver TEXT NULL, decided_at TEXT NULL, reason TEXT NULL);" +
            "INSERT INTO pending_changes (id, \"table\", op, intended_payload, requester, requester_context, \"state\") VALUES " +
            "(1, 'main.sessions', 'delete', '{\"id\":1}', 'anonymous', '{\"bifrost.approval.retention-purge\":true}', 'pending');", _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task ApprovingAPurge_IsRefused_AndLogged()
    {
        var connections = new SqliteDbConnFactory(_connString);
        var model = await new DbModelLoader(connections, new MetadataLoader(new[]
        {
            "main.sessions { approval: enabled; approver-role: manager; ttl: 1d after seen }",
        })).LoadAsync();
        var writer = Substitute.For<IMutationIntentExecutor>();
        using var log = new ErrorSinkCapture();

        var approve = () => new ApprovalDecisionService(model, connections, writer).ApproveAsync(1,
            new Dictionary<string, object?> { ["user_id"] = "dana", ["roles"] = new[] { "manager" } });

        (await approve.Should().ThrowAsync<BifrostExecutionError>()).Which.Message.Should().Be(
            "The server cannot check whether this row is still due for its purge, so the change was not applied and is still pending.");
        writer.ReceivedCalls().Should().BeEmpty();
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain("ApprovalDecisionService.Reader is not set");
        await using var cmd = new SqliteCommand("SELECT \"state\" FROM pending_changes", _keepAlive);
        (await cmd.ExecuteScalarAsync()).Should().Be("pending");
    }
}
