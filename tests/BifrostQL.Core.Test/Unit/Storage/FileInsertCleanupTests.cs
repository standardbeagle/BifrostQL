using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Storage;

/// <summary>
/// When <see cref="FileInsert"/> removes the files of a write that failed, and when it keeps them:
/// a commit whose outcome is unknown may have left a row that points at the file.
/// </summary>
public sealed class FileInsertCleanupTests : IDisposable
{
    private readonly string _bucket = Path.Combine(Path.GetTempPath(), $"file-insert-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_bucket))
            Directory.Delete(_bucket, recursive: true);
    }

    public static IEnumerable<object[]> Failures() => new[]
    {
        // Before the row was written, whatever the failure, nothing can point at the file.
        new object[] { new OperationCanceledException() },
        new object[] { new IOException("broken pipe") },
        new object[] { new BifrostExecutionError("refused") },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailureBeforeTheRowWasWritten_RemovesItsFile(Exception failure)
    {
        var insert = await InsertAsync();

        var act = () => insert.RunAsync(async () =>
        {
            await insert.StoreAsync(CancellationToken.None);
            Files().Should().ContainSingle();
            throw failure;
        });

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure, "the write's own failure is the answer");
        Files().Should().BeEmpty();
    }

    /// <summary>How a commit fails, and whether the database thereby said it rolled the write back.</summary>
    public static IEnumerable<object[]> CommitFailures() => new[]
    {
        new object[] { new OperationCanceledException(), true },
        new object[] { new TimeoutException(), true },
        new object[] { new IOException("broken pipe"), true },
        new object[] { new InvalidOperationException("Connection is not open"), true },
        new object[] { new FakeDbException(null), true },
        new object[] { new FakeDbException("08006"), true },
        new object[] { new FakeDbException("57014"), true },
        new object[] { new FakeDbException("40003"), true },
        new object[] { new FakeDbException("23503"), false },
        new object[] { new FakeDbException("23514"), false },
        new object[] { new FakeDbException("40001"), false },
        new object[] { new FakeDbException("40P01"), false },
        new object[] { new FakeDbException("P0001"), false },
    };

    [Theory]
    [MemberData(nameof(CommitFailures))]
    public async Task AFailedCommit_KeepsTheFileUnlessTheDatabaseRolledBack_WhateverTheRollbackThrows(Exception commit, bool kept)
    {
        // Each of these has been a driver's answer to a rollback on a connection that is gone.
        foreach (var rollback in new Exception?[]
                 {
                     null, new IOException("rollback"), new InvalidOperationException("rollback"),
                     new ObjectDisposedException("rollback"), new FakeDbException("23503"), new TimeoutException("rollback"),
                 })
        {
            var insert = await InsertAsync();
            var before = Files().Length;
            var factory = Substitute.For<IDbConnFactory>();
            factory.GetConnection().Returns(_ => new FakeConnection(commit, rollback));

            var act = () => insert.RunAsync(async () =>
            {
                await insert.StoreAsync(CancellationToken.None);
                await MutationCommandExecutor.RunInTransactionAsync(factory, (_, _) =>
                {
                    insert.RowWritten();
                    return Task.CompletedTask;
                });
                return null;
            });

            var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
            (thrown is BifrostExecutionError ? thrown.InnerException : thrown).Should().BeSameAs(commit, "the rollback's failure must not hide the commit's");
            Files().Should().HaveCount(before + (kept ? 1 : 0));
        }
    }

