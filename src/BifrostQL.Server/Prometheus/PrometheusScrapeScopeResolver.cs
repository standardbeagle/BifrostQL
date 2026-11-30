using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;

namespace BifrostQL.Server.Prometheus
{
    /// <summary>
    /// Decides the scrape scope for each Prometheus metric per the slice-1
    /// <c>metric-security-mode</c> contract, so cross-tenant exposure is an explicit deployment
    /// decision rather than an ambient identity bypass. Given a metric's config and its table, it
    /// returns the <see cref="PrometheusMetricScope"/> the collector should run under, or an
    /// exclusion (fail-closed):
    /// <list type="bullet">
    /// <item>A table with NO identity-derived row scoping (neither <c>tenant-filter</c> nor an
    /// authorization policy) has no partition dimension to scope — it runs under an empty context,
    /// the same as the slice-2 collector already does.</item>
    /// <item><c>aggregate</c> mode — the aggregate runs under the fixed
    /// <see cref="PrometheusScrapeSecurityOptions.ServiceIdentity"/>, projected through
    /// <see cref="IBifrostAuthContextFactory"/>. That identity is the scoping authority: whatever it
    /// can see (its tenant, its policy grants) is what the metric exposes.</item>
    /// <item><c>per-tenant</c> mode — same fixed service identity, but the table is REJECTED unless
    /// its tenant column is a DECLARED metric label. The tenant column being a label is what makes
    /// every emitted series carry its tenant dimension (partitioned), so a scraper can never read
    /// one tenant's aggregate as an un-partitioned global total. A tenant column that is not a
    /// declared label is excluded, never silently aggregated cross-tenant.</item>
    /// </list>
    ///
    /// <para>Fail-closed in every direction: a row-scoped metric with no configured service
    /// identity, no declared mode, or (per-tenant) a non-partitionable table is EXCLUDED — the
    /// aggregate never runs under an empty/anonymous context that would leak global data.</para>
    ///
    /// <para>"Row-scoped" means ANY identity-derived scoping mechanism, not just
    /// <c>tenant-filter</c>: a table scoped by <c>policy-row-scope</c> has the identical ambient
    /// cross-partition exposure, so it demands the identical explicit decision (invariant 11).
    /// See <see cref="HasIdentityRowScoping"/>.</para>
    /// </summary>
    public sealed class PrometheusScrapeScopeResolver
    {
        private readonly PrometheusScrapeSecurityOptions _options;
        private readonly IBifrostAuthContextFactory _authFactory;
        private readonly ILogger _logger;
        private readonly IServiceProvider? _services;

        /// <param name="options">The scrape security options holding the service identity.</param>
        /// <param name="authFactory">The identity projection; the shared default when null.</param>
        /// <param name="logger">Logs refused projections.</param>
        /// <param name="services">The host's services. Each projection of the service identity runs
        /// in its own scope of this provider, so a registered <see cref="IGrantResolver"/> grants the
        /// scrape identity exactly what it grants that identity on every other front door.</param>
        public PrometheusScrapeScopeResolver(
            PrometheusScrapeSecurityOptions options,
            IBifrostAuthContextFactory? authFactory = null,
            ILogger<PrometheusScrapeScopeResolver>? logger = null,
            IServiceProvider? services = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _authFactory = authFactory ?? BifrostAuthContextFactory.Instance;
            _logger = logger ?? (ILogger)NullLogger.Instance;
            _services = services;
        }

        /// <summary>
        /// Resolves the scope for a single metric. Assumes the scrape credential has already been
        /// accepted by <see cref="PrometheusScrapeGate"/>; this decides ONLY how the metric's
        /// aggregate is scoped. Asynchronous because a row-scoped metric awaits the auth factory's
        /// projection of the service identity.
        /// </summary>
        public async ValueTask<PrometheusMetricScope> ResolveScopeAsync(
            PrometheusMetricConfig config, IDbTable table, CancellationToken cancellationToken = default)
        {
            if (config is null) throw new ArgumentNullException(nameof(config));
            if (table is null) throw new ArgumentNullException(nameof(table));

            if (!config.DeclaresMetric)
                return PrometheusMetricScope.Excluded("table declares no Prometheus metric");

            var tenantColumn = TenantColumn(table);
            if (tenantColumn is null && !HasIdentityRowScoping(table))
                // Not row-scoped by anything identity-derived: no partition dimension to scope.
                // Run ungated (empty context), exactly as the slice-2 collector does.
                return PrometheusMetricScope.Included(new Dictionary<string, object?>());

            // Row-scoped from here on: an explicit mode AND a fixed service identity are required.
            var mode = config.SecurityMode;
            if (string.IsNullOrEmpty(mode))
                // ModelConfigValidator already rejects both row-scoped spellings (tenant-filter and
                // policy row-scope) with no mode at model load; keep the runtime fail-closed too, so
                // a model that skipped validation can never run a row-scoped metric without a mode.
                return PrometheusMetricScope.Excluded(
                    "row-scoped metric declares no metric-security-mode");

            var serviceContext = await ProjectServiceIdentityAsync(cancellationToken);
            if (serviceContext is null || serviceContext.Count == 0)
                // No fixed service identity → no scoping authority. Fail closed to NO metric rather
                // than running the aggregate under an anonymous/global context.
                return PrometheusMetricScope.Excluded(
                    "row-scoped metric has no configured service identity");

            if (string.Equals(mode, MetadataKeys.Metrics.SecurityModeAggregate, StringComparison.OrdinalIgnoreCase))
                return PrometheusMetricScope.Included(serviceContext);

            if (string.Equals(mode, MetadataKeys.Metrics.SecurityModePerTenant, StringComparison.OrdinalIgnoreCase))
            {
                if (tenantColumn is null)
                    // per-tenant partitions series BY the declared tenant column. A table row-scoped
                    // only by policy has none, so there is nothing to partition by — exclude rather
                    // than emit one blended series across the policy's partitions.
                    return PrometheusMetricScope.Excluded(
                        "per-tenant mode requires the table to declare a tenant-filter column to " +
                        "partition by");
                if (!TenantColumnIsDeclaredLabel(config, table, tenantColumn))
                    return PrometheusMetricScope.Excluded(
                        "per-tenant mode requires the tenant column to be a declared metric label so " +
                        "every series is partitioned by tenant");
                return PrometheusMetricScope.Included(serviceContext);
            }

            // An unrecognized mode reads as "no explicit mode" — exclude rather than expose.
            return PrometheusMetricScope.Excluded($"unrecognized metric-security-mode '{mode}'");
        }

