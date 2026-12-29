using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// The chat read tools under a <c>max-query-rows</c> ceiling below their own caps. The ceiling
/// narrows the window the SQL fetches, so a tool that set <c>Limit = cap + 1</c> itself and
/// compared the rows against its own cap got the ceiling's rows back, never more than its cap,
/// and reported a cut answer as complete. Each tool now takes its window from
/// <see cref="BifrostQL.Core.QueryModel.RowProbeWindow"/>, the clamp the SQL applies, and reports
/// the cut. Seed: 40 notes and 40 links (one tenant), <c>max-query-rows: 5</c>, so every window
/// is 4 rows plus the sentinel.
/// </summary>
public sealed class ChatConnectorRowCeilingTests : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private const int Ceiling = 5;
    private const int RowCount = 40;

    private readonly string _connString = $"Data Source=bifrost_chat_ceiling_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IQueryIntentExecutor _reads = null!;

    private static readonly string[] Rules =
    {
        $":root {{ {MetadataKeys.Model.MaxQueryRows}: {Ceiling} }}",
        "main.notes { chat-connector: explore }",
        "main.links { chat-connector: media; chat-media-column: url }",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL)");
        await Exec("CREATE TABLE links (id INTEGER PRIMARY KEY, url TEXT NOT NULL)");
        for (var i = 1; i <= RowCount; i++)
        {
            await Exec($"INSERT INTO notes (id, body) VALUES ({i}, 'note {i}')");
            await Exec($"INSERT INTO links (id, url) VALUES ({i}, 'https://example.com/{i}')");
        }

        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, async () =>
        {
            var factory = new SqliteDbConnFactory(_connString);
            var model = await new DbModelLoader(factory, new MetadataLoader(Rules)).LoadAsync();
            return new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model,
                ["dbSchema"] = DbSchema.FromModel(model),
                ["connFactory"] = factory,
            });
        });
        _reads = new QueryIntentExecutor(
            pathCache,
            new QueryTransformerService(new FilterTransformersWrap { Transformers = Array.Empty<IFilterTransformer>() }));
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<JsonElement> RunAsync(IChatConnector connector, string tool, string input)
    {
        var result = await connector.ExecuteAsync(
            tool, input, EndpointPath, new Dictionary<string, object?>(), CancellationToken.None);
        result.IsError.Should().BeFalse();
        return JsonDocument.Parse(result.TextPayload).RootElement.Clone();
    }

    [Fact]
    public async Task Explore_under_the_ceiling_reports_the_cut()
    {
        var payload = await RunAsync(new ExploreChatConnector(_reads), "explore_notes", "{}");

        payload.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64())
            .Should().Equal(1, 2, 3, 4);
        payload.GetProperty("note").GetString().Should().Be("showing 4 of at least 5 rows; narrow with filters");
    }

    [Fact]
    public async Task Media_under_the_ceiling_reports_the_cut()
    {
        var payload = await RunAsync(new MediaChatConnector(_reads), "media_links", "{}");

        payload.GetProperty("rows").GetArrayLength().Should().Be(4);
        payload.GetProperty("note").GetString().Should().Be("showing 4 of at least 5 rows; narrow with filters");
    }

    [Fact]
    public async Task Aggregate_under_the_ceiling_reports_the_cut()
    {
        var payload = await RunAsync(new AggregateChatConnector(_reads), "aggregate_notes",
            """{"groupBy":["id"],"measures":[{"fn":"count"}]}""");

        payload.GetProperty("returnedCount").GetInt32().Should().Be(4);
        payload.GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Control_a_page_inside_the_ceiling_is_complete()
    {
        var payload = await RunAsync(new ExploreChatConnector(_reads), "explore_notes",
            """{"filters":{"id":{"_lte":3}}}""");

        payload.GetProperty("rows").GetArrayLength().Should().Be(3);
        payload.TryGetProperty("note", out _).Should().BeFalse();
    }
}
