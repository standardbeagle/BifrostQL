using System.Text.Json;
using BifrostQL.Dba;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Ddl;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Safety;
using BifrostQL.Dba.Session;
using BifrostQL.UI.Web;

namespace BifrostQL.UI.NativeBridge
{
    /// <summary>
    /// The shared state behind the <c>dba-*</c> bridge kinds: one per process, so the Photino
    /// channel and the HTTP test mirror see the same capability cache, preview tokens and
    /// recordings. <see cref="ConnectionState"/>'s activation callback resets all three.
    /// </summary>
    public sealed class DbaServices
    {
        public DbaServices(DbaRecorderRegistry registry, DbaSessionFactory? sessions = null, DbaDdlPreviewStore? previews = null)
        {
            Registry = registry;
            Sessions = sessions ?? new DbaSessionFactory(registry);
            Previews = previews ?? new DbaDdlPreviewStore();
        }

        /// <summary>A set bound to <paramref name="state"/>: every activation resets it.</summary>
        public static DbaServices Create(ConnectionState state)
        {
            var services = new DbaServices(new DbaRecorderRegistry());
            state.OnActivated(services.OnConnectionChangedAsync);
            return services;
        }

        public DbaRecorderRegistry Registry { get; }
        public DbaSessionFactory Sessions { get; }
        public DbaDdlPreviewStore Previews { get; }

        /// <summary>A connection change: stop every recording, drop the capability cache and every preview token.</summary>
        public async Task OnConnectionChangedAsync()
        {
            Sessions.Invalidate();
            Previews.Clear();
            await Registry.StopAllAsync(DbaStopReason.ConnectionChanged);
        }
    }

    /// <summary>
    /// The Performance pane's bridge kinds (spec 3.4): parsing and delegation only, no SQL. Each
    /// payload is parsed strictly by <see cref="DbaPayload"/> (a bad one is a client-caused 400),
    /// every node ref is parsed by <see cref="DbaNodeRefCodec"/> against the active engine before
    /// any feature code sees it, and the call is delegated to the engine's
    /// <see cref="DbaProvider"/>. Reads and writes alike run under the existing transports' rules:
    /// registered on the Photino bridge and the loopback HTTP mirror
    /// (<c>X-Bifrost-Bridge: 1</c> + JSON), the same exposure <c>exec-sql</c> already has.
    /// </summary>
    public sealed class DbaBridgeHandlers
    {
        /// <summary>Every kind this registers, for the registration tests.</summary>
        public static readonly IReadOnlyList<string> Kinds =
        [
            "dba-capabilities", "dba-tree-children", "dba-node-detail", "dba-exact-count", "dba-space",
            "dba-index-health", "dba-top-queries", "dba-query-detail", "dba-plan",
            "dba-recording-start", "dba-recording-poll", "dba-recording-stop", "dba-recording-list",
            "dba-monitor-snapshot", "dba-index-suggestions", "dba-ddl-preview", "dba-ddl-apply",
        ];

        /// <summary>The refusal for running a writing statement without the confirmation.</summary>
        public const string ConfirmExecuteMessage =
            "This statement changes data. Confirm it to run it inside a transaction that is rolled back.";

        /// <summary>The refusal for running a T-SQL batch that would end the transaction it is rolled back with.</summary>
        public const string EndsItsOwnTransactionMessage =
            "Explain (run) rolls the statement back, so it cannot run one that contains COMMIT or ROLLBACK. Explain the statement on its own.";

        /// <summary>Default command timeouts per kind, in seconds (spec 3.4).</summary>
        internal static class Timeouts
        {
            public const int Capabilities = 15, Tree = 30, ExactCount = 120, Space = 60, Queries = 30, Plan = 30,
                ActualPlan = 300, Recording = 30, Monitor = 10, Suggestions = 120, Preview = 30;

            public static int IndexHealth(DbaScanMode mode) => mode switch
            {
                DbaScanMode.Sampled => 180,
                DbaScanMode.Detailed => 600,
                _ => 60,
            };
        }

        private readonly ConnectionState _state;
        private readonly DbaServices _dba;

        public DbaBridgeHandlers(ConnectionState state, DbaServices dba)
        {
            _state = state;
            _dba = dba;
        }

