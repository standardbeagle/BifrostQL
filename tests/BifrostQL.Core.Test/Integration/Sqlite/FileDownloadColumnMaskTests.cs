using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Crypto;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.DirectTransfer;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A file column the read policy masks answers <c>_fileDownload</c> as an empty one does: null,
/// whatever the row holds. A caller who may read the column still gets the file.
/// </summary>
public sealed class FileDownloadColumnMaskTests : IAsyncLifetime
{
    private const string Grant = "documents.view_file";
    private const string ReadRequires = "main.documents { policy-actions: read }\nmain.documents.file_data { read-requires: documents.view_file }";
    private const string DenyModeNull =
        "main.documents { policy-actions: read; policy-read-deny: file_data; policy-read-deny-roles: contractor; deny-mode: null }";

    private const string Encrypted =
        "main.documents { policy-actions: read }\nmain.documents.file_data { encrypt: aes-256-gcm; key-ref: config:files; unmask-role: file_admin }";

    private const string StoredRow = "1";
    private const string EmptyRow = "2";
    private const string CorruptRow = "3";
    private const string AbsentRow = "99";

    private readonly string _connectionString = $"Data Source=bifrost_file_mask_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly string _bucketDir = Path.Join(Path.GetTempPath(), $"bifrost-file-mask-{Guid.NewGuid():N}");
    private readonly EnvelopeKeyManager _keys = new(
        new ConfigRootKeyProvider(Enumerable.Range(1, FieldCipher.KeySize).Select(i => (byte)i).ToArray()),
        new InMemoryDataEncryptionKeyStore());
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        Directory.CreateDirectory(_bucketDir);
        await File.WriteAllTextAsync(Path.Join(_bucketDir, "doc.txt"), "contents");

        var pointer = new FileMetadata
        {
            FileKey = "doc.txt",
            ContentType = "text/plain",
            Size = 8,
            BucketName = _bucketDir,
            ProviderType = "local",
        }.ToJson().Replace("'", "''");
        await using var cmd = new SqliteCommand(
            $"""
            CREATE TABLE documents (id INTEGER PRIMARY KEY, file_data TEXT NULL);
            INSERT INTO documents VALUES ({StoredRow}, '{pointer}'), ({EmptyRow}, NULL), ({CorruptRow}, 'not a pointer');
            """, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _keepAlive.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_bucketDir))
            Directory.Delete(_bucketDir, recursive: true);
    }

    private Task<object?> DownloadAsync(string rule, string recordId, params string[] roles)
        => DownloadAsync(rule, recordId, disposition: null, roles);

    private async Task<object?> DownloadAsync(string rule, string recordId, string? disposition, string[] roles)
    {
        var connFactory = new SqliteDbConnFactory(_connectionString);
        var model = await new DbModelLoader(connFactory, new MetadataLoader(rule.Split('\n'))).LoadAsync();
        model.GetTableFromDbName("documents").ColumnLookup["file_data"]
            .Metadata[MetadataKeys.Storage.Config] = $"bucket:{_bucketDir};provider:local";

        await using var services = new ServiceCollection()
            .AddSingleton<IFilterTransformers>(new FilterTransformersWrap
            {
                Transformers = new IFilterTransformer[] { new PolicyFilterTransformer() },
            })
            .AddSingleton(_keys)
            .AddSingleton<IDirectTransferRoutes>(new Routes())
            .BuildServiceProvider();
        var context = new FileResolverTestContext(connFactory, model, new Dictionary<string, object?>
        {
            ["table"] = "documents",
            ["column"] = "file_data",
            ["recordId"] = recordId,
            ["disposition"] = disposition,
        }, services);
        context.UserContext["user_id"] = "u1";
        context.UserContext["roles"] = roles;

        return await new FileDownloadResolver(new FileStorageService()).ResolveAsync(context);
    }

    [Theory]
    [InlineData(ReadRequires, StoredRow)]
    [InlineData(ReadRequires, EmptyRow)]
    [InlineData(ReadRequires, CorruptRow)]
    [InlineData(ReadRequires, AbsentRow)]
    [InlineData(DenyModeNull, StoredRow)]
    [InlineData(DenyModeNull, EmptyRow)]
    [InlineData(DenyModeNull, CorruptRow)]
    [InlineData(DenyModeNull, AbsentRow)]
    public async Task A_masked_file_column_answers_null_whatever_the_row_holds(string rule, string recordId)
    {
        foreach (var disposition in new[] { null, "INLINE", "ATTACHMENT" })
            (await DownloadAsync(rule, recordId, disposition, new[] { "contractor" })).Should().BeNull();
    }

    [Theory]
    [InlineData(ReadRequires, Grant)]
    [InlineData(DenyModeNull, "staff")]
    public async Task A_caller_who_may_read_the_column_gets_the_file(string rule, string role)
    {
        var file = (await DownloadAsync(rule, StoredRow, role)).Should().BeOfType<FileDownloadResult>().Subject;

        file.FileKey.Should().Be("doc.txt");
        file.AccessUrl.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(ReadRequires, Grant)]
    [InlineData(DenyModeNull, "staff")]
    public async Task A_caller_who_may_read_the_column_gets_an_address_to_open(string rule, string role)
        => (await DownloadAsync(rule, StoredRow, "ATTACHMENT", new[] { role })).Should().BeOfType<FileDownloadResult>()
            .Which.AccessUrl.Should().Be("/open/doc.txt");

    private sealed class Routes : IDirectTransferRoutes
    {
        public string UploadAddress(string secret) => throw new NotSupportedException();
        public string DownloadAddress(SharedFile file, DateTimeOffset expiresAt) => "/open/" + file.FileKey;
    }

    [Fact]
    public async Task A_caller_who_may_read_the_column_is_told_of_a_corrupt_pointer_and_gets_null_for_an_empty_one()
    {
        (await DownloadAsync(ReadRequires, EmptyRow, Grant)).Should().BeNull();
        var corrupt = () => DownloadAsync(ReadRequires, CorruptRow, Grant);
        await corrupt.Should().ThrowAsync<BifrostExecutionError>().WithMessage("*corrupt*");
    }

    [Fact]
    public async Task An_encrypted_file_column_gives_the_file_to_the_unmask_role_only()
    {
        await using (var read = new SqliteCommand($"SELECT file_data FROM documents WHERE id = {StoredRow}", _keepAlive))
        await using (var write = new SqliteCommand($"UPDATE documents SET file_data = $value WHERE id = {StoredRow}", _keepAlive))
        {
            var pointer = (string)(await read.ExecuteScalarAsync())!;
            write.Parameters.AddWithValue("$value", FieldCipher.Encrypt(
                await _keys.GetDataKeyAsync("config:files"), pointer, CryptoAad.Build("main", "documents", "file_data")));
            await write.ExecuteNonQueryAsync();
        }

        (await DownloadAsync(Encrypted, StoredRow, "file_admin")).Should().BeOfType<FileDownloadResult>()
            .Which.FileKey.Should().Be("doc.txt");
        var redacted = () => DownloadAsync(Encrypted, StoredRow, "staff");
        await redacted.Should().ThrowAsync<BifrostExecutionError>("the redacted value names no file");
    }
}
