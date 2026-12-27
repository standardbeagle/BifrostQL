using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Storage.Transfers
{
    /// <summary>
    /// Removes what uploads by token leave behind, every ten minutes: files no write used, and what a
    /// host that died between the store and the database left of a write (see
    /// <see cref="TokenUploads"/>).
    ///
    /// <para><b>Safe on several hosts and against a running write.</b> An unused record is first
    /// claimed with the same conditional update a write uses its token with, so of any number of
    /// sweeps and writes one wins: a write that comes later is refused, and a write that came first
    /// (or is still in its transaction, which the update waits for) keeps its file. Only then are
    /// files deleted, and never the one a used record names. A sweep that dies in between leaves a
    /// claimed record, which the next one finishes, and two that finish it together delete the same
    /// things.</para>
    ///
    /// <para>A record is left alone until an hour after it expired: a request to a signed address, or a
    /// write, that began in time may still be running, and hosts' clocks differ. An object a store
    /// finishes later than that is not found again: the guide asks for a lifecycle rule on the
    /// staging folder of a bucket.</para>
    /// </summary>
    internal sealed class UploadSweep
    {
        public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
        public static readonly TimeSpan Grace = TimeSpan.FromHours(1);
        private const int BatchSize = 100;

        private readonly PathCache<Inputs> _endpoints;
        private readonly FileStorageService _storage;
        private readonly TimeProvider _time;
        private readonly ILogger? _logger;

        public UploadSweep(PathCache<Inputs> endpoints, FileStorageService storage, TimeProvider? time = null, ILogger? logger = null)
        {
            _endpoints = endpoints;
            _storage = storage;
            _time = time ?? TimeProvider.System;
            _logger = logger;
        }

        /// <summary>
        /// Sweeps now and every <see cref="Interval"/> until cancelled. Only endpoints this host has
        /// already loaded: one nobody used here has no upload of this host's, and loading a schema for
        /// it would cost a host without the feature a database read it never asked for.
        /// </summary>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                foreach (var path in _endpoints.Paths)
                {
                    if (!_endpoints.TryGetLoaded(path, out var inputs))
                        continue;
                    try
                    {
                        await SweepAsync(
                            IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", path),
                            IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", path), cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "The upload sweep of endpoint {Endpoint} failed; it runs again in {Interval}.", path, Interval);
                    }
                }
                await Task.Delay(Interval, _time, cancellationToken);
            }
        }

        /// <summary>One pass over one database. Returns how many records it finished.</summary>
        public async Task<int> SweepAsync(IDbModel model, IDbConnFactory connFactory, CancellationToken cancellationToken)
        {
            if (UploadStore.Of(model, connFactory) is not { } store)
                return 0;
            var cutoff = _time.GetUtcNow() - Grace;
            var finished = 0;
            string? after = null;
            while (true)
            {
                var batch = await store.ListExpiredAsync(cutoff, after, BatchSize, cancellationToken);
                foreach (var record in batch)
                {
                    try
                    {
                        if (await FinishAsync(model, store, record, cancellationToken))
                            finished++;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        // The next record may be fine; this one is found again next time.
                        _logger?.LogWarning(ex, "The upload sweep could not remove the leftovers of {FileKey}; it tries again.", record.FileKey);
                    }
                }
                if (batch.Count < BatchSize)
                    break;
                after = batch[^1].TokenHash;
            }
            if (finished > 0)
                _logger?.LogInformation("The upload sweep finished {Count} expired uploads.", finished);
            return finished;
        }

        private async Task<bool> FinishAsync(IDbModel model, UploadStore store, UploadRecord record, CancellationToken cancellationToken)
        {
            if (TokenUploads.FindColumn(model, record.Table, record.Column) is not var (table, column)
                || TokenUploads.Locate(table, column, record.FileKey) is not { } upload
                || _storage.GetBucketConfig(table, column, model) is not { } bucket
                || _storage.ProviderFor(bucket) is not IFileTransferProvider provider)
            {
                _logger?.LogWarning(
                    "The upload sweep leaves the record of {FileKey} for {Table}.{Column}: the model has no such file column any more, or the key is not an upload's.",
                    record.FileKey, record.Table, record.Column);
                return false;
            }

            // From here on the record is used: by a write that committed, or by a sweep.
            if (!record.Used && !await store.RetireAsync(record.TokenHash, record.FileKey, _time.GetUtcNow(), cancellationToken))
                return false;

            // By what the provider can do, not by the column's setting: that may have changed since.
            if (provider is IHostedTransferProvider hosted)
                await hosted.DiscardPartialAsync(bucket, upload.StagingKey, cancellationToken);
            await provider.DeleteAsync(bucket, upload.StagingKey, cancellationToken);
            foreach (var copy in await provider.ListFolderAsync(bucket, upload.Folder, recursive: true, cancellationToken))
            {
                if (!copy.IsFolder && !string.Equals(copy.Key, record.FileKey, StringComparison.Ordinal))
                    await provider.DeleteAsync(bucket, copy.Key, cancellationToken);
            }
            await store.DeleteUsedAsync(record.TokenHash, cancellationToken);
            return true;
        }
    }
}
