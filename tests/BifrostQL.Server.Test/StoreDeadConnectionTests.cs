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
/// server's pooled connections: a valid API token stays valid and a stored secret readable.
/// </summary>
[Collection(DeadPostgresPoolCollection.Name)]
public sealed class StoreDeadConnectionTests : IAsyncLifetime
{
    private ApiTokenHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        if (TestDatabases.IsConfigured(TestEngine.Postgres))
            _host = await ApiTokenHost.StartAsync();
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
        var settings = ConnectorSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Connectors:ConnectionsTable"] = "public.integration_connections" }).Build())!;
        var store = await ConnectionStore.ResolveAsync(_host.Services, settings);
        var id = await store.InsertAsync(new Dictionary<string, object?> { ["tenant_id"] = "acct-a" },
            new Dictionary<string, object?> { ["provider"] = "fake", ["refresh_token"] = "r-1" }, default);

        await DeadPostgresPool.FillAndKillAsync(_host.Database);

        (await store.ReadSecretAsync(id, "refresh_token", default)).Should().Be("r-1");
    }
}
