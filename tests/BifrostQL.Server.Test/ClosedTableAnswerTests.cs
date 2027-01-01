using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>_canCreate</c>, <c>_fileUploadTarget</c>, <c>_fileUpload</c> and <c>_fileDelete</c> follow
/// <c>_dbSchema</c>: a table it does not list to the caller answers as one that does not exist, whatever
/// else the request names, and a listed one keeps its own refusals. What succeeds without the
/// table being listed still does. The whole response is compared, over the real endpoint stack.
/// </summary>
public sealed class ClosedTableAnswerTests : IAsyncLifetime
{
    private const string RoleHeader = "X-Test-Role";
    private const string Missing = "no_docs";
    private const string NotFound = "The requested table was not found.";

    private const string CanCreate = "query($table: String!, $values: JSON) { _canCreate(table: $table, values: $values) }";

    private const string Target =
        "mutation($table: String!, $column: String!, $id: String, $type: String, $size: Int!) { " +
        "_fileUploadTarget(table: $table, column: $column, recordId: $id, contentType: $type, size: $size) { uploadToken } }";

    private const string Upload =
        "mutation($table: String!, $column: String!, $id: String!, $file: Upload, $token: String) { " +
        "_fileUpload(table: $table, column: $column, recordId: $id, file: $file, uploadToken: $token) { success } }";

    private const string Delete =
        "mutation($table: String!, $column: String!, $id: String!) { _fileDelete(table: $table, column: $column, recordId: $id) }";

    private static readonly string File1 = Convert.ToBase64String(new byte[] { 1, 2, 3 });

    /// <summary>Requests for each field; the table is added per call.</summary>
    private static readonly Dictionary<string, (string Query, Dictionary<string, object?> Variables)> Requests = new()
    {
        ["canCreate, nothing"] = (CanCreate, new() { ["values"] = new { } }),
        ["canCreate, a column"] = (CanCreate, new() { ["values"] = new { title = "x" } }),
        ["canCreate, no such column"] = (CanCreate, new() { ["values"] = new { nope = "x" } }),
        ["target, a new row"] = (Target, new() { ["column"] = "sent", ["size"] = 3 }),
        ["target, a row"] = (Target, new() { ["column"] = "sent", ["size"] = 3, ["id"] = "1" }),
        ["target, no such row"] = (Target, new() { ["column"] = "sent", ["size"] = 3, ["id"] = "99" }),
        ["target, not a key"] = (Target, new() { ["column"] = "sent", ["size"] = 3, ["id"] = "x" }),
        ["target, no file column"] = (Target, new() { ["column"] = "title", ["size"] = 3 }),
        ["target, no such column"] = (Target, new() { ["column"] = "nope", ["size"] = 3 }),
        ["target, too large"] = (Target, new() { ["column"] = "sent", ["size"] = 5000 }),
        ["target, type refused"] = (Target, new() { ["column"] = "sent", ["size"] = 3, ["type"] = "text/html" }),
        ["upload, the bytes"] = (Upload, new() { ["column"] = "inline", ["id"] = "1", ["file"] = File1 }),
        ["upload, no such row"] = (Upload, new() { ["column"] = "inline", ["id"] = "99", ["file"] = File1 }),
        ["upload, not a key"] = (Upload, new() { ["column"] = "inline", ["id"] = "x", ["file"] = File1 }),
        ["upload, a token"] = (Upload, new() { ["column"] = "sent", ["id"] = "1", ["token"] = "t" }),
        ["upload, no file column"] = (Upload, new() { ["column"] = "title", ["id"] = "1", ["file"] = File1 }),
        ["upload, no such column"] = (Upload, new() { ["column"] = "nope", ["id"] = "1", ["file"] = File1 }),
        ["delete, a file"] = (Delete, new() { ["column"] = "inline", ["id"] = "1" }),
        ["delete, not a key"] = (Delete, new() { ["column"] = "inline", ["id"] = "x" }),
        ["delete, no file column"] = (Delete, new() { ["column"] = "title", ["id"] = "1" }),
        ["delete, no such column"] = (Delete, new() { ["column"] = "nope", ["id"] = "1" }),
    };

