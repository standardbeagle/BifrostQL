using System.Globalization;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Storage;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// <c>_fileUpload</c> / <c>_fileDownload</c> as a GraphQL client sees them, through the real
/// endpoint stack and a local bucket.
/// <list type="bullet">
/// <item><c>uploadedAt</c> / <c>expiresAt</c> were declared <c>String</c> while the resolvers
/// returned <see cref="DateTime"/>; the String scalar refused the value, so selecting either field
/// answered <c>null</c> plus an <c>INVALID_OPERATION</c> error.</item>
/// <item>Storage refusals the caller can fix (size cap, missing or disallowed content type, a key
/// that leaves the bucket) were <see cref="InvalidOperationException"/>s, which reach the wire as
/// "Error trying to resolve field ..." with <c>INVALID_OPERATION</c>: no reason, no stable code.</item>
/// </list>
/// </summary>
public sealed class FileStorageGraphQlWireTests : IAsyncLifetime
{
    private static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47 };

    private readonly string _connString =
        $"Data Source=file_wire_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly string _bucketDir =
        Path.Combine(Path.GetTempPath(), $"bifrost-file-wire-{Guid.NewGuid():N}");
    private SqliteConnection _keepAlive = null!;
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_bucketDir);
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await ExecAsync(
            "CREATE TABLE docs (id INTEGER PRIMARY KEY, title TEXT NULL, avatar TEXT NULL);" +
            "INSERT INTO docs (id, title) VALUES (1, 'one'), (2, 'two');");

        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services => services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
            {
                e.ConnectionString = _connString;
                e.Provider = "sqlite";
                e.Path = "/graphql";
                e.DisableAuth = true;
                e.Metadata = new[]
                {
                    $"main.docs.avatar {{ storage: `provider:local;bucket:{_bucketDir};maxsize:8;mimetypes:image/png` }}",
                };
            })));
            web.Configure(app => app.UseBifrostEndpoints());
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        await _keepAlive.DisposeAsync();
        if (Directory.Exists(_bucketDir)) Directory.Delete(_bucketDir, recursive: true);
    }

    private async Task ExecAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<JsonElement> PostAsync(string query, object? variables = null)
    {
        var body = JsonSerializer.Serialize(new { query, variables });
        using var response = await _client.PostAsync("/graphql", new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private Task<JsonElement> UploadAsync(byte[] file, string? contentType, string selection = "success fileKey")
    {
        var contentArg = contentType is null ? "" : ", contentType: $ct";
        var ctVar = contentType is null ? "" : ", $ct: String";
        var variables = new Dictionary<string, object?> { ["f"] = Convert.ToBase64String(file) };
        if (contentType is not null) variables["ct"] = contentType;
        return PostAsync(
            $"mutation U($f: Upload!{ctVar}) {{ _fileUpload(table: \"docs\", column: \"avatar\", recordId: \"1\", file: $f, filename: \"a.png\"{contentArg}) {{ {selection} }} }}",
            variables);
    }

    private static void ShouldHaveNoErrors(JsonElement root)
        => root.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());

    private static JsonElement SingleError(JsonElement root)
    {
        root.TryGetProperty("errors", out var errors).Should().BeTrue(root.ToString());
        errors.GetArrayLength().Should().Be(1, root.ToString());
        return errors[0];
    }

    private static string Code(JsonElement error) => error.GetProperty("extensions").GetProperty("code").GetString()!;

    private static DateTime ParseUtc(JsonElement value)
        => DateTime.Parse(value.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    [Fact]
    public async Task UploadedAt_IsSelectableOnTheUploadResult()
    {
        var before = DateTime.UtcNow.AddMinutes(-1);

        var root = await UploadAsync(Png, "image/png", "success uploadedAt");

        ShouldHaveNoErrors(root);
        var result = root.GetProperty("data").GetProperty("_fileUpload");
        result.GetProperty("success").GetBoolean().Should().BeTrue();
        ParseUtc(result.GetProperty("uploadedAt")).Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task UploadedAtAndExpiresAt_AreSelectableOnTheDownloadResult()
    {
        ShouldHaveNoErrors(await UploadAsync(Png, "image/png"));
        var now = DateTime.UtcNow;

        var root = await PostAsync(
            "{ _fileDownload(table: \"docs\", column: \"avatar\", recordId: \"1\", expirationMinutes: 15) { fileKey uploadedAt expiresAt } }");

        ShouldHaveNoErrors(root);
        var result = root.GetProperty("data").GetProperty("_fileDownload");
        ParseUtc(result.GetProperty("uploadedAt")).Should().BeCloseTo(now, TimeSpan.FromMinutes(1));
        ParseUtc(result.GetProperty("expiresAt")).Should().BeCloseTo(now.AddMinutes(15), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task OversizeUpload_AnswersFileTooLarge()
    {
        var error = SingleError(await UploadAsync(new byte[9], "image/png"));

        Code(error).Should().Be(FileStorageErrors.FileTooLargeCode);
        error.GetProperty("message").GetString().Should().Be("File size (9 bytes) exceeds maximum allowed (8 bytes)");
    }

    [Fact]
    public async Task UploadWithoutContentType_AnswersContentTypeRequired()
    {
        var error = SingleError(await UploadAsync(Png, contentType: null));

        Code(error).Should().Be(FileStorageErrors.ContentTypeRequiredCode);
        error.GetProperty("message").GetString().Should().Contain("Content type is required");
    }

    [Fact]
    public async Task UploadWithDisallowedContentType_AnswersContentTypeNotAllowed()
    {
        var error = SingleError(await UploadAsync(Png, "text/html"));

        Code(error).Should().Be(FileStorageErrors.ContentTypeNotAllowedCode);
        error.GetProperty("message").GetString().Should().Contain("'text/html' is not allowed");
    }

    [Fact]
    public async Task DownloadOfAStoredKeyOutsideTheBucket_AnswersInvalidStorageKey()
    {
        // The pointer is an ordinary writable column value, so a stored absolute key is reachable.
        var pointer = new FileMetadata { FileKey = "/etc/passwd", Size = 1, UploadedAt = DateTime.UtcNow }.ToJson();
        await ExecAsync($"UPDATE docs SET avatar = '{pointer.Replace("'", "''")}' WHERE id = 2");

        var root = await PostAsync(
            "{ _fileDownload(table: \"docs\", column: \"avatar\", recordId: \"2\") { fileKey accessUrl } }");

        var error = SingleError(root);
        Code(error).Should().Be(FileStorageErrors.InvalidStorageKeyCode);
        error.GetProperty("message").GetString().Should().Be("File key must be relative to the storage bucket.");
    }
}