        /// <summary>
        /// Whether the table carries an authorization policy — the OTHER identity-derived
        /// row-scoping mechanism besides <c>tenant-filter</c>.
        ///
        /// <para>Every decision <see cref="PolicyEvaluator"/> makes is derived from the caller's
        /// identity: the table-level action grant, the column read-deny, and the row-scope
        /// expression. Under the empty/anonymous context an ungated scrape would use, a
        /// role-qualified row scope narrows NOTHING (see
        /// <c>PolicyFilterTransformer.RowScopeApplies</c> — a caller holding none of the named
        /// roles is left unscoped), so the aggregate silently spans every partition. That is the
        /// same ambient cross-partition default invariant 11 forbids for tenant-filtered tables,
        /// so the presence of a policy demands the same explicit deployment decision.</para>
        ///
        /// <para>Fail closed: a policy that cannot be parsed counts as scoping, so an
        /// unevaluable policy can never downgrade the table to "needs no decision".</para>
        ///
        /// <para>Soft-delete is deliberately NOT in this test: its filter is driven by an opt-in
        /// context flag rather than by identity, so it applies identically under any context and
        /// creates no cross-partition exposure.</para>
        ///
        /// <para>Nor is a purely COLUMN-level policy such as <c>policy-read-deny</c>. It hides a
        /// field but never partitions rows, so the aggregate carries no cross-tenant exposure and
        /// needs no mode. Treating it as scoping would drop the series before collection — hiding
        /// the read denial the health metrics exist to report — so this tests the row-scope
        /// expression, not <c>HasPolicy</c>, and matches ModelConfigValidator.HasPolicyRowScoping.</para>
        /// </summary>
        private static bool HasIdentityRowScoping(IDbTable table)
        {
            try
            {
                return PolicyConfigCollector.FromTable(table).RowScopeExpression is not null;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>The table's tenant-filter column (canonicalized to model casing), or null.</summary>
        private static string? TenantColumn(IDbTable table)
        {
            if (!table.Metadata.TryGetValue(MetadataKeys.Security.TenantFilter, out var raw) || raw is not string value)
                return null;
            var name = value.Trim();
            if (name.Length == 0)
                return null;
            return table.ColumnLookup.TryGetValue(name, out var column) ? column.ColumnName : name;
        }

        /// <summary>
        /// Whether the tenant column is one of the metric's declared labels. Label names are
        /// canonicalized to the column's DB casing (slice-1), so compare case-insensitively.
        /// </summary>
        private static bool TenantColumnIsDeclaredLabel(PrometheusMetricConfig config, IDbTable table, string tenantColumn) =>
            config.Labels.Any(label => string.Equals(label, tenantColumn, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Projects the configured fixed service principal through the shared auth seam. Returns
        /// null when no service identity is configured, or when the host factory's projection
        /// throws, is null, or holds keys that differ only in case; an authenticated principal
        /// otherwise yields its full claim projection (tenant/roles/policy keys), with the host's
        /// <see cref="IGrantResolver"/> grants unioned in as on every other front door.
        /// </summary>
        private async ValueTask<IDictionary<string, object?>?> ProjectServiceIdentityAsync(
            CancellationToken cancellationToken)
        {
            var principal = _options.ServiceIdentity;
            if (principal?.Identity?.IsAuthenticated != true)
                return null;

            try
            {
                // A fresh scope per projection: the grant resolver is scoped, runs afresh on every
                // scrape (invariant 13), and must not be resolved from the root provider.
                await using var scope = _services is null
                    ? (Microsoft.Extensions.DependencyInjection.AsyncServiceScope?)null
                    : Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope(_services);
                var carrier = new DefaultHttpContext { User = principal };
                if (scope is { } s)
                    carrier.RequestServices = s.ServiceProvider;
                var projected = await _authFactory.CreateUserContextAsync(
                    carrier, carrier.RequestServices, cancellationToken);
                // A null projection is no scoping authority, refused like a missing service identity.
                return projected is null ? null : UserContexts.Copy(projected);
            }
            // A throwing host factory, or keys that differ only in case (an ordinal host
            // dictionary, which name two values for one context key), leave no scoping authority.
            // Refused like a null projection: the metric is excluded and the scrape goes on. The
            // detail goes to the log only. Only the scrape's own cancellation propagates: a host
            // factory's internal timeout throws OperationCanceledException with the scrape token
            // live, and is refused like any other throw instead of faulting the whole scrape.
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex,
                    "Prometheus service identity projection refused; row-scoped metrics are excluded until the host auth factory projects it.");
                return null;
            }
        }
    }
}
