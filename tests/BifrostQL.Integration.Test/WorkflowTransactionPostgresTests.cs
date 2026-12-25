using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Workflows;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A workflow transaction on a server database: what a failed statement, a failed commit, a
/// cancellation and calls started together leave behind.
/// </summary>
public sealed class WorkflowTransactionPostgresTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE parents (id int PRIMARY KEY);
        CREATE TABLE entries (id int PRIMARY KEY, amount int NOT NULL CHECK (amount > 0),
          parent_id int NULL REFERENCES parents(id) DEFERRABLE INITIALLY DEFERRED);
        INSERT INTO entries VALUES (1, 1, NULL);
        """;

    private static readonly Dictionary<string, object?> User = new();
    private PostgresGraphQlHost? _host;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is not null)
            _host = await PostgresGraphQlHost.StartAsync("workflow_tx", Ddl, Array.Empty<string>());
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    private IBifrostWorkflowExecutor Executor()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);
        // The executor finds its endpoint through the current request.
        _host!.Services.GetRequiredService<IHttpContextAccessor>().HttpContext =
            new DefaultHttpContext { RequestServices = _host.Services };
        return _host.Services.GetRequiredService<IBifrostWorkflowExecutor>();
    }

    private Task<long> EntriesAsync() => _host!.CountAsync("SELECT count(*) FROM entries");

    [SkippableFact]
    public async Task AFailedStatement_EndsTheTransaction_ForReadsToo()
    {
        var executor = Executor();
        Exception? read = null;

        var act = () => executor.RunInTransactionAsync(async tx =>
        {
            await tx.InsertAsync("entries", new { id = 2, amount = 1 }, User);
            try { await tx.InsertAsync("entries", new { id = 3, amount = 0 }, User); }
            catch (InvalidOperationException) { }
            try { await tx.QuerySingleAsync("entries", 1, User); }
            catch (Exception ex) { read = ex; }
            return true;
        });

        await act.Should().ThrowAsync<InvalidOperationException>();
        read.Should().NotBeNull("Postgres has aborted the transaction");
        read!.Message.Should().NotContain("aborted", "the driver's own text stays off the wire");
        (await EntriesAsync()).Should().Be(1);
    }

    [SkippableFact]
    public async Task AFailedCommit_LeavesNothing_AndFailsTheCallAndTheRun()
    {
        var executor = Executor();

        // The deferred foreign key is judged at COMMIT, after every step has succeeded.
        var act = () => executor.RunInTransactionAsync(tx => tx.InsertAsync("entries", new { id = 2, amount = 1, parent_id = 9 }, User));

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.InnerException.Should().BeOfType<BifrostExecutionError>();
        (await EntriesAsync()).Should().Be(1);
    }

    [SkippableFact]
    public async Task ACancelledCall_LeavesNothing()
    {
        var executor = Executor();
        using var cancellation = new CancellationTokenSource();

        var act = () => executor.RunInTransactionAsync(async tx =>
        {
            await tx.InsertAsync("entries", new { id = 2, amount = 1 }, User, cancellation.Token);
            cancellation.Cancel();
            await tx.InsertAsync("entries", new { id = 3, amount = 1 }, User, cancellation.Token);
            return true;
        }, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await EntriesAsync()).Should().Be(1);
    }

    [SkippableFact]
    public async Task CallsStartedTogether_RunOneAtATime_AndAllCommit()
    {
        var executor = Executor();

        await executor.RunInTransactionAsync(async tx =>
        {
            await Task.WhenAll(Enumerable.Range(2, 20).Select(id => tx.InsertAsync("entries", new { id, amount = id }, User)));
            return true;
        });

        (await EntriesAsync()).Should().Be(21);
    }
}