    private readonly string _connString = $"Data Source=closed_answer_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly string _bucketDir = Path.Combine(Path.GetTempPath(), $"bifrost-closed-answer-{Guid.NewGuid():N}");
    private SqliteConnection _keepAlive = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_bucketDir);
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        var tables = new[] { "closed_docs", "drop_docs", "bare_docs", "shown_docs" };
        foreach (var table in tables)
            await ExecAsync(
                $"CREATE TABLE {table} (id INTEGER PRIMARY KEY, title TEXT NULL, sent TEXT NULL, inline TEXT NULL);" +
                $"INSERT INTO {table} (id, title) VALUES (1, 'one');");
        await ExecAsync(
            "CREATE TABLE uploads (token_hash TEXT PRIMARY KEY, tenant TEXT NOT NULL, caller TEXT NOT NULL, table_name TEXT NOT NULL, " +
            "column_name TEXT NOT NULL, file_key TEXT NOT NULL, size BIGINT NOT NULL, content_type TEXT NOT NULL, original_name TEXT NULL, " +
            "created_at TEXT NOT NULL, expires_at TEXT NOT NULL, used_at TEXT NULL);");

        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                {
                    e.ConnectionString = _connString;
                    e.Provider = "sqlite";
                    e.Path = "/graphql";
                    e.DisableAuth = true;
                    e.Metadata = new[]
                        {
                            $":root {{ storage: `provider:local;bucket:{_bucketDir}`; file-upload-store: main.uploads }}",
                            "main.uploads { visibility: hidden }",
                            "main.closed_docs { policy-actions: read[boss], create[boss], update[boss], delete[boss] }",
                            "main.drop_docs { policy-actions: read[boss], create, update }",
                            "main.bare_docs { policy-actions: read; policy-read-deny: id, title, sent, inline }",
                            "main.shown_docs { policy-actions: read }",
                        }
                        .Concat(tables.Select(t => $"main.{t}.sent {{ file: `type:document;maxSize:1000;accept:application/pdf,application/octet-stream;upload:hosted` }}"))
                        .Concat(tables.Select(t => $"main.{t}.inline {{ file: document }}"))
                        .ToArray();
                }));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    if (context.Request.Headers.TryGetValue(RoleHeader, out var role))
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(
                            new[] { new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(ClaimTypes.Role, role.ToString()) }, "test"));
                    return next(context);
                });
                app.UseBifrostEndpoints();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        await _keepAlive.DisposeAsync();
        Directory.Delete(_bucketDir, recursive: true);
    }

    private async Task ExecAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string> PostAsync(string query, object? variables, string? role = "member")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8, "application/json"),
        };
        if (role is not null)
            request.Headers.Add(RoleHeader, role);
        using var response = await _client.SendAsync(request);
        return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
    }

    private Task<string> AskAsync(string request, string table, string? role = "member")
    {
        var (query, variables) = Requests[request];
        return PostAsync(query, new Dictionary<string, object?>(variables) { ["table"] = table }, role);
    }

    public static TheoryData<string> EveryRequest() => new(Requests.Keys);

    [Theory]
    [MemberData(nameof(EveryRequest))]
    public async Task A_table_that_is_not_listed_answers_like_one_that_does_not_exist(string request)
    {
        foreach (var role in new[] { "member", null })
        {
            var missing = await AskAsync(request, Missing, role);

            missing.Should().Contain(NotFound);
            (await AskAsync(request, "closed_docs", role)).Should().Be(missing);
            (await AskAsync(request, "main.closed_docs", role)).Should().Be(missing);
            (await AskAsync(request, "bare_docs", role)).Should().Be(missing, "no column of it is listed");
        }
    }

    [Fact]
    public async Task The_schema_lists_only_the_tables_that_keep_their_own_refusals()
    {
        var listed = await PostAsync("{ _dbSchema { dbName } }", null);

        listed.Should().Contain("shown_docs").And.NotContain("closed_docs").And.NotContain("drop_docs").And.NotContain("bare_docs");

        (await AskAsync("canCreate, a column", "shown_docs")).Should().Contain("\"_canCreate\":false");
        foreach (var request in new[] { "target, a new row", "target, a row", "target, no such column", "upload, the bytes", "upload, a token", "delete, a file" })
            (await AskAsync(request, "shown_docs")).Should().Contain("ACCESS_DENIED", request).And.NotContain(NotFound);
        foreach (var request in new[] { "upload, no such column", "delete, no such column" })
            (await AskAsync(request, "shown_docs")).Should().Contain("nope", request);
    }

    [Fact]
    public async Task A_caller_who_may_write_a_table_that_is_not_listed_still_writes_it()
    {
        (await AskAsync("canCreate, a column", "drop_docs")).Should().Contain("\"_canCreate\":true");
        (await AskAsync("target, a new row", "drop_docs")).Should().Contain("\"uploadToken\":\"");

        foreach (var request in new[] { "canCreate, no such column", "target, no such column", "target, too large", "upload, the bytes", "delete, a file" })
            (await AskAsync(request, "drop_docs")).Should().Be(await AskAsync(request, Missing), request);
    }

    [Fact]
    public async Task A_caller_who_may_use_the_table_is_served()
    {
        (await AskAsync("canCreate, a column", "closed_docs", "boss")).Should().Contain("\"_canCreate\":true");
        (await AskAsync("target, a new row", "closed_docs", "boss")).Should().Contain("\"uploadToken\":\"");
        (await AskAsync("upload, the bytes", "closed_docs", "boss")).Should().Contain("\"success\":true");
        (await AskAsync("delete, a file", "closed_docs", "boss")).Should().Contain("\"_fileDelete\":true");
    }
}
