using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Recording;
using BifrostQL.Sqlite;
using BifrostQL.UI.NativeBridge;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// The SQL console's statements reach a recording as the <c>console</c> source, through the same
/// HTTP bridge and DI registration the desktop host uses: a success with its row count, a
/// failure with the fixed sentence (never the driver's message), and nothing while no recording runs.
/// </summary>
public sealed class ConsoleSourceBridgeTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"bifrost-dba-console-{Guid.NewGuid():N}.db");
    private WebApplication? _app;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var state = new ConnectionState();
        state.SetInitial($"Data Source={_file}", BifrostDbProvider.Sqlite);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var dba = DbaServices.Create(state);
        builder.Services.AddSingleton(dba);
        builder.Services.AddSingleton<IDbaWorkloadSink>(dba.Registry);
        _app = builder.Build();
        HttpBridgeEndpoint.Map(_app, state);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string kind, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/_bridge/{kind}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Bifrost-Bridge", "1");
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Console_statements_are_recorded_with_rows_and_a_failure_keeps_the_drivers_words_out()
    {
        (await PostAsync("exec-sql", """{"sql":"SELECT 'before' AS x"}""")).Status.Should().Be(HttpStatusCode.OK);

        var (_, start) = await PostAsync("dba-recording-start", """{"includeServer":false}""");
        var id = start.GetProperty("result").GetProperty("recordingId").GetString();

        (await PostAsync("exec-sql", """{"sql":"SELECT 1 AS a UNION ALL SELECT 2"}""")).Status.Should().Be(HttpStatusCode.OK);
        (await PostAsync("exec-sql", """{"sql":"SELECT * FROM no_such_table_xyz"}""")).Status.Should().NotBe(HttpStatusCode.OK);

        var (_, poll) = await PostAsync("dba-recording-poll", $$"""{"recordingId":"{{id}}"}""");
        var events = poll.GetProperty("result").GetProperty("events").EnumerateArray().ToArray();
        events.Should().HaveCount(2, "the statement before the recording is not in it");
        events[0].GetProperty("source").GetString().Should().Be("console");
        events[0].GetProperty("text").GetString().Should().Be("SELECT 1 AS a UNION ALL SELECT 2");
        events[0].GetProperty("rows").GetInt64().Should().Be(2);
        events[0].GetProperty("error").ValueKind.Should().Be(JsonValueKind.Null);
        events[0].GetProperty("fingerprint").GetString().Should().StartWith("f:");
        events[1].GetProperty("text").GetString().Should().Be("SELECT * FROM no_such_table_xyz");
        events[1].GetProperty("error").GetString().Should().Be(WorkloadReport.Failed);
        events[1].GetProperty("error").GetString().Should().NotContain("no_such_table_xyz");
    }
}