    [Fact]
    public async Task AStoreThatTakesTooLong_IsRefused_AndRemoved()
    {
        StorageProviderRegistry.Register("never-ends", () => new NeverEndingProvider());
        var insert = await InsertAsync(new FileStorageService { InsertUploadTimeout = TimeSpan.FromMilliseconds(50) }, "never-ends");

        var act = () => insert.RunAsync(async () =>
        {
            await insert.StoreAsync(CancellationToken.None);
            return null;
        });

        (await act.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be(FileStorageErrors.StorageFailedCode);
        NeverEndingProvider.Deleted.Should().ContainSingle();
    }

    [Fact]
    public async Task AFailureAfterTheCommit_KeepsTheFile()
    {
        var insert = await InsertAsync();

        var act = () => insert.RunAsync(async () =>
        {
            await insert.StoreAsync(CancellationToken.None);
            insert.RowWritten();
            insert.Committed();
            throw new BifrostExecutionError("an observer failed");
        });

        await act.Should().ThrowAsync<BifrostExecutionError>();
        Files().Should().ContainSingle();
    }

    /// <summary>The host's missing bucket is its own fault, in the words <c>_fileUpload</c> uses, not an error without a reason.</summary>
    [Fact]
    public void AColumnWithoutABucket_IsRefusedAsAStorageFailure()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("papers", t => t.WithSchema("dbo").WithPrimaryKey("id")
                .WithColumn("scan", "nvarchar").WithColumnMetadata("scan", MetadataKeys.FileStorage.File, "document"))
            .Build();
        var insert = FileInsert.Bind(new FileStorageService(), model.Tables.Single(), model, new Dictionary<string, object?>
        {
            ["scan"] = new Dictionary<string, object?> { ["content"] = new byte[] { 1, 2, 3 } },
        });

        var act = insert.CheckFiles;

        act.Should().Throw<BifrostExecutionError>().Which.ErrorCode.Should().Be(FileStorageErrors.StorageFailedCode);
    }

    private async Task<FileInsert> InsertAsync(FileStorageService? storage = null, string provider = "local")
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Storage.Config, $"bucket:{_bucket};provider:{provider}")
            .WithTable("papers", t => t.WithSchema("dbo").WithPrimaryKey("id")
                .WithColumn("scan", "nvarchar").WithColumnMetadata("scan", MetadataKeys.FileStorage.File, "document"))
            .Build();
        var insert = FileInsert.Bind(storage ?? new FileStorageService(), model.Tables.Single(), model, new Dictionary<string, object?>
        {
            ["scan"] = new Dictionary<string, object?> { ["content"] = new byte[] { 1, 2, 3 }, ["filename"] = "a.pdf" },
        });
        await insert.MakePointersAsync(Substitute.For<IBifrostContext>(), CancellationToken.None);
        return insert;
    }

    private string[] Files()
        => Directory.Exists(_bucket) ? Directory.GetFiles(_bucket, "*", SearchOption.AllDirectories) : Array.Empty<string>();

    private sealed class FakeDbException(string? sqlState) : DbException("driver text")
    {
        public override string? SqlState => sqlState;
    }

    /// <summary>A connection whose transaction fails to commit, and then may fail to roll back.</summary>
    private sealed class FakeConnection(Exception commit, Exception? rollback) : DbConnection
    {
        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "";
        public override string DataSource => "";
        public override string ServerVersion => "";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Open() { }
        public override void Close() { }
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new FakeTransaction(this, commit, rollback);
    }

    private sealed class FakeTransaction(DbConnection connection, Exception commit, Exception? rollback) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => throw commit;
        public override void Rollback()
        {
            if (rollback is not null) throw rollback;
        }
    }

    private sealed class NeverEndingProvider : IStorageProvider
    {
        public static readonly ConcurrentBag<string> Deleted = new();
        public string ProviderType => "never-ends";

        public async Task<string> UploadAsync(StorageBucketConfig bucket, string key, byte[] content, string? contentType = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return key;
        }

        public Task DeleteAsync(StorageBucketConfig bucket, string key, CancellationToken cancellationToken = default)
        {
            Deleted.Add(key);
            return Task.CompletedTask;
        }

        public Task<byte[]> DownloadAsync(StorageBucketConfig bucket, string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(StorageBucketConfig bucket, string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GetPresignedUrlAsync(StorageBucketConfig bucket, string key, int expirationMinutes = 15, bool forUpload = false) => throw new NotSupportedException();
    }
}
