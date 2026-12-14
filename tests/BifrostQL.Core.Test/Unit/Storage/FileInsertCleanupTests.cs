using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Storage;
using FluentAssertions;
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
        new object[] { false, new OperationCanceledException(), false },
        new object[] { false, new BifrostExecutionError("refused"), false },
        // While committing: an answer from the database is a rollback; a lost connection is not an answer.
        new object[] { true, new BifrostExecutionError("a deferred constraint", new InvalidOperationException()), false },
        new object[] { true, new OperationCanceledException(), true },
        new object[] { true, new TimeoutException(), true },
        new object[] { true, new BifrostExecutionError("connection failed", new IOException("broken pipe")), true },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailedWrite_KeepsItsFileOnlyWhenTheCommitMayHaveHappened(bool rowWritten, Exception failure, bool kept)
    {
        var insert = Insert();

        var act = () => insert.RunAsync(async () =>
        {
            await insert.StoreAsync(CancellationToken.None);
            Files().Should().ContainSingle();
            if (rowWritten) insert.RowWritten();
            throw failure;
        });

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure, "the write's own failure is the answer");
        Files().Should().HaveCount(kept ? 1 : 0);
    }

    [Fact]
    public async Task AFailureAfterTheCommit_KeepsTheFile()
    {
        var insert = Insert();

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

    private FileInsert Insert()
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Storage.Config, $"bucket:{_bucket};provider:local")
            .WithTable("papers", t => t.WithSchema("dbo").WithPrimaryKey("id")
                .WithColumn("scan", "nvarchar").WithColumnMetadata("scan", MetadataKeys.FileStorage.File, "document"))
            .Build();
        return FileInsert.Bind(new FileStorageService(), model.Tables.Single(), model, new Dictionary<string, object?>
        {
            ["scan"] = new Dictionary<string, object?> { ["content"] = new byte[] { 1, 2, 3 }, ["filename"] = "a.pdf" },
        });
    }

    private string[] Files()
        => Directory.Exists(_bucket) ? Directory.GetFiles(_bucket, "*", SearchOption.AllDirectories) : Array.Empty<string>();
}