        public void Register(IBridgeRegistry bridge)
        {
            bridge.Register("dba-capabilities", CapabilitiesAsync);
            bridge.Register("dba-tree-children", TreeChildrenAsync);
            bridge.Register("dba-node-detail", NodeDetailAsync);
            bridge.Register("dba-exact-count", ExactCountAsync);
            bridge.Register("dba-space", SpaceAsync);
            bridge.Register("dba-index-health", IndexHealthAsync);
            bridge.Register("dba-top-queries", TopQueriesAsync);
            bridge.Register("dba-query-detail", QueryDetailAsync);
            bridge.Register("dba-plan", PlanAsync);
            bridge.Register("dba-recording-start", RecordingStartAsync);
            bridge.Register("dba-recording-poll", RecordingPollAsync);
            bridge.Register("dba-recording-stop", RecordingStopAsync);
            bridge.Register("dba-recording-list", RecordingListAsync);
            bridge.Register("dba-monitor-snapshot", MonitorAsync);
            bridge.Register("dba-index-suggestions", SuggestionsAsync);
            bridge.Register("dba-ddl-preview", PreviewAsync);
            bridge.Register("dba-ddl-apply", ApplyAsync);
        }

        private Task<DbaSession> SessionAsync(int timeoutSeconds, CancellationToken ct, bool refresh = false)
        {
            var active = _state.RequireActive();
            return _dba.Sessions.CreateAsync(active, active.ConnectionString, active.Provider, timeoutSeconds, refresh, ct);
        }

        /// <summary>Parses every client node ref against the session's engine (the strict grammar), before delegation.</summary>
        private static void Check(DbaSession session, params DbaNodeRef?[] nodes)
        {
            foreach (var node in nodes)
            {
                if (node is not null)
                    DbaNodeRefCodec.Parse(node, session.Engine);
            }
        }

        private async Task<object?> CapabilitiesAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.Capabilities(payload);
            var session = await SessionAsync(Timeouts.Capabilities, ct, request.Refresh);
            var caps = session.Capabilities;
            var recorders = session.Provider.Recorders;
            var sweep = await recorders.SweepAsync(session, _dba.Registry.OwnedServerSessions(), ct);
            var serverCapture = caps.ServerCapture.Status == DbaStatus.Unavailable ? caps.ServerCapture : recorders.Availability(session);
            return new DbaCapabilitiesResponse(
                DbaCapabilities.EngineName(caps.Engine),
                caps.Version,
                caps.Edition,
                caps.Features,
                caps.CanWriteDdl,
                caps.ReadOnlyReason,
                new DbaRecordingCapabilities(serverCapture, sweep.MysqlHistoryLongLeftOn));
        }

