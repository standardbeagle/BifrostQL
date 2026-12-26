using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Core.Storage.DirectTransfer
{
    /// <summary>
    /// Removes what direct uploads leave behind, every ten minutes: files no write used, and what a
    /// host that died between the store and the database left of a write (see
    /// <see cref="DirectUploads"/>).
    ///
    /// <para><b>Safe on several hosts and against a running write.</b> An unused record is first
    /// claimed with the same conditional update a write uses its token with, so of any number of
    /// sweeps and writes one wins: a write that comes later is refused, and a write that came first
    /// (or is still in its transaction, which the update waits for) keeps its file. Only then are
    /// files deleted, and never the one a used record names. A sweep that dies in between leaves a
    /// claimed record, which the next one finishes, and two that finish it together delete the same
    /// things.</para>
    ///
    /// <para>A record is left alone until an hour after it expired: a request to a signed address
    /// that began in time may still be running, and nothing it stores later would be found.</para>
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

        /// <summary>Sweeps every endpoint now and every <see cref="Interval"/> until cancelled; one that fails is tried again at the next.</summary>
        public async Task RunAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                foreach (var path in _endpoints.Paths)
                {
                    try
                    {
                        var inputs = await _endpoints.GetValueAsync(path);
                        await SweepAsync(
                            IntentEndpointResolver.GetRequired<IDbModel>(inputs, "model", path),
                            IntentEndpointResolver.GetRequired<IDbConnFactory>(inputs, "connFactory", path), cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (ConnectionNotConfiguredException)
                    {
                        _logger?.LogDebug("Upload sweep idle: no database connection configured yet.");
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
            if (!DirectUploads.TryLocate(record.FileKey, out var stagingKey, out var folder)
                || DirectUploads.FindColumn(model, record.Table, record.Column) is not var (table, column)
                || _storage.GetBucketConfig(table, column, model) is not { } bucket
                || _storage.ProviderFor(bucket) is not IDirectTransferProvider provider)
            {
                _logger?.LogWarning(
                    "The upload sweep leaves the record of {FileKey} for {Table}.{Column}: the model has no such file column any more, or the key is not an upload's.",
                    record.FileKey, record.Table, record.Column);
                return false;
            }

            // From here on the record is used: by a write that committed, or by a sweep.
            if (!record.Used && !await store.RetireAsync(record.TokenHash, _time.GetUtcNow(), cancellationToken))
                return false;

            if (provider is IHostedTransferProvider hosted)
                await hosted.DiscardPartialAsync(bucket, stagingKey, cancellationToken);
            await provider.DeleteAsync(bucket, stagingKey, cancellationToken);
            foreach (var copy in await provider.ListFolderAsync(bucket, folder, recursive: true, cancellationToken))
            {
                if (!copy.IsFolder && !string.Equals(copy.Key, record.FileKey, StringComparison.Ordinal))
                    await provider.DeleteAsync(bucket, copy.Key, cancellationToken);
            }
            await store.DeleteUsedAsync(record.TokenHash, cancellationToken);
            return true;
        }
    }
}
