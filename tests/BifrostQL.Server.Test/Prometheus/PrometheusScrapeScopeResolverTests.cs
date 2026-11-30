using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using BifrostQL.Core.Model;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Prometheus;
using BifrostQL.Server.Test.OData;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Prometheus
{
    /// <summary>
    /// Slice-3 scrape SCOPE decision (criteria 1/3/4). The resolver turns each metric's slice-1
    /// <c>metric-security-mode</c> into the user context its aggregate runs under — a fixed service
    /// identity (<c>aggregate</c>) or declared tenant-label partitioning (<c>per-tenant</c>) — and
    /// fails CLOSED on every misconfiguration. The no-cross-tenant-leakage proofs run the resolved
    /// scope through the real slice-2 collector on seeded SQLite, so scoping is proven end to end,
    /// not asserted on a shape.
    /// </summary>
    public sealed class PrometheusScrapeScopeResolverTests
    {
        private static readonly string[] Seed =
        {
            "CREATE TABLE Sales (id INTEGER PRIMARY KEY, region TEXT NOT NULL, amount REAL NOT NULL);",
            "INSERT INTO Sales(id, region, amount) VALUES (1, 'west', 10.0), (2, 'east', 2.0);",
            "CREATE TABLE Orders (id INTEGER PRIMARY KEY, tenant_id TEXT NOT NULL, status TEXT NOT NULL, amount REAL NOT NULL);",
            "INSERT INTO Orders(id, tenant_id, status, amount) VALUES " +
                "(1, 'tenant-a', 'open', 100.0), (2, 'tenant-a', 'open', 50.0), (3, 'tenant-a', 'closed', 25.0), " +
                "(4, 'tenant-b', 'open', 999.0), (5, 'tenant-b', 'closed', 888.0);",
            // Row-scoped by POLICY rather than by tenant-filter, with rows spanning two
            // partitions (alice / bob) so a metric that runs unscoped is observably a
            // cross-partition aggregate rather than an assertion on shape.
            "CREATE TABLE Notes (id INTEGER PRIMARY KEY, owner_id TEXT NOT NULL, status TEXT NOT NULL, amount REAL NOT NULL);",
            "INSERT INTO Notes(id, owner_id, status, amount) VALUES " +
                "(1, 'alice', 'open', 10.0), (2, 'alice', 'closed', 5.0), " +
                "(3, 'bob', 'open', 700.0), (4, 'bob', 'closed', 300.0);",
        };

        private const string NonTenant =
            "main.Sales { metric-name: sales_total; metric-count: enabled; metric-sum: amount; metric-labels: region }";
        private const string AggregateMode =
            "main.Orders { tenant-filter: tenant_id; metric-name: orders_total; metric-count: enabled; " +
            "metric-sum: amount; metric-labels: status; metric-security-mode: aggregate }";
        private const string PerTenantMode =
            "main.Orders { tenant-filter: tenant_id; metric-name: orders_total; metric-count: enabled; " +
            "metric-sum: amount; metric-labels: tenant_id, status; metric-security-mode: per-tenant }";
        private const string PerTenantNoLabel =
            "main.Orders { tenant-filter: tenant_id; metric-name: orders_total; metric-count: enabled; " +
            "metric-sum: amount; metric-labels: status; metric-security-mode: per-tenant }";

        // A table row-scoped by POLICY, not by tenant-filter. The row scope is role-qualified,
        // so an identity holding no roles is left UNSCOPED by PolicyFilterTransformer — an
        // ambient scrape would therefore aggregate every owner's rows.
        private const string PolicyScopedNoMode =
            "main.Notes { policy-actions: read; policy-row-scope: owner_id = {user_id}; " +
            "policy-row-scope-roles: member; metric-name: notes_total; metric-count: enabled; " +
            "metric-sum: amount; metric-labels: status }";
        private const string PolicyScopedAggregateMode =
            "main.Notes { policy-actions: read; policy-row-scope: owner_id = {user_id}; " +
            "policy-row-scope-roles: member; metric-name: notes_total; metric-count: enabled; " +
            "metric-sum: amount; metric-labels: status; metric-security-mode: aggregate }";

        private static ClaimsPrincipal ServicePrincipal(string tenant) =>
            new(new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "prometheus-service"),
                    new Claim(LocalAuthClaims.Tenant, tenant),
                },
                authenticationType: "test"));

        /// <summary>A service principal with a concrete user id and role, so a table's own
        /// row-scope policy (not a tenant filter) is what narrows it.</summary>
        private static ClaimsPrincipal ScopedServicePrincipal(string userId, string role) =>
            new(new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Role, role),
                },
                authenticationType: "test"));

        private static PrometheusScrapeScopeResolver Resolver(ClaimsPrincipal? serviceIdentity) =>
            new(new PrometheusScrapeSecurityOptions
            {
                BusinessMetricsEnabled = true,
                ScrapeCredential = "token",
                ServiceIdentity = serviceIdentity,
            });

        // ---- criterion 1/3: non-tenant metric runs ungated ---------------------------------

        [Fact]
        public async Task A_non_tenant_metric_is_included_with_an_empty_context()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-nt", new[] { NonTenant }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Sales");
            var config = PrometheusMetricConfig.FromTable(table);

            var scope = await Resolver(serviceIdentity: null).ResolveScopeAsync(config, table);

            scope.IsIncluded.Should().BeTrue();
            scope.UserContext.Should().BeEmpty();
        }

        // ---- criterion 3: aggregate mode = fixed service identity as scoping authority -----

        [Fact]
        public async Task Aggregate_mode_projects_the_service_identity_context()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-agg-ctx", new[] { AggregateMode }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);

            var scope = await Resolver(ServicePrincipal("tenant-a")).ResolveScopeAsync(config, table);

            scope.IsIncluded.Should().BeTrue();
            scope.UserContext!.Should().ContainKey("tenant_id").WhoseValue.Should().Be("tenant-a");
        }

        [Fact]
        public async Task Aggregate_mode_scopes_the_aggregate_to_the_service_identitys_tenant()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-agg", new[] { AggregateMode }, Seed);
            var model = await harness.ModelAsync();
            var table = model.GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);
            var collector = new PrometheusSeriesCollector(harness.Reads);

            var scope = await Resolver(ServicePrincipal("tenant-a")).ResolveScopeAsync(config, table);
            var series = await collector.CollectAsync(config, table, ODataRealDbHarness.EndpointPath, scope.UserContext!);

            // Only tenant-a's rows: open(2/150) + closed(1/25). tenant-b's 999/888 MUST be absent —
            // NO cross-tenant leakage. The global total would be 5 rows / 2062.0.
            series.Samples.Sum(s => s.Count!.Value).Should().Be(3);
            series.Samples.Sum(s => s.Sum!.Value).Should().Be(175d);
        }

        [Fact]
        public async Task Aggregate_mode_scoping_authority_swaps_with_the_service_identity()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-agg-b", new[] { AggregateMode }, Seed);
            var model = await harness.ModelAsync();
            var table = model.GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);
            var collector = new PrometheusSeriesCollector(harness.Reads);

            // A service identity scoped to tenant-b sees ONLY tenant-b — proving the fixed identity
            // is the scoping authority, not an ambient global view.
            var scope = await Resolver(ServicePrincipal("tenant-b")).ResolveScopeAsync(config, table);
            var series = await collector.CollectAsync(config, table, ODataRealDbHarness.EndpointPath, scope.UserContext!);

            series.Samples.Sum(s => s.Count!.Value).Should().Be(2);
            series.Samples.Sum(s => s.Sum!.Value).Should().Be(1887d); // 999 + 888
        }

        // ---- criterion 3/4: per-tenant mode partitions by the tenant label -----------------

        [Fact]
        public async Task Per_tenant_mode_partitions_every_series_by_the_tenant_label()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-pt", new[] { PerTenantMode }, Seed);
            var model = await harness.ModelAsync();
            var table = model.GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);
            var collector = new PrometheusSeriesCollector(harness.Reads);

            var scope = await Resolver(ServicePrincipal("tenant-a")).ResolveScopeAsync(config, table);
            scope.IsIncluded.Should().BeTrue();

            var series = await collector.CollectAsync(config, table, ODataRealDbHarness.EndpointPath, scope.UserContext!);

            // EVERY series carries a tenant_id label = tenant-a: there is no un-partitioned total a
            // scraper could read as a cross-tenant blend, and tenant-b never appears.
            series.Samples.Should().OnlyContain(s =>
                s.Labels.Any(l => l.Key == "tenant_id" && l.Value == "tenant-a"));
            series.Samples.Should().NotContain(s =>
                s.Labels.Any(l => l.Key == "tenant_id" && l.Value == "tenant-b"));
            series.Samples.Sum(s => s.Count!.Value).Should().Be(3);
        }

        [Fact]
        public async Task Per_tenant_mode_rejects_a_table_whose_tenant_column_is_not_a_declared_label()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-pt-nolabel", new[] { PerTenantNoLabel }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);

            var scope = await Resolver(ServicePrincipal("tenant-a")).ResolveScopeAsync(config, table);

            // Not partitionable → EXCLUDED, never silently aggregated cross-tenant.
            scope.IsIncluded.Should().BeFalse();
            scope.UserContext.Should().BeNull();
            scope.Reason.Should().Contain("declared metric label");
        }

        // ---- criterion 4: no anonymous / unfiltered fallback -------------------------------

        [Fact]
        public async Task A_tenant_metric_with_no_service_identity_fails_closed()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-noid", new[] { AggregateMode }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);

            // Enabled surface, credential configured, but NO service identity → excluded, NOT run
            // under an empty/anonymous context that would leak global data.
            var scope = await Resolver(serviceIdentity: null).ResolveScopeAsync(config, table);

            scope.IsIncluded.Should().BeFalse();
            scope.UserContext.Should().BeNull();
            scope.Reason.Should().Contain("service identity");
        }

        [Fact]
        public async Task A_host_factory_returning_null_for_the_service_identity_fails_closed()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-nullctx", new[] { AggregateMode }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);
            var resolver = new PrometheusScrapeScopeResolver(
                new PrometheusScrapeSecurityOptions
                {
                    BusinessMetricsEnabled = true,
                    ScrapeCredential = "token",
                    ServiceIdentity = ServicePrincipal("tenant-a"),
                },
                new NullAuthContextFactory());

            // No projection is no scoping authority: excluded like a missing service identity,
            // never an escaping ArgumentNullException that faults the whole scrape.
            var scope = await resolver.ResolveScopeAsync(config, table);

            scope.IsIncluded.Should().BeFalse();
            scope.UserContext.Should().BeNull();
            scope.Reason.Should().Contain("service identity");
        }

        private sealed class NullAuthContextFactory : BifrostQL.Server.IBifrostAuthContextFactory
        {
            public IDictionary<string, object?> CreateUserContext(Microsoft.AspNetCore.Http.HttpContext context) => null!;
        }

        [Fact]
        public async Task A_case_twin_service_projection_excludes_only_the_row_scoped_metric()
        {
            // An ordinal-keyed projection whose keys differ only in case is no single scoping
            // authority: the copy into the case-insensitive context refuses it. That refusal
            // escaped the scope decision and faulted the whole scrape. It must exclude the row-scoped
            // metric, as a null projection does, and leave the unscoped metric served.
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-casetwin", new[] { NonTenant, AggregateMode }, Seed);
            var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<PrometheusScrapeScopeResolver>();
            var resolver = new PrometheusScrapeScopeResolver(
                new PrometheusScrapeSecurityOptions
                {
                    BusinessMetricsEnabled = true,
                    ScrapeCredential = "token",
                    ServiceIdentity = ServicePrincipal("tenant-a"),
                },
                new CaseTwinAuthContextFactory(),
                logger);
            var service = new PrometheusScrapeService(
                harness.Reads,
                resolver,
                new PrometheusSeriesCollector(harness.Reads),
                new PrometheusExpositionOptions { Endpoint = ODataRealDbHarness.EndpointPath, GlobalMaxCardinality = 1000 });

            var text = await service.ScrapeAsync();

            text.Should().Contain("sales_total{region=\"west\"} 1\n", "the unscoped metric is still served");
            text.Should().NotContain("orders_total", "the row-scoped metric has no single scoping authority");

            var table = (await harness.ModelAsync()).GetTableFromDbName("Orders");
            var scope = await resolver.ResolveScopeAsync(PrometheusMetricConfig.FromTable(table), table);
            scope.IsIncluded.Should().BeFalse();
            scope.UserContext.Should().BeNull();
            scope.Reason.Should().Contain("service identity").And.NotContain("tenant_id");

            // The detail (which key collided) is logged server-side, never put in the reason.
            logger.Collector.GetSnapshot().Should().Contain(r =>
                r.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && r.Exception is InvalidOperationException
                && r.Exception.Message.Contains("TENANT_ID"));
        }

        [Fact]
        public async Task A_throwing_host_factory_excludes_only_the_row_scoped_metric()
        {
            // A host factory that throws for the service identity is no scoping authority. The
            // throw escaped the scope decision and faulted the whole scrape; it must exclude the
            // row-scoped metric and leave the unscoped metric served.
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-throwing", new[] { NonTenant, AggregateMode }, Seed);
            var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<PrometheusScrapeScopeResolver>();
            var resolver = new PrometheusScrapeScopeResolver(
                new PrometheusScrapeSecurityOptions
                {
                    BusinessMetricsEnabled = true,
                    ScrapeCredential = "token",
                    ServiceIdentity = ServicePrincipal("tenant-a"),
                },
                new ThrowingAuthContextFactory(),
                logger);
            var service = new PrometheusScrapeService(
                harness.Reads,
                resolver,
                new PrometheusSeriesCollector(harness.Reads),
                new PrometheusExpositionOptions { Endpoint = ODataRealDbHarness.EndpointPath, GlobalMaxCardinality = 1000 });

            var text = await service.ScrapeAsync();

            text.Should().Contain("sales_total{region=\"west\"} 1\n", "the unscoped metric is still served");
            text.Should().NotContain("orders_total", "a throwing projection is no scoping authority");
            logger.Collector.GetSnapshot().Should().Contain(r =>
                r.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                && r.Exception is ArgumentException
                && r.Exception.Message == ThrowingAuthContextFactory.Detail);
        }

        [Fact]
        public async Task A_host_factory_timing_out_internally_excludes_only_the_row_scoped_metric()
        {
            // The host factory's own timeout throws OperationCanceledException although the scrape
            // token never fired. Only the scrape's own cancellation may fault the scrape; any
            // other cancellation is a refused projection like any other throw.
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-host-timeout", new[] { NonTenant, AggregateMode }, Seed);
            var logger = new Microsoft.Extensions.Logging.Testing.FakeLogger<PrometheusScrapeScopeResolver>();
            var resolver = new PrometheusScrapeScopeResolver(
                new PrometheusScrapeSecurityOptions
                {
                    BusinessMetricsEnabled = true,
                    ScrapeCredential = "token",
                    ServiceIdentity = ServicePrincipal("tenant-a"),
                },
                new ThrowingAuthContextFactory(() => new TaskCanceledException("host factory timed out")),
                logger);
            var service = new PrometheusScrapeService(
                harness.Reads,
                resolver,
                new PrometheusSeriesCollector(harness.Reads),
                new PrometheusExpositionOptions { Endpoint = ODataRealDbHarness.EndpointPath, GlobalMaxCardinality = 1000 });

            using var scrape = new CancellationTokenSource();
            var text = await service.ScrapeAsync(scrape.Token);

            scrape.IsCancellationRequested.Should().BeFalse("the scrape token never fired");
            text.Should().Contain("sales_total{region=\"west\"} 1\n", "the unscoped metric is still served");
            text.Should().NotContain("orders_total", "a timed-out projection is no scoping authority");
            logger.Collector.GetSnapshot().Should().Contain(r =>
                r.Level == Microsoft.Extensions.Logging.LogLevel.Warning && r.Exception is TaskCanceledException);
        }

        private sealed class ThrowingAuthContextFactory : BifrostQL.Server.IBifrostAuthContextFactory
        {
            public const string Detail = "host factory cannot project this principal";
            private readonly Func<Exception> _exception;

            public ThrowingAuthContextFactory() : this(() => new ArgumentException(Detail))
            {
            }

            public ThrowingAuthContextFactory(Func<Exception> exception) => _exception = exception;

            public IDictionary<string, object?> CreateUserContext(Microsoft.AspNetCore.Http.HttpContext context) =>
                throw _exception();
        }

        private sealed class CaseTwinAuthContextFactory : BifrostQL.Server.IBifrostAuthContextFactory
        {
            public IDictionary<string, object?> CreateUserContext(Microsoft.AspNetCore.Http.HttpContext context) =>
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["tenant_id"] = "tenant-a",
                    ["TENANT_ID"] = "tenant-b",
                };
        }

        [Fact]
        public async Task Per_tenant_mode_with_no_service_identity_fails_closed()
        {
            await using var harness = await ODataRealDbHarness.StartAsync("scope-pt-noid", new[] { PerTenantMode }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);

            var scope = await Resolver(serviceIdentity: null).ResolveScopeAsync(config, table);

            scope.IsIncluded.Should().BeFalse();
        }

        // ---- criterion 4: POLICY row-scoping needs the same explicit decision ---------------
        // Invariant 11: the "does this table need an explicit security decision?" test must
        // cover ANY identity-derived row-scoping mechanism, not only `tenant-filter`. A table
        // scoped by `policy-row-scope` has exactly the same ambient-cross-partition exposure.

        [Fact]
        public async Task An_unscoped_context_over_a_policy_scoped_table_sees_every_partition()
        {
            // The exposure this fix closes, demonstrated directly: running the aggregate under
            // the empty/anonymous context (what the resolver used to hand back for any table
            // without a tenant-filter) blends alice's and bob's rows into one global total.
            // The role-qualified row scope does not narrow a role-less identity, so nothing
            // downstream saves the scrape.
            //
            // The metadata declares a mode only so the model loads: model-load validation now
            // rejects a policy-row-scoped metric that declares none. What is demonstrated here
            // is the COLLECTOR's behaviour under an empty context, which the declared mode does
            // not affect — the resolver is bypassed entirely.
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-policy-leak", new[] { PolicyScopedAggregateMode }, Seed);
            var model = await harness.ModelAsync();
            var table = model.GetTableFromDbName("Notes");
            var config = PrometheusMetricConfig.FromTable(table);
            var collector = new PrometheusSeriesCollector(harness.Reads);

            var series = await collector.CollectAsync(
                config, table, ODataRealDbHarness.EndpointPath, new Dictionary<string, object?>());

            series.Samples.Sum(s => s.Count!.Value).Should().Be(4);
            series.Samples.Sum(s => s.Sum!.Value).Should().Be(1015d);
        }

        [Fact]
        public async Task A_policy_row_scoped_metric_with_no_declared_mode_is_refused_at_model_load()
        {
            // A policy-row-scoped metric declaring no mode is now rejected when the model
            // loads, so it can never reach a scrape at all — strictly stronger than the
            // resolver excluding the series at scrape time, and the same treatment the
            // tenant-filter spelling has always had.
            //
            // The resolver keeps its own fail-closed branch for this case as defence in
            // depth (a model built programmatically bypasses this validation); that branch
            // is simply no longer reachable through a normal load, which is why this asserts
            // on the load rather than on the resolver.
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-policy-nomode", new[] { PolicyScopedNoMode }, Seed);

            // The model loads lazily, so validation runs here rather than at StartAsync.
            var act = async () => await harness.ModelAsync();

            (await act.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Contain("metric-security-mode");
        }

        [Fact]
        public async Task A_policy_row_scoped_metric_with_no_service_identity_fails_closed()
        {
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-policy-noid", new[] { PolicyScopedAggregateMode }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Notes");
            var config = PrometheusMetricConfig.FromTable(table);

            var scope = await Resolver(serviceIdentity: null).ResolveScopeAsync(config, table);

            scope.IsIncluded.Should().BeFalse();
            scope.UserContext.Should().BeNull();
            scope.Reason.Should().Contain("service identity");
        }

        [Fact]
        public async Task A_policy_row_scoped_metric_runs_under_the_declared_service_identity()
        {
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-policy-agg", new[] { PolicyScopedAggregateMode }, Seed);
            var model = await harness.ModelAsync();
            var table = model.GetTableFromDbName("Notes");
            var config = PrometheusMetricConfig.FromTable(table);
            var collector = new PrometheusSeriesCollector(harness.Reads);

            // Operator declared a mode AND a service identity that the table's own row-scope
            // policy narrows (a `member` whose user id is alice). The metric then exposes
            // alice's partition only — bob's 700/300 must never appear.
            var scope = await Resolver(ScopedServicePrincipal("alice", "member")).ResolveScopeAsync(config, table);
            scope.IsIncluded.Should().BeTrue();

            var series = await collector.CollectAsync(
                config, table, ODataRealDbHarness.EndpointPath, scope.UserContext!);

            series.Samples.Sum(s => s.Count!.Value).Should().Be(2);
            series.Samples.Sum(s => s.Sum!.Value).Should().Be(15d);
        }

        [Fact]
        public async Task A_policy_row_scoped_metric_cannot_declare_per_tenant_partitioning()
        {
            // per-tenant means "partition every series by the table's declared tenant column".
            // A policy-scoped table has no tenant column, so there is nothing to partition by:
            // excluded, never silently run as one blended series.
            await using var harness = await ODataRealDbHarness.StartAsync(
                "scope-policy-pt",
                new[] { PolicyScopedAggregateMode.Replace("aggregate", "per-tenant") },
                Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Notes");
            var config = PrometheusMetricConfig.FromTable(table);

            var scope = await Resolver(ScopedServicePrincipal("alice", "member")).ResolveScopeAsync(config, table);

            scope.IsIncluded.Should().BeFalse();
            scope.Reason.Should().Contain("tenant-filter");
        }

        [Fact]
        public async Task The_service_identity_gets_the_grant_resolvers_grants_afresh_on_every_scrape()
        {
            // The scrape identity is projected like every other front door's caller: a host
            // IGrantResolver's grants are unioned into its permissions, and the resolver runs
            // again on the next scrape (invariant 13). The scrape used to project with no
            // service provider, so the resolver never ran for it.
            await using var harness = await ODataRealDbHarness.StartAsync("scope-grants", new[] { AggregateMode }, Seed);
            var table = (await harness.ModelAsync()).GetTableFromDbName("Orders");
            var config = PrometheusMetricConfig.FromTable(table);
            var runs = 0;
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddBifrostGrantResolver((identity, sp, ct) =>
            {
                runs++;
                return new ValueTask<IReadOnlyCollection<string>>(new[] { $"orders.metrics.{identity.Id}" });
            });
            services.AddBifrostPrometheus(o =>
            {
                o.Security = new PrometheusScrapeSecurityOptions
                {
                    BusinessMetricsEnabled = true,
                    ScrapeCredential = "token",
                    ServiceIdentity = ServicePrincipal("tenant-a"),
                };
            });
            await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions
                .BuildServiceProvider(services, new Microsoft.Extensions.DependencyInjection.ServiceProviderOptions { ValidateScopes = true });
            var resolver = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<PrometheusScrapeScopeResolver>(provider);

            var first = await resolver.ResolveScopeAsync(config, table);
            var second = await resolver.ResolveScopeAsync(config, table);

            first.IsIncluded.Should().BeTrue();
            first.UserContext![MetadataKeys.Auth.DefaultPermissionsContextKey]
                .Should().BeAssignableTo<IEnumerable<string>>()
                .Which.Should().Contain("orders.metrics.prometheus-service");
            second.IsIncluded.Should().BeTrue();
            runs.Should().Be(2, "the grant is re-resolved on every scrape, never memoized");
        }
    }
}