        private async Task<object?> TreeChildrenAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.TreeChildren(payload);
            var session = await SessionAsync(Timeouts.Tree, ct);
            Check(session, request.Parent);
            return await Classified(session, DbaFeatures.Tree, () => session.Provider.Catalog.TreeChildrenAsync(session, request, ct));
        }

        private async Task<object?> NodeDetailAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.Node("dba-node-detail", payload);
            var session = await SessionAsync(Timeouts.Tree, ct);
            Check(session, request.Node);
            return await Classified(session, DbaFeatures.Tree, () => session.Provider.Catalog.NodeDetailAsync(session, request, ct));
        }

        private async Task<object?> ExactCountAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.Node("dba-exact-count", payload);
            var session = await SessionAsync(Timeouts.ExactCount, ct);
            Check(session, request.Node);
            return await Classified(session, DbaFeatures.ExactCount, () => session.Provider.Catalog.ExactCountAsync(session, request, ct));
        }

        private async Task<object?> SpaceAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.Space(payload);
            var session = await SessionAsync(Timeouts.Space, ct);
            Check(session, request.Root);
            return await Classified(session, DbaFeatures.Space, () => session.Provider.Catalog.SpaceAsync(session, request, ct));
        }

        private async Task<object?> IndexHealthAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.IndexHealth(payload);
            var session = await SessionAsync(Timeouts.IndexHealth(request.Mode), ct);
            Check(session, request.Scope);
            return await session.Provider.IndexHealth.AnalyzeAsync(session, request, ct);
        }

        private async Task<object?> TopQueriesAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.TopQueries(payload);
            var session = await SessionAsync(Timeouts.Queries, ct);
            return await Classified(session, DbaFeatures.TopQueries, () => session.Provider.QueryStats.TopQueriesAsync(session, request, ct));
        }

        private async Task<object?> QueryDetailAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.QueryDetail(payload);
            var session = await SessionAsync(Timeouts.Queries, ct);
            return await Classified(session, DbaFeatures.TopQueries, () => session.Provider.QueryStats.QueryDetailAsync(session, request, ct));
        }

        private async Task<object?> PlanAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.Plan(payload);
            var session = await SessionAsync(request.Actual ? Timeouts.ActualPlan : Timeouts.Plan, ct);
            if (request.PlanRef is { } planRef)
                return await Classified(session, DbaFeatures.Plans, () => session.Provider.QueryStats.StoredPlanAsync(session, planRef, ct));

            // Explaining must never run a second statement (spec 3.3).
            var statement = DbaStatementGuard.RequireSingle(request.Statement!, session.Engine);
            if (request.Actual && !DbaStatementGuard.IsPlainRead(statement, session.Engine))
            {
                // First: the confirmation promises a rollback, which this statement would have ended already.
                if (DbaStatementGuard.EndsItsOwnTransaction(statement, session.Engine))
                    throw new ArgumentException(EndsItsOwnTransactionMessage);
                if (!request.ConfirmExecute)
                    throw new ArgumentException(ConfirmExecuteMessage);
                if (session.Capabilities.CanWriteDdl == DbaWriteAbility.No)
                    throw new ArgumentException(session.Capabilities.ReadOnlyReason ?? DbaDdlRenderer.NoDdlPermissionReason);
            }
            return await Classified(session, request.Actual ? DbaFeatures.ActualPlans : DbaFeatures.Plans,
                () => session.Provider.Planner.ExplainAsync(session, statement, request.Actual, ct));
        }

        private async Task<object?> RecordingStartAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.RecordingStart(payload);
            var session = await SessionAsync(Timeouts.Recording, ct);
            return await _dba.Registry.StartAsync(session, request, ct);
        }

        private Task<object?> RecordingPollAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.RecordingPoll(payload);
            return Task.FromResult<object?>(_dba.Registry.Poll(request.RecordingId, request.AfterSeq, request.Max));
        }

        private async Task<object?> RecordingStopAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.RecordingId("dba-recording-stop", payload);
            return await _dba.Registry.StopAsync(request.RecordingId);
        }

        private Task<object?> RecordingListAsync(JsonElement payload, CancellationToken ct)
        {
            DbaPayload.Empty("dba-recording-list", payload);
            return Task.FromResult<object?>(_dba.Registry.List());
        }

        private async Task<object?> MonitorAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.Monitor(payload);
            var session = await SessionAsync(Timeouts.Monitor, ct);
            var sections = await session.Provider.Monitor.SnapshotAsync(session, request, ct);
            return new DbaMonitorSnapshot(DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), sections);
        }

        private async Task<object?> SuggestionsAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.IndexSuggestions(payload);
            var session = await SessionAsync(Timeouts.Suggestions, ct);
            Check(session, request.Scope);
            return await Classified(session, DbaFeatures.Advisor, () => session.Provider.AdvisorSource.SuggestAsync(session, request, ct));
        }

        private async Task<object?> PreviewAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.DdlPreview(payload);
            var session = await SessionAsync(Timeouts.Preview, ct);
            Check(session, [.. request.Targets]);
            var rendered = await Classified(session, DbaFeatures.Maintenance, () => session.Provider.Ddl.RenderAsync(session, request, ct));
            if (rendered.Data is not { } plan)
                return new DbaSection<DbaDdlPreviewResponse>(rendered.Status, null, rendered.Unavailable, rendered.Partial);
            var token = _dba.Previews.Store(plan, session.ConnectionKey);
            var response = new DbaDdlPreviewResponse(token, plan.Statements, plan.RunsInTransaction, plan.Warnings,
                plan.CanApply, plan.CannotApplyReason, plan.Estimate);
            return new DbaSection<DbaDdlPreviewResponse>(rendered.Status, response, rendered.Unavailable, rendered.Partial);
        }

        private async Task<object?> ApplyAsync(JsonElement payload, CancellationToken ct)
        {
            var request = DbaPayload.DdlApply(payload);
            var active = _state.RequireActive();
            var plan = _dba.Previews.Take(request.PreviewToken, active);
            var session = await _dba.Sessions.CreateAsync(active, active.ConnectionString, active.Provider, DbaDdlExecutor.TimeoutSeconds, false, ct);
            return await DbaDdlExecutor.ExecuteAsync(session, plan, ct);
        }

        /// <summary>
        /// The backstop of spec 3.2: a permission/feature error an implementation let escape still
        /// becomes the section's reason, not a 500. Anything unmapped propagates to the bridge.
        /// </summary>
        private static async Task<DbaSection<T>> Classified<T>(DbaSession session, string feature, Func<Task<DbaSection<T>>> call)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (DbaErrorClassifier.TryUnavailable(ex, session.Engine, feature, out var why))
            {
                return DbaSection<T>.Missing(why);
            }
        }
    }
}
