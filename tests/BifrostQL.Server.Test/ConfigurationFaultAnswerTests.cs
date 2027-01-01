using System.Net.Http.Json;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// An endpoint its own configuration keeps from loading answers the configuration sentence and
/// logs the cause. Each of these answered "Database connection failed." although the database was
/// reachable, because only <see cref="ModelConfigValidationException"/> was told apart.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class ConfigurationFaultAnswerTests : IAsyncLifetime
{
    private const string ConfigurationInvalid =
        "The server's BifrostQL configuration is invalid; an operator must correct it. The server log names the problem.";

    private readonly CapturedLogs _logs = new();
    private readonly ILogger? _previousSink = BifrostErrorSink.Logger;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"config-fault-{Guid.NewGuid():N}.db");

    public async ValueTask InitializeAsync()
    {
        BifrostErrorSink.Logger = _logs.CreateLogger(nameof(BifrostErrorSink));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL, owner TEXT NULL);";
        await cmd.ExecuteNonQueryAsync();
    }

    public ValueTask DisposeAsync()
    {
        BifrostErrorSink.Logger = _previousSink;
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    /// <summary>What is wrong, how the host is set up that way, and the cause the log must name.</summary>
    public static TheoryData<string, string> Faults => new()
    {
        { "an operation nobody registered", "'operations' lists 'priceLine', but no server operation with that name is registered" },
        { "two operations under one name", "Two server operations are registered under the name 'notes'" },
        { "an operation named like a generated field", "'notes'" },
        { "an unknown provider name", "Unknown provider 'oracle'" },
        { "a rule that does not parse", "Invalid metadata rule 'main.notes'" },
        { "a profile that widens a base rule", "Profile 'wide' metadata widens the base rules" },
    };

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task AFaultInTheConfiguration_AnswersTheConfigurationSentence_AndLogsTheCause(string fault, string cause)
    {
        using var host = await StartAsync(fault switch
        {
            "an operation nobody registered" => o => Bind(o, ":root { operations: priceLine }"),
            "two operations under one name" => o => Bind(o).AddOperation<NamedNotes>().AddOperation<AlsoNamedNotes>(),
            "an operation named like a generated field" => o => Bind(o, ":root { operations: notes }").AddOperation<NamedNotes>(),
            "an unknown provider name" => o => Bind(o).BindProvider("oracle"),
            // Without a metadata source the host refuses this rule at startup; with one, the
            // endpoint's first load is what parses it.
            "a rule that does not parse" => o => Bind(o, "main.notes").AddMetadataSources([new FileMetadataSource(["main.notes { label: body }"])]),
            "a profile that widens a base rule" => o => Bind(o, "main.notes.owner { visibility: hidden }")
                .AddProfile(new BifrostProfile { Name = "wide", Metadata = ["main.notes.owner { visibility: visible }"] }),
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        });

        var message = await MessageAsync(host);

        message.Should().Be(ConfigurationInvalid, $"{fault} is no database fault; the log says: {string.Join("\n", _logs.Messages)}");
        _logs.Messages.Should().Contain(m => m.Contains(cause, StringComparison.Ordinal), "the answer sends the operator to the log");
    }

    /// <summary>Control: a database that cannot be opened still says so.</summary>
    [Fact]
    public async Task AnUnreachableDatabase_StillAnswersThatTheConnectionFailed()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"no-such-{Guid.NewGuid():N}", "x.db");
        using var host = await StartAsync(o => Bind(o).BindConnectionString($"Data Source={missing};Mode=ReadOnly"));

        (await MessageAsync(host)).Should().Be("Database connection failed.");
    }

    /// <summary>
    /// A webhook delivery is always signed, so without a webhook-secret none is ever sent. The host
    /// served on and showed it in one log line per attempt only.
    /// </summary>
    [Theory]
    [InlineData("outbox-table: main.__outbox")]
    [InlineData("outbox-table: main.__outbox; webhook-secret: ,")]
    public async Task AWebhookWithoutASecret_IsRefusedAtLoad_AndTheLogNamesTheKey(string root)
    {
        using var host = await StartWithOutboxAsync(Webhook, root);

        (await MessageAsync(host)).Should().Be(ConfigurationInvalid);
        _logs.Messages.Should().Contain(m => m.Contains(":root [webhook-secret]", StringComparison.Ordinal)
            && m.Contains("Cdc:WebhookUrl", StringComparison.Ordinal));
    }

    /// <summary>Controls: nothing to sign, or nothing missing.</summary>
    [Theory]
    [InlineData("outbox-table: main.__outbox; webhook-secret: made-up", true)]
    [InlineData("outbox-table: main.__outbox", false)]
    [InlineData("default-limit: 20", true)]
    public async Task AWebhookWithASecret_OrNoWebhook_OrNoOutbox_Loads(string root, bool webhook)
    {
        using var host = await StartWithOutboxAsync(webhook ? Webhook : null, root);

        using var reply = await host.GetTestClient().PostAsync("/graphql", JsonContent.Create(new { query = "{ __typename }" }));
        (await reply.Content.ReadAsStringAsync()).Should().NotContain("errors");
    }

    /// <summary>The one outbox that is drained is the first endpoint's by path, whatever the registration order.</summary>
    [Theory]
    [InlineData("/a", true)]
    [InlineData("/z", false)]
    public async Task OnSeveralEndpoints_OnlyTheDrainedOutboxNeedsASecret(string outboxPath, bool refused)
    {
        await CreateOutboxAsync();
        using var host = await new HostBuilder()
            .ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [BifrostQL.Core.Modules.Cdc.WebhookEventSink.EndpointConfigKey] = Webhook,
            }))
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureLogging(logging => logging.AddProvider(_logs));
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostEndpoints(o =>
                    {
                        foreach (var path in new[] { "/z", "/a" })
                            o.AddEndpoint(e =>
                            {
                                e.ConnectionString = $"Data Source={_dbPath}";
                                e.Provider = "sqlite";
                                e.Path = path;
                                e.PlaygroundPath = path + "-play";
                                e.DisableAuth = true;
                                e.Metadata = path == outboxPath ? [":root { outbox-table: main.__outbox }"] : [];
                            });
                    });
                });
                web.Configure(app => app.UseBifrostEndpoints());
            }).StartAsync();

        using var reply = await host.GetTestClient().PostAsync(outboxPath, JsonContent.Create(new { query = "{ __typename }" }));
        var body = await reply.Content.ReadAsStringAsync();
        if (refused)
            body.Should().Contain("configuration is invalid");
        else
            body.Should().NotContain("errors");
    }

    private const string Webhook = "http://127.0.0.1:9/hook";

    private async Task CreateOutboxAsync()
    {
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "CREATE TABLE __outbox (id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL, " +
            "tenant TEXT NULL, created_at TEXT NOT NULL, dispatched_at TEXT NULL, attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0);";
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<IHost> StartWithOutboxAsync(string? webhookUrl, string root)
    {
        await CreateOutboxAsync();
        return await StartAsync(o => Bind(o, $":root {{ {root} }}"),
            new() { [BifrostQL.Core.Modules.Cdc.WebhookEventSink.EndpointConfigKey] = webhookUrl });
    }

    private BifrostSetupOptions Bind(BifrostSetupOptions options, params string[] rules)
    {
        var values = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
        for (var i = 0; i < rules.Length; i++)
            values[$"Bifrost:Metadata:{i}"] = rules[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return options.BindConfiguration(config.GetSection("Bifrost"))
            .BindConnectionString($"Data Source={_dbPath}")
            .BindProvider("sqlite");
    }

    private Task<IHost> StartAsync(Action<BifrostSetupOptions> configure, Dictionary<string, string?>? settings = null)
        => new HostBuilder().ConfigureAppConfiguration(config => config.AddInMemoryCollection(settings ?? new())).ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureLogging(logging => logging.AddProvider(_logs));
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(configure);
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();

    private static async Task<string?> MessageAsync(IHost host)
    {
        using var reply = await host.GetTestClient().PostAsync("/graphql", JsonContent.Create(new { query = "{ __typename }" }));
        var body = await reply.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        json.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue(body);
        return errors[0].GetProperty("message").GetString();
    }

    private class NamedNotes : IBifrostOperation
    {
        public string Name => "notes";
        public BifrostOperationKind Kind => BifrostOperationKind.Query;
        public string Signature => ": Int";
        public ValueTask<object?> ExecuteAsync(BifrostOperationContext context) => new(1);
    }

    private sealed class AlsoNamedNotes : NamedNotes;
}
