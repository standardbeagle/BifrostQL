using BifrostQL.Core.Model;
using BifrostQL.Core.Storage;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Model;

/// <summary>
/// A file column that no bucket backs, or whose bucket names a provider no package registered, loads:
/// the rest of the endpoint works. Its first upload used to be the first sign of the mistake, so the
/// model load logs a Warning that names the column and the fix.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class FileStorageAdvisoryTests : IAsyncLifetime
{
    private const string Unregistered = "no-such-store";
    private string _connectionString = null!;
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _connectionString = $"Data Source=bifrost_storage_advisory_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await new SqliteCommand(
            "CREATE TABLE products (id INTEGER PRIMARY KEY, photo TEXT NULL, manual TEXT NULL);", _keepAlive).ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<IReadOnlyList<string>> Warnings(params string[] metadata)
    {
        using var capture = new ErrorSinkCapture();
        await new DbModelLoader(new SqliteDbConnFactory(_connectionString), new MetadataLoader(metadata)).LoadAsync();
        return capture.Warnings;
    }

    [Fact]
    public async Task AFileColumnWithoutABucket_IsNamed()
        => (await Warnings("main.products.photo { file: `type:image` }"))
            .Should().ContainSingle().Which.Should()
            .Contain("main.products.photo").And.Contain("no 'storage' names a bucket");

    [Theory]
    [InlineData(":root { storage: `bucket:b;provider:no-such-store` }", "main.products.photo { file: `type:image` }")]
    [InlineData("main.products { storage: `bucket:b;provider:no-such-store` }", "main.products.photo { file: `type:image` }")]
    [InlineData("main.products.photo { storage: `bucket:b;provider:no-such-store` }", null)]
    public async Task AnUnregisteredProvider_IsNamed_WhereverTheBucketIsDeclared(string storage, string? file)
        => (await Warnings(file is null ? [storage] : [storage, file]))
            .Should().ContainSingle().Which.Should()
            .Contain("main.products.photo").And.Contain($"'{Unregistered}'").And.Contain("AwsStorageRegistration.Register()");

    [Fact]
    public async Task ColumnsWithAStoreThatWorks_AndBucketsNoColumnUses_GetNone()
    {
        StorageProviderRegistry.Register("advisory-store", () => new LocalStorageProvider());

        (await Warnings(
            ":root { storage: `bucket:b;provider:no-such-store` }",
            "main.products.photo { file: `type:image`; storage: `bucket:b` }",
            "main.products.manual { file: `type:document`; storage: `bucket:b;provider:Advisory-Store` }"))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task AFolderColumnWithoutABucket_IsNamed()
    {
        (await Warnings("main.products { file-folder: `assets:JSON:local:folder=x` }"))
            .Should().ContainSingle().Which.Should()
            .Contain("main.products.assets").And.Contain("no 'storage' names a bucket");
        (await Warnings("main.products { file-folder: `assets:JSON:local:folder=x,bucket=b` }")).Should().BeEmpty();
        (await Warnings(":root { storage: `bucket:b` }", "main.products { file-folder: `assets:JSON:local:folder=x` }"))
            .Should().BeEmpty();
    }
}
