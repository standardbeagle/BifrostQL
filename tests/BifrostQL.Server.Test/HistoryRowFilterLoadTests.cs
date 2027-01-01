using System.Net.Http.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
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
/// A row filter the host writes in code applies to a tracked table and not to its trail unless it
/// applies to the history table too. The endpoint's load says so, or refuses with
/// <c>history-require-scope</c>.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class HistoryRowFilterLoadTests : IAsyncLifetime
{
    private const string Tracked = "main.notes { history: enabled; history-table: main.trail }";
    private const string RequireScope = ":root { history-require-scope: enabled }";

    private readonly CapturedLogs _logs = new();
    private readonly ILogger? _previousSink = BifrostErrorSink.Logger;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"history-filter-{Guid.NewGuid():N}.db");

    public async ValueTask InitializeAsync()
    {
        BifrostErrorSink.Logger = _logs.CreateLogger(nameof(BifrostErrorSink));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL, owner TEXT NULL);
            CREATE TABLE trail (id INTEGER PRIMARY KEY, entity TEXT NOT NULL, entity_id TEXT NOT NULL, op TEXT NOT NULL, actor TEXT NULL,
                changed_at TEXT NOT NULL, before TEXT NULL, after TEXT NULL, changed_columns TEXT NULL);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public ValueTask DisposeAsync()
    {
        BifrostErrorSink.Logger = _previousSink;
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithScopeRequired_AFilterThatSkipsTheTrail_RefusesTheLoad(bool throws)
    {
        var body = await LoadAsync(new OwnerFilter("notes") { Throws = throws }, [Tracked, RequireScope]);

        body.Should().Contain("configuration is invalid");
        _logs.Messages.Should().Contain(m => m.Contains("history-require-scope") && m.Contains("main.notes")
            && m.Contains(nameof(OwnerFilter)) && m.Contains("main.trail") && m.Contains("history-writer"));
    }

    [Fact]
    public async Task WithoutIt_TheLoadSucceeds_WithOneWarningPerTable()
    {
        var body = await LoadAsync(new OwnerFilter("notes"), [Tracked],
            new BifrostProfile { Name = "plain" }, new BifrostProfile { Name = "overlaid", Metadata = ["main.notes { label: body }"] });

        body.Should().NotContain("errors");
        Advisories().Should().ContainSingle().Which.Should().Contain("main.notes").And.Contain("notesHistory");
    }

    [Fact]
    public async Task AFilterThatOnlyAProfileTurnsOn_IsChecked()
    {
        var filter = new NamedOwnerFilter("notes");
        (await LoadAsync(filter, [Tracked, RequireScope])).Should().NotContain("errors", "no profile turns the filter on");

        (await LoadAsync(filter, [Tracked, RequireScope], new BifrostProfile { Name = "owners", Modules = ["owners"] }))
            .Should().Contain("configuration is invalid");
    }

    [Fact]
    public async Task TheOneWarning_NamesTheFiltersOfEveryProfile()
    {
        await LoadAsync([new OwnerFilter("notes"), new NamedOwnerFilter("notes")], [Tracked],
            new BifrostProfile { Name = "owners", Modules = ["owners"] });

        Advisories().Should().ContainSingle().Which.Should().Contain("'OwnerFilter'").And.Contain("'NamedOwnerFilter'");
    }

    [Fact]
    public async Task AFilterOnTheTrailToo_OrOnAnotherTable_IsNoFinding()
    {
        (await LoadAsync(new OwnerFilter("notes", "trail"), [Tracked, RequireScope])).Should().NotContain("errors");
        (await LoadAsync(new OwnerFilter("elsewhere"), [Tracked, RequireScope])).Should().NotContain("errors");
        (await LoadAsync(new OwnerFilter("notes"), [RequireScope])).Should().NotContain("errors", "the table keeps no history");
        Advisories().Should().BeEmpty();
    }

    private IEnumerable<string> Advisories() => _logs.Messages.Where(m => m.Contains(nameof(OwnerFilter)));

    private Task<string> LoadAsync(IFilterTransformer filter, string[] rules, params BifrostProfile[] profiles)
        => LoadAsync([filter], rules, profiles);

    private async Task<string> LoadAsync(IFilterTransformer[] filters, string[] rules, params BifrostProfile[] profiles)
    {
        var values = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
        for (var i = 0; i < rules.Length; i++)
            values[$"Bifrost:Metadata:{i}"] = rules[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureLogging(logging => logging.AddProvider(_logs));
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(options =>
                {
                    options.BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString($"Data Source={_dbPath}")
                        .BindProvider("sqlite")
                        .AddFilterTransformers(filters);
                    foreach (var profile in profiles)
                        options.AddProfile(profile);
                });
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
        using var reply = await host.GetTestClient().PostAsync("/graphql", JsonContent.Create(new { query = "{ __typename }" }));
        return await reply.Content.ReadAsStringAsync();
    }

    private class OwnerFilter(params string[] tables) : IFilterTransformer
    {
        public bool Throws { get; init; }
        public int Priority => 200;
        public bool AppliesTo(IDbTable table, QueryTransformContext context)
            => Throws ? throw new InvalidOperationException("No caller.") : tables.Contains(table.DbName);
        public TableFilter? GetAdditionalFilter(IDbTable table, QueryTransformContext context) => null;
    }

    private sealed class NamedOwnerFilter(params string[] tables) : OwnerFilter(tables), IModuleNamed
    {
        public string ModuleName => "owners";
    }
}
