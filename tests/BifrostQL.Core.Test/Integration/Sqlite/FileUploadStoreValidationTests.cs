using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// Model-load validation of uploads by token: a column with <c>upload</c> needs a
/// <c>file-upload-store</c> naming a hidden table with every store column, keyed by the token's hash.
/// </summary>
public sealed class FileUploadStoreValidationTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_file_upload_store_validation;Mode=Memory;Cache=Shared";
    private const string ByToken = "main.docs.file { file: `type:document;upload:hosted`; storage: `bucket:/tmp/x;provider:local` }";

    private const string Columns =
        "tenant TEXT NOT NULL, caller TEXT NOT NULL, table_name TEXT NOT NULL, column_name TEXT NOT NULL, file_key TEXT NOT NULL, " +
        "size INTEGER NOT NULL, content_type TEXT NOT NULL, original_name TEXT NULL, created_at TEXT NOT NULL, expires_at TEXT NOT NULL";

    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await Exec("CREATE TABLE docs (id INTEGER PRIMARY KEY, file TEXT NULL)");
        await Exec($"CREATE TABLE uploads (token_hash TEXT PRIMARY KEY, {Columns}, used_at TEXT NULL)");
        await Exec($"CREATE TABLE short_store (token_hash TEXT PRIMARY KEY, {Columns})");
        await Exec($"CREATE TABLE unkeyed_store (id INTEGER PRIMARY KEY, token_hash TEXT NOT NULL, {Columns}, used_at TEXT NULL)");
        // Keyed by the hash and the tenant: one token could be two rows.
        await Exec($"CREATE TABLE wide_store (token_hash TEXT NOT NULL, {Columns}, used_at TEXT NULL, PRIMARY KEY (token_hash, tenant))");
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task AHiddenStoreWithEveryColumn_Loads()
        => (await LoadErrorsAsync(":root { file-upload-store: main.uploads }", "main.uploads { visibility: hidden }", ByToken))
            .Should().BeEmpty();

    [Fact]
    public async Task AColumnOfUploadsByToken_WithoutAStore_IsRefused()
        => (await LoadErrorsAsync(ByToken)).Should().Contain(
            "[file-upload-store]: 1 column(s) set 'upload' but no upload store is configured.");

    [Fact]
    public async Task AStoreNamingNoTable_IsRefused()
        => (await LoadErrorsAsync(":root { file-upload-store: main.nope }", ByToken)).Should().Contain(
            "[file-upload-store]: 'main.nope' does not name an existing table.");

    [Fact]
    public async Task AStoreCallersCanRead_IsRefused()
        => (await LoadErrorsAsync(":root { file-upload-store: main.uploads }", ByToken)).Should().Contain(
            "store table 'main.uploads' must be 'visibility: hidden'");

    [Fact]
    public async Task AStoreMissingAColumn_IsRefused()
        => (await LoadErrorsAsync(":root { file-upload-store: main.short_store }", "main.short_store { visibility: hidden }", ByToken))
            .Should().Contain("store table 'main.short_store' is missing required column(s): used_at.");

    [Theory]
    [InlineData("unkeyed_store")]
    [InlineData("wide_store")]
    public async Task AStoreNotKeyedByTheHashAlone_IsRefused(string store)
        => (await LoadErrorsAsync($":root {{ file-upload-store: main.{store} }}", $"main.{store} {{ visibility: hidden }}", ByToken))
            .Should().Contain($"store table 'main.{store}' needs 'token_hash' as its primary key.");

    [Theory]
    [InlineData("local", true)]
    [InlineData("s3", false)]
    public async Task PresignedUploads_OnAStoreWithoutSignedAddresses_AreRefused(string provider, bool refused)
    {
        var errors = await LoadErrorsAsync(":root { file-upload-store: main.uploads }", "main.uploads { visibility: hidden }",
            $"main.docs.file {{ file: `type:document;upload:presigned`; storage: `bucket:x;provider:{provider}` }}");

        errors.Contains("the local provider has no signed addresses; set 'upload:hosted'").Should().Be(refused);
    }

    private static async Task<string> LoadErrorsAsync(params string[] rules)
    {
        try
        {
            await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(rules)).LoadAsync();
            return string.Empty;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }
}
