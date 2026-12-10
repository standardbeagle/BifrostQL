using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Server.Prometheus
{
    /// <summary>
    /// Collects one Prometheus business metric by planning its grouped-aggregate intent
    /// (<see cref="PrometheusMetricPlanner"/>) and executing it through the unskippable
    /// <see cref="IQueryIntentExecutor"/> pipeline — so the tenant/soft-delete/policy
    /// transformers scope the aggregate exactly as they scope every row read; the collector
    /// itself builds NO predicate. It maps the flat grouped result set into deterministically
    /// sorted <see cref="PrometheusMetricSample"/>s, enforces the per-metric cardinality
    /// bound, and applies a query timeout on top of caller cancellation.
    ///
    /// <para>NOT built here (later slices): the HTTP exposition endpoint (slice 4), the scrape
    /// auth gate / security-mode enforcement (slice 3), and any cache/self-metrics.</para>
    /// </summary>
    public sealed class PrometheusSeriesCollector
    {
        private readonly IQueryIntentExecutor _reads;
        private readonly PrometheusCollectionOptions _options;

        public PrometheusSeriesCollector(IQueryIntentExecutor reads, PrometheusCollectionOptions? options = null)
        {
            _reads = reads ?? throw new ArgumentNullException(nameof(reads));
            _options = options ?? new PrometheusCollectionOptions();
        }

        public async Task<PrometheusMetricSeries> CollectAsync(
            PrometheusMetricConfig config,
            IDbTable table,
            string? endpoint,
            IDictionary<string, object?> userContext,
            CancellationToken cancellationToken = default,
            int? maxCardinalityOverride = null)
        {
            // The scrape identity's own model (its profile's, when the service identity carries
            // one): the metric's table is re-resolved there, so the read runs under that profile's
            // metadata, and a table the profile hides is refused like a missing one.
            var model = await _reads.GetModelAsync(endpoint, userContext);
            if (!model.TryGetTableFromDbName(table.TableSchema, table.DbName, out var live))
                throw BifrostErrorSink.LookupMiss(
                    "The metric's table is not part of the scrape identity's model.",
                    $"Prometheus metric '{config.MetricName}' table miss on endpoint '{endpoint}'.",
                    nameof(PrometheusSeriesCollector));
            table = live;
            var plan = PrometheusMetricPlanner.Plan(config, table, endpoint, userContext);

            // Cardinality bound (maximum returned groups). The effective bound is the
            // caller-supplied override (the exposition service passes the metric's per-metric
            // cap OR the global backstop) falling back to the metric's own declared cap; no
            // bound at all asks for every group up to the max-query-rows ceiling. The group
            // window comes from RowProbeWindow, the same clamp SQL generation applies: a
            // grouped aggregate with no Limit takes the 100-row default window, so the count
            // check below never saw more than 100 groups and a 400-group metric emitted 100
            // series as if complete.
            var bound = maxCardinalityOverride ?? config.MaxCardinality;
            var window = RowProbeWindow.For(model, bound ?? -1);
            plan.Intent.Query.Limit = window.Fetch;

            var result = await ExecuteWithDeadlineAsync(plan, cancellationToken);

            // Reject deterministically before materializing any series so a misconfigured
            // high-cardinality label can never emit a partial or unbounded series set. A
            // sentinel row past the page means more groups exist than the metric may emit —
            // whether its own bound or the ceiling set the page — so the metric is capped,
            // never cut short.
            if (window.HasMore(result.Rows.Count))
                throw new PrometheusCardinalityExceededException(config.MetricName, window.Page, result.Rows.Count);

            var samples = new List<PrometheusMetricSample>(result.Rows.Count);
            foreach (var row in result.Rows)
            {
                // Labels ordered by NAME → a stable dimension order shared by every sample.
                var labels = plan.Labels
                    .Select(b => new KeyValuePair<string, string>(b.LabelName, FormatLabelValue(Read(row, b.ResultKey))))
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .ToList();

                double? count = plan.IncludesCount ? ToDouble(Read(row, plan.CountResultKey)) : null;
                double? sum = plan.SumResultKey != null ? ToDouble(Read(row, plan.SumResultKey)) : null;

                samples.Add(new PrometheusMetricSample(labels, count, sum));
            }

            // Samples ordered by label-VALUE tuple → byte-stable scrape output across dialects.
            samples.Sort(CompareByLabelValues);

            return new PrometheusMetricSeries(config.ExportedName!, config.Help, samples);
        }

        private async Task<QueryIntentResult> ExecuteWithDeadlineAsync(
            PrometheusMetricPlan plan, CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_options.QueryTimeout > TimeSpan.Zero)
                timeoutCts.CancelAfter(_options.QueryTimeout);
            else if (_options.QueryTimeout == TimeSpan.Zero)
                timeoutCts.Cancel();

            try
            {
                return await _reads.ExecuteAsync(plan.Intent, timeoutCts.Token);
            }
            catch (OperationCanceledException ex)
                when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // Our deadline fired, not the caller's token → a timeout, distinctly typed.
                throw new PrometheusCollectionTimeoutException(plan.Config.MetricName, _options.QueryTimeout, ex);
            }
            // A caller-initiated cancellation propagates as the original OperationCanceledException.
        }

        private static object? Read(IReadOnlyDictionary<string, object?> row, string key) =>
            row.TryGetValue(key, out var value) ? value : null;

        private static string FormatLabelValue(object? value) =>
            value is null or DBNull ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

        // A declared-but-NULL aggregate (e.g. SUM over all-NULL rows) materializes as 0, never null.
        private static double ToDouble(object? value) =>
            value is null or DBNull ? 0d : Convert.ToDouble(value, CultureInfo.InvariantCulture);

        private static int CompareByLabelValues(PrometheusMetricSample a, PrometheusMetricSample b)
        {
            // Both samples of one series share identical label names in identical (name-sorted)
            // order, so a pairwise value compare is a well-defined total order.
            var count = Math.Min(a.Labels.Count, b.Labels.Count);
            for (var i = 0; i < count; i++)
            {
                var cmp = string.CompareOrdinal(a.Labels[i].Value, b.Labels[i].Value);
                if (cmp != 0) return cmp;
            }
            return a.Labels.Count.CompareTo(b.Labels.Count);
        }
    }
}
