using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// Which dead-lettered outbox rows <see cref="OutboxRequeue"/> puts back in the queue. Every
    /// criterion given must match; an empty filter matches every dead row.
    /// </summary>
    public sealed class OutboxRequeueFilter
    {
        /// <summary>Only these outbox row ids.</summary>
        public IReadOnlyCollection<long>? Ids { get; init; }

        /// <summary>Only rows whose <c>aggregate</c> starts with this text (ordinal), such as <c>email.</c>.</summary>
        public string? AggregatePrefix { get; init; }

        /// <summary>Only rows created at or after this time (UTC).</summary>
        public DateTime? CreatedSince { get; init; }
    }

    /// <summary>
    /// The supported way to replay dead-lettered outbox rows: it clears <c>dead</c>, resets
    /// <c>attempts</c> to 0 and gives back any claim, for dead rows that were never delivered, so
    /// the dispatcher sends them again on its next pass. The host registers one as a singleton
    /// (<c>AddBifrostQL</c> does); call it from an admin endpoint, a command or a job once the
    /// cause (a bad token, an outage, a missing template) is fixed.
    ///
    /// <para>A re-queued row keeps its <c>created_at</c>, so it is older than
    /// <c>Cdc:Delivery:RetryFor</c> may allow; it still gets
    /// <see cref="OutboxDeliverySettings.MinAttemptsBeforeAgeLimit"/> tries before its age can
    /// dead-letter it again.</para>
    /// </summary>
    public sealed class OutboxRequeue
    {
        private readonly PathCache<Inputs> _pathCache;
        private readonly OutboxDispatcher? _dispatcher;

        /// <summary>Re-queues dead rows in the outbox of <paramref name="pathCache"/>'s first endpoint by path.</summary>
        /// <param name="pathCache">The endpoint cache; the outbox of the first endpoint by path (ordinal order) is the one the dispatcher drains.</param>
        /// <param name="dispatcher">When given, woken after a re-queue so the rows go at once.</param>
        public OutboxRequeue(PathCache<Inputs> pathCache, OutboxDispatcher? dispatcher = null)
        {
            _pathCache = pathCache ?? throw new ArgumentNullException(nameof(pathCache));
            _dispatcher = dispatcher;
        }

        /// <summary>
        /// Re-queues the dead-lettered rows <paramref name="filter"/> matches (all of them when
        /// null) in the outbox of the first endpoint by path (ordinal order) and returns how many. Throws
        /// <see cref="InvalidOperationException"/> when the model configures no outbox.
        /// </summary>
        public async Task<int> RequeueAsync(OutboxRequeueFilter? filter = null, CancellationToken cancellationToken = default)
        {
            var inputs = await _pathCache.GetFirstValueAsync()
                ?? throw new InvalidOperationException("No BifrostQL endpoint is registered.");
            var model = inputs.TryGetValue("model", out var m) ? m as IDbModel : null;
            var factory = inputs.TryGetValue("connFactory", out var f) ? f as IDbConnFactory : null;
            if (model is null || factory is null)
                throw new InvalidOperationException("The endpoint has no model or connection.");
            var count = await RequeueAsync(model, factory, filter, cancellationToken);
            if (count > 0)
                _dispatcher?.Wake();
            return count;
        }

        /// <summary>Re-queues matching dead rows in <paramref name="model"/>'s outbox; returns how many.</summary>
        public static async Task<int> RequeueAsync(
            IDbModel model, IDbConnFactory connFactory, OutboxRequeueFilter? filter, CancellationToken cancellationToken)
        {
            if (model is null) throw new ArgumentNullException(nameof(model));
            if (connFactory is null) throw new ArgumentNullException(nameof(connFactory));
            var outboxName = model.GetMetadataValue(MetadataKeys.Cdc.OutboxTable);
            if (string.IsNullOrWhiteSpace(outboxName))
                throw new InvalidOperationException($"The model configures no '{MetadataKeys.Cdc.OutboxTable}'.");
            var outbox = ModelTableReference.Find(model, outboxName)
                ?? throw new InvalidOperationException($"The CDC outbox table '{outboxName}' is not in the model.");

            var dialect = connFactory.Dialect;
            string Col(string name) => dialect.EscapeIdentifier(name);
            var values = new Dictionary<string, object?> { ["dead"] = true, ["alive"] = false };
            var set = $"{Col(MetadataKeys.Cdc.ColDead)} = @alive, {Col(MetadataKeys.Cdc.ColAttempts)} = 0";
            if (OutboxLeaseColumns.Present(outbox))
                set += $", {Col(OutboxLeaseColumns.ClaimedBy)} = NULL, {Col(OutboxLeaseColumns.ClaimedUntil)} = NULL";
            var where = new List<string>
            {
                $"{Col(MetadataKeys.Cdc.ColDead)} = @dead",
                $"{Col(MetadataKeys.Cdc.ColDispatchedAt)} IS NULL",
            };

            if (filter?.Ids is { } ids)
            {
                var list = ids.Distinct().ToList();
                if (list.Count == 0)
                    return 0;
                var names = new List<string>(list.Count);
                for (var i = 0; i < list.Count; i++)
                {
                    values[$"id{i}"] = list[i];
                    names.Add($"@id{i}");
                }
                where.Add($"{Col(MetadataKeys.Cdc.ColId)} IN ({string.Join(", ", names)})");
            }
            if (!string.IsNullOrEmpty(filter?.AggregatePrefix))
            {
                // '!' escapes LIKE's wildcards the same way on every supported database.
                var escaped = filter.AggregatePrefix.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_").Replace("[", "![");
                values["prefix"] = escaped + "%";
                where.Add($"{Col(MetadataKeys.Cdc.ColAggregate)} LIKE @prefix ESCAPE '!'");
            }
            if (filter?.CreatedSince is { } since)
            {
                values["since"] = DateTime.SpecifyKind(since, DateTimeKind.Utc);
                where.Add($"{Col(MetadataKeys.Cdc.ColCreatedAt)} >= @since");
            }

            var sql = $"UPDATE {dialect.TableReference(outbox.TableSchema, outbox.DbName)} SET {set} WHERE {string.Join(" AND ", where)};";
            await using var conn = await WriteConnection.OpenAsync(connFactory, cancellationToken);
            return await MutationCommandExecutor.ExecuteCountedWrite(conn, null, dialect, sql, values, cancellationToken: cancellationToken);
        }
    }
}
