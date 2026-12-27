using BifrostQL.Core.Storage;
using FluentAssertions;

namespace BifrostQL.Core.Test.Storage;

public class LocalStorageProviderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly LocalStorageProvider _provider;

    public LocalStorageProviderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDir);
        _provider = new LocalStorageProvider();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    #region ProviderType

    [Fact]
    public void ProviderType_ReturnsLocal()
    {
        Assert.Equal("local", _provider.ProviderType);
    }

    #endregion

    #region UploadAsync

    [Fact]
    public async Task UploadAsync_CreatesFile()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        var content = new byte[] { 1, 2, 3, 4, 5 };

        var path = await _provider.UploadAsync(config, "test.txt", content);

        Assert.True(File.Exists(path));
        var savedContent = await File.ReadAllBytesAsync(path);
        Assert.Equal(content, savedContent);
    }

    [Fact]
    public async Task UploadAsync_CreatesDirectories()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        var content = new byte[] { 1, 2, 3 };

        var path = await _provider.UploadAsync(config, "subdir/nested/file.txt", content);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task UploadAsync_WithPrefix_IncludesPrefixInPath()
    {
        var config = new StorageBucketConfig 
        { 
            BucketName = _tempDir,
            PathPrefix = "uploads"
        };
        var content = new byte[] { 1, 2, 3 };

        var path = await _provider.UploadAsync(config, "file.txt", content);

        Assert.Contains("uploads", path);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("nested/../../outside.txt")]
    [InlineData("/tmp/outside.txt")]
    public async Task UploadAsync_WithTraversalPath_Throws(string fileKey)
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() =>
            _provider.UploadAsync(config, fileKey, new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public async Task UploadAsync_WithBackslashTraversal_Throws()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        if (Path.DirectorySeparatorChar == '\\')
        {
            await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() =>
                _provider.UploadAsync(config, @"..\outside.txt", new byte[] { 1, 2, 3 }));
            return;
        }

        var path = await _provider.UploadAsync(config, @"..\outside.txt", new byte[] { 1, 2, 3 });
        Assert.StartsWith(_tempDir, path);
    }

    #endregion

    #region ListFolderAsync

    [Fact]
    public async Task ListFolderAsync_ReturnsFilesAndFolders()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        Directory.CreateDirectory(Path.Combine(_tempDir, "assets", "42", "images"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "assets", "42", "hero.jpg"), "jpg");

        var entries = await _provider.ListFolderAsync(config, "assets/42");

        Assert.Contains(entries, e => e is { Name: "images", IsFolder: true });
        Assert.Contains(entries, e => e is { Name: "hero.jpg", IsFolder: false, Size: 3 });
    }

    [Fact]
    public async Task ListFolderAsync_WithPrefix_ReturnsKeysRelativeToPrefix()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir, PathPrefix = "cms" };
        Directory.CreateDirectory(Path.Combine(_tempDir, "cms", "assets"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "cms", "assets", "file.txt"), "data");

        var entries = await _provider.ListFolderAsync(config, "assets");

        Assert.Contains(entries, e => e.Key == "assets/file.txt");
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/tmp/outside")]
    public async Task ListFolderAsync_WithTraversalPath_Throws(string folderKey)
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() =>
            _provider.ListFolderAsync(config, folderKey));
    }

    [Fact]
    public async Task DownloadAsync_FileKeyEscapingPrefix_Throws()
    {
        // With a per-tenant prefix, a row-persisted FileKey of "../other/x" would,
        // pre-fix, cancel the prefix and land in a sibling tenant's area while still
        // under the bucket root. Reject it.
        var config = new StorageBucketConfig { BucketName = _tempDir, PathPrefix = "tenant-a" };

        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() =>
            _provider.DownloadAsync(config, "../other/x"));
    }

    [Fact]
    public async Task ListFolderAsync_FolderValueEscapingWithDotDot_Throws()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir, PathPrefix = "tenant-a" };

        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() =>
            _provider.ListFolderAsync(config, ".."));
    }

    [Fact]
    public async Task ListFolderAsync_UrlDoesNotLeakAbsoluteServerPath()
    {
        // The returned Url must not expose the server's absolute filesystem layout.
        var config = new StorageBucketConfig { BucketName = _tempDir };
        Directory.CreateDirectory(Path.Combine(_tempDir, "assets"));
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "assets", "hero.jpg"), "jpg");

        var entries = await _provider.ListFolderAsync(config, "assets");

        entries.Should().NotBeEmpty();
        foreach (var entry in entries)
        {
            entry.Url.Should().NotBeNull();
            entry.Url!.Should().NotContain(_tempDir);
            entry.Url.Should().NotStartWith("file://");
        }
    }

    #endregion

    #region DownloadAsync

    [Fact]
    public async Task DownloadAsync_ReturnsFileContent()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        var content = new byte[] { 1, 2, 3, 4, 5 };
        var path = Path.Combine(_tempDir, "test.txt");
        await File.WriteAllBytesAsync(path, content);

        var downloaded = await _provider.DownloadAsync(config, "test.txt");

        Assert.Equal(content, downloaded);
    }

    [Fact]
    public async Task DownloadAsync_WithNonExistentFile_ThrowsFileNotFoundException()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        await Assert.ThrowsAsync<FileNotFoundException>(() => 
            _provider.DownloadAsync(config, "nonexistent.txt"));
    }

    #endregion

    #region OpenReadAsync

    [Fact]
    public async Task OpenReadAsync_ReturnsSeekableStreamOverFullContent()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        var content = new byte[] { 10, 20, 30, 40, 50 };
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "blob.bin"), content);

        await using var stream = await _provider.OpenReadAsync(config, "blob.bin");

        // A seekable stream is what lets a range read skip to the offset instead of
        // buffering the whole object — the property the S3 range path depends on.
        stream.CanSeek.Should().BeTrue();
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        ms.ToArray().Should().Equal(content);
    }

    [Fact]
    public async Task OpenReadAsync_SeekReadsOnlyTheRequestedSlice()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        var content = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "blob.bin"), content);

        await using var stream = await _provider.OpenReadAsync(config, "blob.bin");
        stream.Seek(40, SeekOrigin.Begin);
        var slice = new byte[10];
        var read = await stream.ReadAsync(slice);

        read.Should().Be(10);
        slice.Should().Equal(content[40..50]);
    }

    [Fact]
    public async Task OpenReadAsync_ZeroByteFile_YieldsEmptyStream()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "empty.bin"), Array.Empty<byte>());

        await using var stream = await _provider.OpenReadAsync(config, "empty.bin");

        stream.Length.Should().Be(0);
    }

    [Fact]
    public async Task OpenReadAsync_NonExistentFile_ThrowsFileNotFound()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        await Assert.ThrowsAsync<FileNotFoundException>(() => _provider.OpenReadAsync(config, "nope.bin"));
    }

    [Theory]
    [InlineData("../outside.bin")]
    [InlineData("nested/../../outside.bin")]
    [InlineData("/tmp/outside.bin")]
    public async Task OpenReadAsync_TraversalOrEscapeKey_Throws(string fileKey)
    {
        // A row-persisted FileKey is untrusted: a '..' or rooted key must be rejected
        // by the same guard the write/download paths use, before any file is opened.
        var config = new StorageBucketConfig { BucketName = _tempDir };

        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() => _provider.OpenReadAsync(config, fileKey));
    }

    [Fact]
    public async Task OpenReadAsync_FileKeyEscapingPrefix_Throws()
    {
        // A '..' that cancels the tenant prefix but stays under the bucket root would
        // read a sibling tenant's object; the prefix-aware guard must reject it.
        var config = new StorageBucketConfig { BucketName = _tempDir, PathPrefix = "tenant-a" };

        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() => _provider.OpenReadAsync(config, "../other/x"));
    }

    #endregion

    #region DeleteAsync

    [Fact]
    public async Task DeleteAsync_RemovesFile()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        var path = Path.Combine(_tempDir, "test.txt");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });

        await _provider.DeleteAsync(config, "test.txt");

        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task DeleteAsync_WithNonExistentFile_DoesNotThrow()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        await _provider.DeleteAsync(config, "nonexistent.txt");

        // Should not throw
    }

    #endregion

    #region ExistsAsync

    [Fact]
    public async Task ExistsAsync_WithExistingFile_ReturnsTrue()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };
        var path = Path.Combine(_tempDir, "test.txt");
        await File.WriteAllBytesAsync(path, new byte[] { 1, 2, 3 });

        var exists = await _provider.ExistsAsync(config, "test.txt");

        Assert.True(exists);
    }

    [Fact]
    public async Task ExistsAsync_WithNonExistentFile_ReturnsFalse()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        var exists = await _provider.ExistsAsync(config, "nonexistent.txt");

        Assert.False(exists);
    }

    #endregion

    #region GetPresignedUrlAsync

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("nested/../../outside.txt")]
    [InlineData("../tenant-b/secret.txt")]
    public async Task GetPresignedUrlAsync_TraversalKey_IsRefusedWithInvalidStorageKey(string fileKey)
    {
        // A row-persisted FileKey reaches this method verbatim from FileStorageService.GetFileUrlAsync.
        // A '..' segment must be refused like on every other key path, not minted into a
        // local:// reference that cancels the tenant prefix.
        var config = new StorageBucketConfig { BucketName = _tempDir, PathPrefix = "tenant-a" };

        var act = () => _provider.GetPresignedUrlAsync(config, fileKey);

        (await act.Should().ThrowAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(FileStorageErrors.InvalidStorageKeyCode);
    }

    [Fact]
    public async Task GetPresignedUrlAsync_ReturnsFilePath()
    {
        var config = new StorageBucketConfig { BucketName = _tempDir };

        var url = await _provider.GetPresignedUrlAsync(config, "test.txt");

        // Returns an opaque relative reference, not the absolute server disk path
        // (which would leak the storage root's filesystem layout).
        Assert.StartsWith("local://", url);
        Assert.Contains("test.txt", url);
        Assert.DoesNotContain(_tempDir, url);
    }

    #endregion

    #region Direct transfers

    private StorageBucketConfig TransferConfig => new() { BucketName = _tempDir, ProviderType = "local" };

    [Theory]
    [InlineData(9)]
    [InlineData(11)]
    [InlineData(0)]
    public async Task ReceiveAsync_StoresNothing_WhenTheContentIsAnotherSize(int length)
    {
        Assert.Equal(ReceiveOutcome.WrongSize, await _provider.ReceiveAsync(TransferConfig, ".bifrost-staging/x", new MemoryStream(new byte[length]), 10));

        Assert.Empty(Directory.GetFiles(_tempDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ReceiveAsync_NeverReplacesAFinishedFile()
    {
        var config = TransferConfig;
        // The second starts while the key is still free and finishes after the first.
        var slow = new SlowStream(new byte[] { 9, 9, 9 });
        var second = _provider.ReceiveAsync(config, ".bifrost-staging/x", slow, 3);
        await slow.Reading;
        Assert.Equal(ReceiveOutcome.Stored, await _provider.ReceiveAsync(config, ".bifrost-staging/x", new MemoryStream(new byte[] { 1, 2, 3 }), 3));
        slow.Open();

        Assert.Equal(ReceiveOutcome.AlreadyStored, await second);
        Assert.Equal(ReceiveOutcome.AlreadyStored, await _provider.ReceiveAsync(config, ".bifrost-staging/x", new MemoryStream(new byte[] { 8, 8, 8 }), 3));

        Assert.Equal(new byte[] { 1, 2, 3 }, await _provider.DownloadAsync(config, ".bifrost-staging/x"));
        Assert.Single(Directory.GetFiles(_tempDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ReceiveAsync_StoresOneOfManyFilesThatFinishTogether()
    {
        const int Senders = 8;
        for (var round = 0; round < 400; round++)
        {
            var key = $"in/{round}";
            using var together = new Barrier(Senders);
            // Each on a thread of its own, ending its body at the same moment as the rest.
            var outcomes = await Task.WhenAll(Enumerable.Range(1, Senders).Select(sender => Task.Factory.StartNew(
                () => (Sender: (byte)sender, Outcome: _provider.ReceiveAsync(
                    TransferConfig, key, new MeetingStream((byte)sender, together), 1).GetAwaiter().GetResult()),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

            var stored = Assert.Single(outcomes, o => o.Outcome == ReceiveOutcome.Stored);
            Assert.All(outcomes.Where(o => o != stored), o => Assert.Equal(ReceiveOutcome.AlreadyStored, o.Outcome));
            Assert.Equal(new[] { stored.Sender }, await _provider.DownloadAsync(TransferConfig, key));
        }
        Assert.Empty(Directory.GetFiles(Path.Combine(_tempDir, "in"), "*.partial"));
    }

    /// <summary>One byte, whose end every reader reaches together.</summary>
    private sealed class MeetingStream(byte value, Barrier together) : MemoryStream(new[] { value })
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            if (read == 0)
                together.SignalAndWait(TimeSpan.FromSeconds(30));
            return ValueTask.FromResult(read);
        }
    }

    private sealed class SlowStream(byte[] bytes) : MemoryStream(bytes)
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reading => _reading.Task;
        public void Open() => _open.SetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _reading.TrySetResult();
            await _open.Task;
            return Read(buffer.Span);
        }
    }

    [Fact]
    public async Task ListFolderAsync_LeavesLinksOut_WhereverTheyLead()
    {
        var outside = Directory.CreateTempSubdirectory("bifrost-outside-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(outside, "secret"), "");
            var folder = Directory.CreateDirectory(Path.Combine(_tempDir, "docs", "deep")).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, "x"), "");
            Directory.CreateSymbolicLink(Path.Combine(_tempDir, "docs", "link"), outside);
            File.CreateSymbolicLink(Path.Combine(folder, "file"), Path.Combine(outside, "secret"));
            File.CreateSymbolicLink(Path.Combine(folder, "nowhere"), Path.Combine(outside, "gone"));

            var keys = (await _provider.ListFolderAsync(TransferConfig, "docs", recursive: true)).Select(e => e.Key);

            Assert.Equal(new[] { "docs/deep", "docs/deep/x" }, keys);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task DiscardPartialAsync_RemovesOnlyWhatInterruptedUploadsToThatKeyLeft()
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, ".bifrost-staging"));
        foreach (var name in new[] { "x", "x.1.partial", "x.2.partial", "xy.1.partial" })
            await File.WriteAllTextAsync(Path.Combine(_tempDir, ".bifrost-staging", name), "");

        await _provider.DiscardPartialAsync(TransferConfig, ".bifrost-staging/x");

        Assert.Equal(new[] { "x", "xy.1.partial" }, Directory.GetFiles(Path.Combine(_tempDir, ".bifrost-staging")).Select(Path.GetFileName).Order());
    }

    private const string Upload = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task CopyAsync_ThatFails_LeavesNoFolderOfItsUpload()
    {
        await _provider.UploadAsync(TransferConfig, "in/x", new byte[] { 1, 2, 3 });

        // Ended before its first byte, with the folder and the file made.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.CopyAsync(
            TransferConfig, "in/x", new StoredObject(3, null), $"docs/file/{Upload}/{Upload}", "image/png", new CancellationToken(true)));

        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_tempDir, "docs", "file")));
    }

    [Fact]
    public async Task DeleteAsync_RemovesAnUploadsFolder_WithItsLastFile_AndNoOther()
    {
        var (first, second) = (Upload, Upload.Replace('0', 'f'));
        foreach (var key in new[] { $"docs/file/{Upload}/{first}", $"docs/file/{Upload}/{second}", $"other/{first}", "docs/plain/x" })
            await _provider.UploadAsync(TransferConfig, key, new byte[] { 1 });

        await _provider.DeleteAsync(TransferConfig, $"docs/file/{Upload}/{first}");
        Assert.True(await _provider.ExistsAsync(TransferConfig, $"docs/file/{Upload}/{second}"));
        await _provider.DeleteAsync(TransferConfig, $"docs/file/{Upload}/{second}");
        await _provider.DeleteAsync(TransferConfig, $"other/{first}");
        await _provider.DeleteAsync(TransferConfig, "docs/plain/x");

        Assert.False(Directory.Exists(Path.Combine(_tempDir, "docs", "file", Upload)));
        foreach (var kept in new[] { "docs/file", "other", "docs/plain" })
            Assert.True(Directory.Exists(Path.Combine(_tempDir, kept)), kept);
    }

    [Fact]
    public async Task CopyAsync_IntoAFolderAnotherWriteIsClearing_Succeeds()
    {
        await _provider.UploadAsync(TransferConfig, "in/x", new byte[] { 1, 2, 3 });

        // Each writer's delete takes the folder away whenever the other has no file in it yet.
        async Task WriteAndDelete()
        {
            for (var i = 0; i < 1000; i++)
            {
                var key = $"docs/file/{Upload}/{Guid.NewGuid():N}";
                await _provider.CopyAsync(TransferConfig, "in/x", new StoredObject(3, null), key, "image/png");
                Assert.Equal(3, (await _provider.StatAsync(TransferConfig, key))!.Size);
                await _provider.DeleteAsync(TransferConfig, key);
            }
        }

        await Task.WhenAll(Task.Run(WriteAndDelete), Task.Run(WriteAndDelete));
    }

    [Fact]
    public async Task CopyAsync_OfAMissingFile_FailsBeforeItMakesAFolder()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => _provider.CopyAsync(
            TransferConfig, "in/gone", new StoredObject(3, null), $"docs/file/{Upload}/{Upload}", "image/png"));

        Assert.False(Directory.Exists(Path.Combine(_tempDir, "docs")));
    }

    [Fact]
    public async Task CopyAsync_OfAFileThatIsNoLongerTheOneMeasured_LeavesNoCopy()
    {
        var config = TransferConfig;
        await _provider.UploadAsync(config, ".bifrost-staging/x", new byte[] { 1, 2, 3 });

        await Assert.ThrowsAsync<IOException>(
            () => _provider.CopyAsync(config, ".bifrost-staging/x", new StoredObject(2, null), "docs/x", "image/png"));

        Assert.Null(await _provider.StatAsync(config, "docs/x"));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("nested/../../outside")]
    public async Task DirectTransfers_KeepTheTraversalGuard(string key)
    {
        var config = TransferConfig;
        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(
            () => _provider.ReceiveAsync(config, key, new MemoryStream(new byte[1]), 1));
        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(
            () => _provider.CopyAsync(config, "x", new StoredObject(1, null), key, "image/png"));
        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(async () => await _provider.StatAsync(config, key));
        await Assert.ThrowsAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>(() => _provider.DiscardPartialAsync(config, key));
    }

    #endregion
}
