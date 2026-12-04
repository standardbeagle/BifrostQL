using System.Net;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.SchemaReload;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Xunit;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// The reload trigger and the swap, end to end over a real SQLite database: a migration is
/// invisible until a reload, the reload's admin gate fails closed, a failed reload keeps serving
/// the old model, and a request already running finishes on the model it started with.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class SchemaReloadEndpointTests
{
    private const string Seed =
        "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, version INTEGER NOT NULL DEFAULT 1);" +
        "INSERT INTO items (id, name) VALUES (1, 'first');";

    private const string AdminRoot = ":root { policy-admin-role: admin }";

    [Fact]
    public async Task A_migration_is_invisible_until_a_reload_then_the_next_request_sees_it()
    {
        await using var host = await SchemaReloadHost.StartAsync(Seed, new[] { AdminRoot });
        using (var before = await host.QueryAsync("{ items { data { id extra } } }"))
            SchemaReloadHost.HasErrors(before).Should().BeTrue("control: the column does not exist yet");

        await host.ExecAsync("ALTER TABLE items ADD COLUMN extra TEXT; UPDATE items SET extra = 'added';");
        using (var stale = await host.QueryAsync("{ items { data { id extra } } }"))
            SchemaReloadHost.HasErrors(stale).Should().BeTrue("the host serves the model it loaded until a reload");
        (await host.DbSchemaColumnsAsync("items")).Should().NotContain("extra");

        var (status, body) = await host.ReloadAsync("ops", new[] { "admin" });

        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        body.RootElement.GetProperty("status").GetString().Should().Be("reloaded");
        body.RootElement.GetProperty("changed").GetBoolean().Should().BeTrue();
        var addedHash = body.RootElement.GetProperty("schemaHash").GetString();
        addedHash.Should().MatchRegex("^[0-9a-f]{16}$");
        using (var after = await host.QueryAsync("{ items { data { id extra } } }"))
        {
            SchemaReloadHost.AssertNoErrors(after);
            after.RootElement.GetProperty("data").GetProperty("items").GetProperty("data")[0]
                .GetProperty("extra").GetString().Should().Be("added");
        }
        (await host.DbSchemaColumnsAsync("items")).Should().Contain("extra");

        await host.ExecAsync("ALTER TABLE items DROP COLUMN extra;");
        (status, body) = await host.ReloadAsync("ops", new[] { "admin" });

        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        body.RootElement.GetProperty("schemaHash").GetString().Should().NotBe(addedHash);
        (await host.DbSchemaColumnsAsync("items")).Should().NotContain("extra").And.Contain("name");
        using (var dropped = await host.QueryAsync("{ items { data { id extra } } }"))
            SchemaReloadHost.HasErrors(dropped).Should().BeTrue("the dropped column is gone from the schema");
    }

    [Fact]
    public async Task A_reload_with_nothing_changed_reports_the_same_hash()
    {
        await using var host = await SchemaReloadHost.StartAsync(Seed, new[] { AdminRoot });

        var (_, first) = await host.ReloadAsync("ops", new[] { "admin" });
        var (status, second) = await host.ReloadAsync("ops", new[] { "admin" });

        status.Should().Be(HttpStatusCode.OK);
        second.RootElement.GetProperty("changed").GetBoolean().Should().BeFalse();
        second.RootElement.GetProperty("schemaHash").GetString()
            .Should().Be(first.RootElement.GetProperty("schemaHash").GetString());
    }

    public static TheoryData<string?, string[], string, string?, HttpStatusCode> Refusals => new()
    {
        { null, Array.Empty<string>(), "POST", "application/json", HttpStatusCode.Unauthorized },
        { "viewer", Array.Empty<string>(), "POST", "application/json", HttpStatusCode.Forbidden },
        { "editor", new[] { "editor" }, "POST", "application/json", HttpStatusCode.Forbidden },
        // The admin, but not a JSON POST: refused before the identity is even read.
        { "ops", new[] { "admin" }, "GET", null, HttpStatusCode.MethodNotAllowed },
        { "ops", new[] { "admin" }, "POST", "text/plain", HttpStatusCode.UnsupportedMediaType },
        { "ops", new[] { "admin" }, "POST", "application/x-www-form-urlencoded", HttpStatusCode.UnsupportedMediaType },
        { "ops", new[] { "admin" }, "POST", null, HttpStatusCode.UnsupportedMediaType },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Only_a_json_post_from_the_admin_role_reloads(
        string? user, string[] roles, string method, string? contentType, HttpStatusCode expected)
    {
        await using var host = await SchemaReloadHost.StartAsync(Seed, new[] { AdminRoot });
        await host.ExecAsync("ALTER TABLE items ADD COLUMN extra TEXT;");

        var (status, _) = await host.ReloadAsync(user, roles, method, contentType);

        status.Should().Be(expected);
        Reloader(host).ReloadsStarted.Should().Be(0, "a refused caller starts no reload");
        (await host.DbSchemaColumnsAsync("items")).Should().NotContain("extra");

        // Control: the admin's JSON POST on the same host does reload.
        var (adminStatus, _) = await host.ReloadAsync("ops", new[] { "admin" });
        adminStatus.Should().Be(HttpStatusCode.OK);
        (await host.DbSchemaColumnsAsync("items")).Should().Contain("extra");
    }

    [Fact]
    public async Task A_model_that_names_no_admin_role_admits_nobody()
    {
        await using var host = await SchemaReloadHost.StartAsync(Seed, Array.Empty<string>());

        var (status, _) = await host.ReloadAsync("ops", new[] { "admin" });

        status.Should().Be(HttpStatusCode.Forbidden);
        Reloader(host).ReloadsStarted.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_reload_keeps_the_old_model_logs_a_server_fault_and_reports_the_failure()
    {
        await using var host = await SchemaReloadHost.StartAsync(Seed,
            new[] { AdminRoot, "main.items { concurrency-token: version }" });
        var (_, loaded) = await host.ReloadAsync("ops", new[] { "admin" });
        var servedHash = loaded.RootElement.GetProperty("schemaHash").GetString();

        // The concurrency token's column goes away: the new model fails validation.
        await host.ExecAsync("ALTER TABLE items DROP COLUMN version;");
        var logger = new FakeLogger();
        var previous = BifrostErrorSink.Logger;
        BifrostErrorSink.Logger = logger;
        (HttpStatusCode Status, JsonDocument Body) failed;
        try
        {
            failed = await host.ReloadAsync("ops", new[] { "admin" });
        }
        finally
        {
            BifrostErrorSink.Logger = previous;
        }

        failed.Status.Should().Be(HttpStatusCode.ServiceUnavailable);
        failed.Body.RootElement.GetProperty("status").GetString().Should().Be("failed");
        failed.Body.RootElement.GetProperty("error").GetString().Should().Be(BifrostSchemaReloader.FailedMessage);
        failed.Body.RootElement.GetProperty("schemaHash").GetString().Should().Be(servedHash);
        failed.Body.RootElement.GetRawText().Should().NotContain("concurrency-token", "the validation detail stays in the log");
        var fault = logger.Collector.GetSnapshot()
            .Should().ContainSingle(r => r.Message.Contains(BifrostSchemaReloader.Site)).Subject;
        fault.Level.Should().Be(LogLevel.Error);
        fault.Exception.Should().NotBeNull();

        // The host keeps serving the old model: version is still published.
        (await host.DbSchemaColumnsAsync("items")).Should().Contain("version");
        using var still = await host.QueryAsync("{ items { data { id name } } }");
        SchemaReloadHost.AssertNoErrors(still);
    }

    [Fact]
    public async Task A_profile_the_new_schema_breaks_fails_the_reload_before_the_swap()
    {
        // The default profile is valid after the migration; the warm "reporting" profile is not.
        await using var host = await SchemaReloadHost.StartAsync(Seed, new[] { AdminRoot },
            bifrost: o => o.AddProfile(new BifrostProfile
            {
                Name = "reporting",
                Modules = Array.Empty<string>(),
                Metadata = new[] { "main.items { concurrency-token: version }" },
            }));
        using (var warm = await host.QueryAsync("{ items { data { id } } }", profile: "reporting"))
            SchemaReloadHost.AssertNoErrors(warm);
        await host.ExecAsync("ALTER TABLE items DROP COLUMN version; ALTER TABLE items ADD COLUMN extra TEXT;");

        var (status, _) = await host.ReloadAsync("ops", new[] { "admin" });

        status.Should().Be(HttpStatusCode.ServiceUnavailable, "every serving profile must build before the swap");
        (await host.DbSchemaColumnsAsync("items")).Should().NotContain("extra", "the default profile was not swapped alone");
        using var reporting = await host.QueryAsync("{ items { data { id } } }", profile: "reporting");
        SchemaReloadHost.AssertNoErrors(reporting);
    }

    [Fact]
    public async Task A_request_running_during_the_reload_finishes_on_the_model_it_started_with()
    {
        var gate = new BlockingObserver();
        await using var host = await SchemaReloadHost.StartAsync(Seed, new[] { AdminRoot },
            bifrost: o => o.AddQueryObservers(new IQueryObserver[] { gate }));

        var running = host.StartQueryAsync("{ items { data { id name } } }");
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.ExecAsync("ALTER TABLE items ADD COLUMN extra TEXT;");
        var (status, _) = await gate.Bypass(() => host.ReloadAsync("ops", new[] { "admin" }));
        status.Should().Be(HttpStatusCode.OK);
        var newModel = await host.Services.GetRequiredService<IQueryIntentExecutor>().GetModelAsync();
        newModel.GetTableFromDbName("items").ColumnLookup.Should().ContainKey("extra");
        gate.Release.SetResult();

        using var response = await running;
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        SchemaReloadHost.AssertNoErrors(body);
        gate.Models.Should().HaveCount(2);
        gate.Models[0].Should().BeSameAs(gate.Models[1], "one request, one model");
        gate.Models[0].Should().NotBeSameAs(newModel);
        gate.Models[0].GetTableFromDbName("items").ColumnLookup.Should().NotContainKey("extra");
    }

    private static BifrostSchemaReloader Reloader(SchemaReloadHost host)
        => (BifrostSchemaReloader)host.Services.GetRequiredService<IBifrostSchemaReloader>();

    /// <summary>Holds the first read at BeforeExecute and records the model each phase saw.</summary>
    private sealed class BlockingObserver : IQueryObserver
    {
        private int _bypass;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<IDbModel> Models { get; } = new();

        public QueryPhase[] Phases { get; } = { QueryPhase.BeforeExecute, QueryPhase.AfterExecute };

        public async Task<T> Bypass<T>(Func<Task<T>> action)
        {
            Interlocked.Increment(ref _bypass);
            try { return await action(); }
            finally { Interlocked.Decrement(ref _bypass); }
        }

        public async ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
        {
            if (Volatile.Read(ref _bypass) > 0 || Entered.Task.IsCompleted && phase == QueryPhase.BeforeExecute)
                return;
            lock (Models)
                Models.Add(context.Model);
            if (phase == QueryPhase.BeforeExecute)
            {
                Entered.SetResult();
                await Release.Task;
            }
        }
    }
}
