using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Core.Storage;
using BifrostQL.Core.Storage.DirectTransfer;
using FluentAssertions;
using GraphQL;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test.Storage;

/// <summary>The parts of a direct upload that need no database: its keys, its copy's time limit, and what its sweep loads.</summary>
public sealed class DirectUploadsTests
{
    private const string A = "0123456789abcdef0123456789abcdef";
    private const string B = "fedcba9876543210fedcba9876543210";

    private static IDbTable Table(string name) => DbModelTestFixture.Create()
        .WithTable(name, t => t.WithSchema("dbo").WithPrimaryKey("id").WithColumn("file", "nvarchar"))
        .Build().Tables.Single();

    [Theory]
    [InlineData(".bifrost-staging")]
    [InlineData(".Bifrost-Staging")]
    [InlineData(".bifrost-staging.")]
    [InlineData(".bifrost-staging ")]
    public void ARowsKey_IsNeverInTheStagingFolder(string table)
    {
        FileMetadata.GenerateFileKey(table, "file", "1").Should().StartWith("_" + table + "/file/");

        var model = Table(table);
        var folder = $"_{table}/file/{A}";
        DirectUploads.Locate(model, model.ColumnLookup["file"], $"{folder}/{B}")
            .Should().Be(new DirectUploads.Location($".bifrost-staging/{folder}", folder, IsStaged: false));
        DirectUploads.Locate(model, model.ColumnLookup["file"], $".bifrost-staging/{folder}")
            .Should().Be(new DirectUploads.Location($".bifrost-staging/{folder}", folder, IsStaged: true));
    }

    [Theory]
    [InlineData("staged")]
    [InlineData("_staged")]
    [InlineData("bifrost-staging")]
    public void AnyOtherTablesKey_StartsWithItsOwnName(string table)
        => FileMetadata.GenerateFileKey(table, "file", "1").Should().StartWith(table + "/file/");

    [Theory]
    [InlineData($"docs/file/{A}")]
    [InlineData($".bifrost-staging/docs/file/{A}/{B}")]
    [InlineData($".bifrost-staging/other/file/{A}")]
    [InlineData($".bifrost-staging/docs/other/{A}")]
    [InlineData($"docs/file/{A}/../{B}")]
    [InlineData($"docs/file/../{A}")]
    [InlineData(".bifrost-staging/docs/file/1_20260101_ab.pdf")]
    [InlineData("")]
    public void AKeyThatIsNotAnUploadsOfTheColumn_LocatesNothing(string key)
    {
        var docs = Table("docs");
        DirectUploads.Locate(docs, docs.ColumnLookup["file"], key).Should().BeNull();
    }

    [Fact]
    public async Task ACopyThatTakesTooLong_IsRefusedAndRemoved()
    {
        var provider = Substitute.For<IDirectTransferProvider>();
        provider.CopyAsync(default!, default!, default!, default!, default!, default).ReturnsForAnyArgs(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return new StoredObject(3, "tag");
        });
        var bucket = new StorageBucketConfig { BucketName = "b" };
        var upload = new StagedUpload(
            null!, provider, bucket, new UploadRecord("hash", new UploadOwner("", "ann"), "dbo.docs", "file", ".bifrost-staging/x", 3, "text/html", null, false),
            new StoredObject(3, "tag"), new FileMetadata { FileKey = "docs/x" }, "dbo.docs.file", TimeProvider.System, TimeSpan.FromMilliseconds(50));

        var act = () => upload.WriteAsync<int>(_ => throw new InvalidOperationException("nothing may be written"), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        (await act.Should().ThrowAsync<BifrostExecutionError>()).Which.ErrorCode.Should().Be(FileStorageErrors.StorageFailedCode);
        await provider.Received(1).DeleteAsync(bucket, "docs/x", CancellationToken.None);
        await provider.Received(1).CopyAsync(
            bucket, ".bifrost-staging/x", new StoredObject(3, "tag"), "docs/x", "application/octet-stream", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheSweep_LoadsNoEndpoint()
    {
        var loads = 0;
        var endpoints = new PathCache<Inputs>();
        endpoints.AddLoader("/graphql", () =>
        {
            loads++;
            throw new InvalidOperationException("no database");
        });
        using var stop = new CancellationTokenSource();

        var running = new UploadSweep(endpoints, new FileStorageService()).RunAsync(stop.Token);

        running.IsCompleted.Should().BeFalse("it waits for its next turn");
        await stop.CancelAsync();
        await running.Invoking(r => r).Should().ThrowAsync<OperationCanceledException>();
        loads.Should().Be(0);
    }
}
