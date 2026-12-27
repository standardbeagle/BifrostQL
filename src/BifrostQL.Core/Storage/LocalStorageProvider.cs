using System.IO.Enumeration;
using BifrostQL.Core.Storage.DirectTransfer;

namespace BifrostQL.Core.Storage
{
    /// <summary>
    /// Local filesystem storage provider for file storage.
    /// Stores files in a directory structure on the local filesystem.
    /// </summary>
    public sealed class LocalStorageProvider : IHostedTransferProvider
    {
        public string ProviderType => "local";

        public async Task<string> UploadAsync(
            StorageBucketConfig bucketConfig,
            string fileKey,
            byte[] content,
            string? contentType = null,
            CancellationToken cancellationToken = default)
        {
            var fullPath = GetFullFilePath(bucketConfig, fileKey);
            var directory = Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllBytesAsync(fullPath, content, cancellationToken);
            return fullPath;
        }

        public async Task<byte[]> DownloadAsync(
            StorageBucketConfig bucketConfig,
            string fileKey,
            CancellationToken cancellationToken = default)
        {
            var fullPath = GetFullFilePath(bucketConfig, fileKey);

            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"File not found: {fileKey}", fullPath);
            }

            return await File.ReadAllBytesAsync(fullPath, cancellationToken);
        }

        public Task<Stream> OpenReadAsync(
            StorageBucketConfig bucketConfig,
            string fileKey,
            CancellationToken cancellationToken = default)
        {
            var fullPath = GetFullFilePath(bucketConfig, fileKey);

            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"File not found: {fileKey}", fullPath);
            }

            // A seekable, async read stream: a byte-range read seeks straight to the
            // offset rather than reading (and discarding) the skipped prefix, so a
            // partial read touches only the requested bytes and never buffers the
            // whole object in memory. FileShare.Read allows concurrent readers.
            Stream stream = new FileStream(
                fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, useAsync: true);
            return Task.FromResult(stream);
        }

        public Task DeleteAsync(
            StorageBucketConfig bucketConfig,
            string fileKey,
            CancellationToken cancellationToken = default)
        {
            // File.Delete is a metadata syscall with no async API; invoke directly.
            Remove(GetFullFilePath(bucketConfig, fileKey));
            return Task.CompletedTask;
        }

        // The file, and with an upload's last copy the folder made for that upload alone. The folder is
        // removed only while it is empty, which the file system checks: another write may be copying into it.
        private static void Remove(string fullPath)
        {
            if (File.Exists(fullPath))
                File.Delete(fullPath);
            var folder = Path.GetDirectoryName(fullPath)!;
            if (!UploadToken.IsObjectName(Path.GetFileName(fullPath)) || !UploadToken.IsObjectName(Path.GetFileName(folder)))
                return;
            try
            {
                Directory.Delete(folder, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use, or gone already. An empty folder left behind is only untidy.
            }
        }

        // A new file in a folder that may not be there, or not any more: Remove takes it away while it is empty.
        // Losing that race shows as any of three IOExceptions: the folder is missing, the file is missing (the
        // folder was back before .NET looked which of the two to name), or making the folder failed because it
        // was there and then was not. A file that has the name already is no lost race.
        private static FileStream CreateInFolder(string fullPath)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    return new FileStream(
                        fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024, useAsync: true);
                }
                catch (IOException) when (attempt < 100 && !File.Exists(fullPath))
                {
                }
            }
        }

        public Task<bool> ExistsAsync(
            StorageBucketConfig bucketConfig,
            string fileKey,
            CancellationToken cancellationToken = default)
        {
            var fullPath = GetFullFilePath(bucketConfig, fileKey);
            return Task.FromResult(File.Exists(fullPath));
        }

        public Task<string> GetPresignedUrlAsync(
            StorageBucketConfig bucketConfig,
            string fileKey,
            int expirationMinutes = 15,
            bool forUpload = false)
        {
            // Local storage has no real signed-URL scheme. Returning the
            // absolute server filesystem path here would leak the server's
            // directory layout to any GraphQL client. Return an opaque
            // reference relative to the configured bucket instead; a real
            // deployment should serve local files through a dedicated
            // download/upload route keyed by this reference rather than by
            // exposing the disk path.
            ArgumentException.ThrowIfNullOrWhiteSpace(bucketConfig.BucketName);
            ArgumentException.ThrowIfNullOrWhiteSpace(fileKey);

            // The key comes from row-persisted metadata, so it gets the same '..' guard as
            // every other key path: a reference that cancels the prefix would name another
            // tenant's file.
            RejectTraversal(fileKey);
            var relativeKey = bucketConfig.GetFullPath(fileKey);
            if (Path.IsPathRooted(relativeKey))
                throw FileStorageErrors.InvalidStorageKey("File key must be relative to the storage bucket.");

            return Task.FromResult($"local://{relativeKey.Replace(Path.DirectorySeparatorChar, '/')}");
        }

        public Task<IReadOnlyList<FileFolderEntry>> ListFolderAsync(
            StorageBucketConfig bucketConfig,
            string folderKey,
            bool recursive = false,
            CancellationToken cancellationToken = default)
        {
            var fullPath = GetFullFolderPath(bucketConfig, folderKey);
            if (!Directory.Exists(fullPath))
                return Task.FromResult<IReadOnlyList<FileFolderEntry>>(Array.Empty<FileFolderEntry>());

            var entries = new List<FileFolderEntry>();

            foreach (var directory in Enumerate(fullPath, folders: true, recursive))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = new DirectoryInfo(directory);
                var key = ToStorageKey(bucketConfig, directory);
                entries.Add(new FileFolderEntry
                {
                    Name = info.Name,
                    Key = key,
                    IsFolder = true,
                    LastModified = info.LastWriteTimeUtc,
                    // Never expose the absolute server filesystem path (leaks the
                    // server's directory layout to GraphQL clients). Return an
                    // opaque reference relative to the bucket instead, matching
                    // GetPresignedUrlAsync's local:// scheme.
                    Url = $"local://{key}",
                });
            }

            foreach (var file in Enumerate(fullPath, folders: false, recursive))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = new FileInfo(file);
                var key = ToStorageKey(bucketConfig, file);
                entries.Add(new FileFolderEntry
                {
                    Name = info.Name,
                    Key = key,
                    IsFolder = false,
                    Size = info.Length,
                    LastModified = info.LastWriteTimeUtc,
                    // See the folder branch above: relative reference only, no
                    // absolute server path.
                    Url = $"local://{key}",
                });
            }

            return Task.FromResult<IReadOnlyList<FileFolderEntry>>(
                entries.OrderBy(e => e.IsFolder ? 0 : 1).ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToArray());
        }

        // Leaves links out, to files and folders alike: BifrostQL makes none, and one an operator made may
        // lead out of the bucket, back into it or nowhere.
        private static IEnumerable<string> Enumerate(string directory, bool folders, bool recursive)
            => new FileSystemEnumerable<string>(
                directory, (ref FileSystemEntry entry) => entry.ToFullPath(),
                new EnumerationOptions { RecurseSubdirectories = recursive, AttributesToSkip = 0, IgnoreInaccessible = false })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.IsDirectory == folders && !IsLink(ref entry),
                ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsLink(ref entry),
            };

        // Windows marks more than links as reparse points, a deduplicated file for one.
        private static bool IsLink(ref FileSystemEntry entry)
            => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.ToFileSystemInfo().LinkTarget is not null;

        /// <summary>
        /// The object's length. It has no entity tag and needs none: <see cref="ReceiveAsync"/> never
        /// replaces a file, so what is measured is what a copy reads.
        /// </summary>
        public Task<StoredObject?> StatAsync(
            StorageBucketConfig bucketConfig, string fileKey, CancellationToken cancellationToken = default)
        {
            var file = new FileInfo(GetFullFilePath(bucketConfig, fileKey));
            return Task.FromResult(file.Exists ? new StoredObject(file.Length, ETag: null) : null);
        }

        /// <summary>Copies through a hash, so the copy's entity tag is the MD5 every other stored file records.</summary>
        public async Task<StoredObject> CopyAsync(
            StorageBucketConfig bucketConfig, string sourceKey, StoredObject source, string destinationKey,
            string contentType, CancellationToken cancellationToken = default)
        {
            var destinationPath = GetFullFilePath(bucketConfig, destinationKey);
            await using var from = await OpenReadAsync(bucketConfig, sourceKey, cancellationToken);
            if (from.Length != source.Size)
                throw new IOException("The file changed while it was being copied.");
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.MD5);
            try
            {
                long written = 0;
                await using (var to = CreateInFolder(destinationPath))
                {
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await from.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                        written += read;
                    }
                    // On the disk before the row that names it is committed.
                    await to.FlushAsync(cancellationToken);
                    to.Flush(flushToDisk: true);
                }
                if (written != source.Size)
                    throw new IOException("The file changed while it was being copied.");
                return new StoredObject(written, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
            }
            catch
            {
                Remove(destinationPath);
                throw;
            }
        }

        public async Task<ReceiveOutcome> ReceiveAsync(
            StorageBucketConfig bucketConfig, string fileKey, Stream content, long size, CancellationToken cancellationToken = default)
        {
            var fullPath = GetFullFilePath(bucketConfig, fileKey);
            if (File.Exists(fullPath))
                return ReceiveOutcome.AlreadyStored;
            // A name of its own, so two uploads to one key never write one file; whichever finishes
            // first takes the key's.
            var partialPath = $"{fullPath}.{Guid.NewGuid():N}{PartialSuffix}";
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var moved = false;
            try
            {
                await using (var partial = new FileStream(
                    partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024, useAsync: true))
                {
                    if (!await CopyExactlyAsync(content, partial, size, cancellationToken))
                        return ReceiveOutcome.WrongSize;
                }
                if (!TryTakeName(fullPath))
                    return ReceiveOutcome.AlreadyStored;
                try
                {
                    File.Move(partialPath, fullPath, overwrite: true);
                }
                catch
                {
                    File.Delete(fullPath);
                    throw;
                }
                moved = true;
                return ReceiveOutcome.Stored;
            }
            finally
            {
                if (!moved)
                    File.Delete(partialPath);
            }
        }

        /// <summary>
        /// Puts an empty file under the name, or answers false when one is there. The file system lets
        /// one caller of any host do that. <c>File.Move</c> without <c>overwrite</c> does not: on Unix it
        /// looks for the target and then renames over whatever arrived since. Until the rename a reader
        /// finds an empty file, which is no upload's declared size; a crash there leaves it to the sweep.
        /// </summary>
        private static bool TryTakeName(string fullPath)
        {
            try
            {
                new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
                return true;
            }
            catch (IOException) when (File.Exists(fullPath))
            {
                return false;
            }
        }

        public Task DiscardPartialAsync(
            StorageBucketConfig bucketConfig, string fileKey, CancellationToken cancellationToken = default)
        {
            var fullPath = GetFullFilePath(bucketConfig, fileKey);
            var directory = Path.GetDirectoryName(fullPath)!;
            if (Directory.Exists(directory))
            {
                foreach (var partial in Directory.EnumerateFiles(directory, $"{Path.GetFileName(fullPath)}.*{PartialSuffix}"))
                    File.Delete(partial);
            }
            return Task.CompletedTask;
        }

        private const string PartialSuffix = ".partial";

        // True when the content is exactly 'size' bytes. Counts what arrives, never what a header
        // declared, and stops at the first byte too many without writing it.
        private static async Task<bool> CopyExactlyAsync(Stream content, Stream destination, long size, CancellationToken cancellationToken)
        {
            var buffer = new byte[64 * 1024];
            var remaining = size;
            while (true)
            {
                var read = await content.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    return remaining == 0;
                if (read > remaining)
                    return false;
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                remaining -= read;
            }
        }

        private static string GetFullFolderPath(StorageBucketConfig bucketConfig, string folderKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(bucketConfig.BucketName);

            var basePath = Path.GetFullPath(bucketConfig.BucketName);
            if (!string.IsNullOrWhiteSpace(folderKey))
                RejectTraversal(folderKey);

            var prefixedKey = string.IsNullOrWhiteSpace(folderKey)
                ? bucketConfig.PathPrefix ?? ""
                : bucketConfig.GetFullPath(folderKey);

            if (Path.IsPathRooted(prefixedKey))
                throw FileStorageErrors.InvalidStorageKey("Folder key must be relative to the storage bucket.");

            var fullPath = Path.GetFullPath(Path.Combine(basePath, prefixedKey));
            // Guard against escaping the configured prefix, not just the bucket
            // root: when prefixes separate tenants inside one bucket, a '..' that
            // cancels the prefix would still land under basePath and read another
            // tenant's files.
            EnsureUnderBase(PrefixRoot(bucketConfig, basePath), fullPath);
            return fullPath;
        }

        private static string GetFullFilePath(StorageBucketConfig bucketConfig, string fileKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(bucketConfig.BucketName);
            ArgumentException.ThrowIfNullOrWhiteSpace(fileKey);

            var basePath = Path.GetFullPath(bucketConfig.BucketName);
            RejectTraversal(fileKey);
            var prefixedKey = bucketConfig.GetFullPath(fileKey);

            if (Path.IsPathRooted(prefixedKey))
                throw FileStorageErrors.InvalidStorageKey("File key must be relative to the storage bucket.");

            var fullPath = Path.GetFullPath(Path.Combine(basePath, prefixedKey));
            EnsureUnderBase(PrefixRoot(bucketConfig, basePath), fullPath);
            return fullPath;
        }

        // Rejects any key containing a ".." path segment. A row-persisted FileKey or
        // a folder-template value with ".." can otherwise cancel the configured
        // PathPrefix and escape into a sibling tenant's prefix within the bucket.
        private static void RejectTraversal(string key)
        {
            // Split only on real platform separators so a literal backslash inside a
            // filename on POSIX is not misread as a traversal (matches the OS's own
            // path semantics that EnsureUnderBase enforces on the resolved path).
            foreach (var segment in key.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment == "..")
                    throw FileStorageErrors.InvalidStorageKey(
                        "Storage key must not contain '..' path segments.");
            }
        }

        // The effective root a key must resolve under: the bucket base joined with
        // the configured PathPrefix (or the bucket base when no prefix is set).
        private static string PrefixRoot(StorageBucketConfig bucketConfig, string basePath)
        {
            var prefix = bucketConfig.PathPrefix?.Trim();
            if (string.IsNullOrWhiteSpace(prefix))
                return basePath;
            return Path.GetFullPath(Path.Combine(basePath, prefix));
        }

        private static void EnsureUnderBase(string basePath, string fullPath)
        {
            var normalizedBase = Path.EndsInDirectorySeparator(basePath)
                ? basePath
                : basePath + Path.DirectorySeparatorChar;

            if (!string.Equals(fullPath, basePath, PathComparison)
                && !fullPath.StartsWith(normalizedBase, PathComparison))
                throw FileStorageErrors.InvalidStorageKey("Storage key resolves outside the storage bucket.");
        }

        // Two folders whose names differ only in case are two folders on Linux.
        private static StringComparison PathComparison { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private static string ToStorageKey(StorageBucketConfig bucketConfig, string fullPath)
        {
            var basePath = Path.GetFullPath(bucketConfig.BucketName);
            var relative = Path.GetRelativePath(basePath, fullPath).Replace(Path.DirectorySeparatorChar, '/');
            var prefix = bucketConfig.PathPrefix?.Trim('/').Replace('\\', '/');
            return !string.IsNullOrWhiteSpace(prefix) && relative.StartsWith(prefix + "/", PathComparison)
                ? relative[(prefix.Length + 1)..]
                : relative;
        }
    }
}
