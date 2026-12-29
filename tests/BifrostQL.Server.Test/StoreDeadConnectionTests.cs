using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Core.Storage.Transfers;
using BifrostQL.Model;
using BifrostQL.Ngsql;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Auth.ApiTokens;
using BifrostQL.Server.Connectors;
using BifrostQL.Server.Test.ApiTokens;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// The stores that open a connection of their own, after the database ended the sessions of the
/// server's pooled connections: a valid API token stays valid, a stored secret readable, a password
/// login accepted, an upload recorded and a dead event queued again.
/// </summary>
[Collection(DeadPostgresPoolCollection.Name)]
public sealed class StoreDeadConnectionTests : IAsyncLifetime
{
    private ApiTokenHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        if (TestDatabases.IsConfigured(TestEngine.Postgres))
            _host = await ApiTokenHost.StartAsync(
                """
                CREATE TABLE app_users (id text PRIMARY KEY, email text NOT NULL, password_hash text NOT NULL,
                    display_name text, tenant_id text, roles text);
                INSERT INTO app_users (id, email, password_hash) VALUES ('u-1', 'ann@example.com', '-');
                CREATE TABLE uploads (token_hash text PRIMARY KEY, tenant text NOT NULL, caller text NOT NULL, table_name text NOT NULL,
                    column_name text NOT NULL, file_key text NOT NULL, size bigint NOT NULL, content_type text NOT NULL,
                    original_name text, created_at timestamptz NOT NULL, expires_at timestamptz NOT NULL, used_at timestamptz);
                CREATE TABLE outbox (id bigint PRIMARY KEY, aggregate text NOT NULL, op text NOT NULL, payload text NOT NULL, tenant text,
                    created_at timestamptz NOT NULL, dispatched_at timestamptz, attempts int NOT NULL, dead boolean NOT NULL);
                INSERT INTO outbox VALUES (1, 'email', 'send', '{}', NULL, now(), NULL, 5, true);
                """);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is null)
            return;
        NpgsqlConnection.ClearAllPools();
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task An_api_token_is_found_live_and_stamped()
    {
        Assert.SkipWhen(_host is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var token = await _host.MintTokenAsync("google|ann", "ann@example.com");
        var store = await ApiTokenStore.ResolveAsync(_host.Services, _host.Services.GetRequiredService<ApiTokenSettings>());
        var now = DateTimeOffset.UtcNow;

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        var row = await store.FindAsync(ApiTokenSecret.Hash(token), default);
        row!.Email.Should().Be("ann@example.com");

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        (await store.IsLiveAsync(row.Id.ToString()!, now, default)).Should().BeTrue();

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        await store.TouchAsync(row, now, default);
        (await _host.ScalarAsync("SELECT COUNT(*) FROM api_tokens WHERE last_used_at IS NOT NULL")).Should().Be(1L);
    }

    [Fact]
    public async Task A_connections_secret_is_read()
    {
        Assert.SkipWhen(_host is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var store = await ConnectionStore.ResolveAsync(_host.Services, Connections());
        var id = await store.InsertAsync(new Dictionary<string, object?> { ["tenant_id"] = "acct-a" },
            new Dictionary<string, object?> { ["provider"] = "fake", ["refresh_token"] = "r-1" }, default);

        await DeadPostgresPool.FillAndKillAsync(_host.Database);

        (await store.ReadSecretAsync(id, "refresh_token", default)).Should().Be("r-1");
    }

    [Fact]
    public async Task A_password_login_is_accepted_and_the_password_changed()
    {
        Assert.SkipWhen(_host is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var store = new LocalUserStore(new PostgresDbConnFactory(_host.Database.ConnectionString), new LocalAuthOptions());

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        await store.SetPasswordAsync("u-1", "ann@example.com", "correct horse", default);

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        (await store.VerifyCredentialsAsync("ann@example.com", "correct horse")).Succeeded.Should().BeTrue();
        (await store.VerifyCredentialsAsync("ann@example.com", "wrong")).Succeeded.Should().BeFalse();

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        (await store.FindAccountByIdAsync("u-1")).Should().NotBeNull();
    }

    [Fact]
    public async Task An_upload_is_recorded_found_counted_and_retired()
    {
        Assert.SkipWhen(_host is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var (factory, model) = await LoadModelAsync(":root { file-upload-store: public.uploads }", "public.uploads { visibility: hidden }");
        var store = UploadStore.Of(model, factory)!;
        var owner = new UploadOwner("", "ann");
        var now = DateTimeOffset.UtcNow;

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        await store.InsertAsync(new UploadRecord("h-1", owner, "public.notes", "body", "k-1", 3, "text/plain", null, Used: false),
            now, now.AddMinutes(5), default);

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        (await store.FindOpenAsync("h-1", now, default))!.FileKey.Should().Be("k-1");

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        (await store.CountHeldAsync(owner, default)).Should().Be(1);

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        (await store.RetireAsync("h-1", "k-1", now, default)).Should().BeTrue();
    }

    [Fact]
    public async Task A_dead_event_is_queued_again()
    {
        Assert.SkipWhen(_host is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var (factory, model) = await LoadModelAsync(":root { outbox-table: public.outbox }");

        await DeadPostgresPool.FillAndKillAsync(_host.Database);

        (await OutboxRequeue.RequeueAsync(model, factory, null, default)).Should().Be(1);
    }

    [Fact]
    public async Task The_on_connected_function_is_called()
    {
        Assert.SkipWhen(_host is null, TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        var store = await ConnectionStore.ResolveAsync(_host.Services, Connections());
        var id = await store.InsertAsync(new Dictionary<string, object?> { ["tenant_id"] = "acct-a" },
            new Dictionary<string, object?> { ["provider"] = "fake", ["api_key"] = "k-1" }, default);

        await DeadPostgresPool.FillAndKillAsync(_host.Database);
        await OnConnectedFunction.CallAsync(_host.Services, store, "public.connection_connected", id, default);

        (await _host.ScalarAsync("SELECT COUNT(*) FROM integration_connections WHERE status = 'connected'")).Should().Be(1L);
    }

    private static ConnectorSettings Connections() => ConnectorSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Connectors:ConnectionsTable"] = "public.integration_connections" }).Build())!;

    private async Task<(IDbConnFactory Factory, IDbModel Model)> LoadModelAsync(params string[] metadata)
    {
        var factory = new PostgresDbConnFactory(_host.Database.ConnectionString);
        return (factory, await new DbModelLoader(factory, new MetadataLoader(metadata)).LoadAsync());
    }
}
