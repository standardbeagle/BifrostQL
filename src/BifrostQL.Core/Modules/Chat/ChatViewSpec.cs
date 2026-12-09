using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace BifrostQL.Core.Modules.Chat
{
    /// <summary>
    /// The kinds of live view a chat tool can hand the client (<see cref="ChatViewSpec.Kind"/>).
    /// A closed set: a client renders only these, and a spec of any other kind is refused when
    /// it is built, never relayed.
    /// </summary>
    public static class ChatViewKinds
    {
        /// <summary>A server-paged grid over one table: <c>{ table, columns, filter?, filterType?, sort?, pageSize }</c>.</summary>
        public const string Grid = "grid";

        /// <summary>A chart: a <c>bifrost.chart</c> definition (aggregate queries only).</summary>
        public const string Chart = "chart";

        /// <summary>A pivot: a <c>bifrost.pivot</c> definition.</summary>
        public const string Pivot = "pivot";

        /// <summary>A dashboard: <c>{ title, tiles: [{ id, kind, spec, layout }] }</c>.</summary>
        public const string Dashboard = "dashboard";

        /// <summary>Every kind, in the order the tools are listed.</summary>
        public static IReadOnlyList<string> All { get; } = new[] { Grid, Chart, Pivot, Dashboard };

        /// <summary>True when <paramref name="kind"/> is one of <see cref="All"/> (exact, lower case).</summary>
        public static bool IsKnown(string? kind) => kind is not null && All.Contains(kind, StringComparer.Ordinal);
    }

    /// <summary>
    /// The model-scoped view tool names (<see cref="IChatModelConnector"/>): one tool per view
    /// kind, plus <see cref="PinToDashboard"/>, which proposes a pin and writes nothing. Shared by
    /// the server connector and the clients so a rename is one change.
    /// </summary>
    public static class ChatViewTools
    {
        /// <summary>Shows a live grid (<see cref="ChatViewKinds.Grid"/>).</summary>
        public const string ShowGrid = "show_grid";

        /// <summary>Shows a live chart (<see cref="ChatViewKinds.Chart"/>).</summary>
        public const string ShowChart = "show_chart";

        /// <summary>Shows a live pivot (<see cref="ChatViewKinds.Pivot"/>).</summary>
        public const string ShowPivot = "show_pivot";

        /// <summary>Shows a dashboard of tiles (<see cref="ChatViewKinds.Dashboard"/>).</summary>
        public const string BuildDashboard = "build_dashboard";

        /// <summary>Proposes pinning a shown view to a dashboard; the user's click saves it (<see cref="ChatViewPinProposal"/>).</summary>
        public const string PinToDashboard = "pin_to_dashboard";

        /// <summary>The view kind each <c>show_*</c>/<c>build_*</c> tool produces.</summary>
        public static IReadOnlyDictionary<string, string> KindByTool { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ShowGrid] = ChatViewKinds.Grid,
            [ShowChart] = ChatViewKinds.Chart,
            [ShowPivot] = ChatViewKinds.Pivot,
            [BuildDashboard] = ChatViewKinds.Dashboard,
        };
    }

    /// <summary>
    /// A live view a chat tool hands the CLIENT: what to show, never the data itself. The spec
    /// names tables and columns by their GraphQL names, checked against the model the tool set was
    /// built from, and carries filter values as GraphQL filter JSON. It never carries SQL or
    /// GraphQL text. The client turns it into a GraphQL query with its own builders and fetches the
    /// rows from the same endpoint, under the same identity and profile as the chat, so every row
    /// the user sees passes the same transformers, read guards and row ceiling a direct GraphQL
    /// request does.
    /// <para>
    /// The view goes to transports only (the chat middleware relays it as the SSE <c>view</c>
    /// event); it never enters the model conversation. What the model reads is the tool result's
    /// <see cref="ChatToolResult.TextPayload"/>: a capped summary the connector computed through
    /// <c>IQueryIntentExecutor</c> under the caller's context.
    /// </para>
    /// </summary>
    public sealed class ChatViewSpec
    {
        /// <summary>The longest title a view may carry.</summary>
        public const int MaxTitleLength = 200;

        /// <summary>
        /// Builds a view. Throws <see cref="ArgumentException"/> for an unknown kind, a blank or
        /// over-long title, a spec that is not a JSON object, or a view id not shaped like
        /// <see cref="NewViewId"/> makes. Connectors normally call <see cref="Create"/>.
        /// </summary>
        public ChatViewSpec(string viewId, string kind, string title, JsonElement spec, ChatViewPreview? preview = null)
        {
            if (viewId is null || !IsViewId(viewId))
                throw new ArgumentException("A view id is 'v_' and 32 lower-case hex digits.", nameof(viewId));
            if (!ChatViewKinds.IsKnown(kind))
                throw new ArgumentException(
                    $"Unknown view kind; expected one of {string.Join(", ", ChatViewKinds.All)}.", nameof(kind));
            if (string.IsNullOrWhiteSpace(title))
                throw new ArgumentException("A view needs a title.", nameof(title));
            if (title.Length > MaxTitleLength)
                throw new ArgumentException($"A view title is at most {MaxTitleLength} characters.", nameof(title));
            if (spec.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("A view spec is a JSON object.", nameof(spec));

            ViewId = viewId;
            Kind = kind;
            Title = title.Trim();
            Spec = spec.Clone();
            Preview = preview;
        }

        /// <summary>A view with a fresh <see cref="NewViewId"/>.</summary>
        public static ChatViewSpec Create(string kind, string title, JsonElement spec, ChatViewPreview? preview = null)
            => new(NewViewId(), kind, title, spec, preview);

        /// <summary>A server-random view id (<c>v_</c> + 128 random bits as hex), used for pins and de-duplication.</summary>
        public static string NewViewId() => "v_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        /// <summary>True when <paramref name="viewId"/> has the shape <see cref="NewViewId"/> produces.</summary>
        public static bool IsViewId(string? viewId) =>
            viewId is { Length: 34 } && viewId.StartsWith("v_", StringComparison.Ordinal)
            && viewId.AsSpan(2).IndexOfAnyExcept("0123456789abcdef") < 0;

        /// <summary>Server-random id; a later <see cref="ChatViewTools.PinToDashboard"/> names the view by it.</summary>
        public string ViewId { get; }

        /// <summary>One of <see cref="ChatViewKinds"/>.</summary>
        public string Kind { get; }

        /// <summary>The heading the client shows over the view.</summary>
        public string Title { get; }

        /// <summary>The kind's definition (see <see cref="ChatViewKinds"/>): model names and filter values only.</summary>
        public JsonElement Spec { get; }

        /// <summary>
        /// Optional first rows for clients that cannot query (a text-only client, a log); an
        /// interactive client ignores it and fetches live.
        /// </summary>
        public ChatViewPreview? Preview { get; }
    }

    /// <summary>
    /// The first rows of a view, already read under the caller's identity: at most
    /// <see cref="MaxRows"/> rows, each as long as <see cref="Columns"/>.
    /// <see cref="Truncated"/> says there were more.
    /// </summary>
    public sealed class ChatViewPreview
    {
        /// <summary>The most rows a preview carries.</summary>
        public const int MaxRows = 20;

        /// <summary>Throws <see cref="ArgumentException"/> for no columns, more than <see cref="MaxRows"/> rows, or a row of the wrong width.</summary>
        public ChatViewPreview(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<object?>> rows, bool truncated)
        {
            ArgumentNullException.ThrowIfNull(columns);
            ArgumentNullException.ThrowIfNull(rows);
            if (columns.Count == 0)
                throw new ArgumentException("A preview names at least one column.", nameof(columns));
            if (rows.Count > MaxRows)
                throw new ArgumentException($"A preview carries at most {MaxRows} rows.", nameof(rows));
            if (rows.Any(r => r is null || r.Count != columns.Count))
                throw new ArgumentException("Every preview row has one value per column.", nameof(rows));
            Columns = columns;
            Rows = rows;
            Truncated = truncated;
        }

        /// <summary>Column headings: GraphQL column names, or <c>op:column</c> for a measure.</summary>
        public IReadOnlyList<string> Columns { get; }

        /// <summary>The rows, one value per column.</summary>
        public IReadOnlyList<IReadOnlyList<object?>> Rows { get; }

        /// <summary>True when the view has more rows than the preview carries.</summary>
        public bool Truncated { get; }
    }

    /// <summary>
    /// A proposal to pin a view the stream showed earlier to a dashboard. It is a proposal only:
    /// producing it writes nothing. The client shows it as a card, and the pin is saved by the
    /// user's click, through the client's own saved-objects store under the user's identity.
    /// </summary>
    public sealed class ChatViewPinProposal
    {
        /// <summary>Throws <see cref="ArgumentException"/> for a malformed view id, or a blank or over-long dashboard name or title.</summary>
        public ChatViewPinProposal(string viewId, string dashboard, string? title = null)
        {
            if (!ChatViewSpec.IsViewId(viewId))
                throw new ArgumentException("A view id is 'v_' and 32 lower-case hex digits.", nameof(viewId));
            if (string.IsNullOrWhiteSpace(dashboard) || dashboard.Length > ChatViewSpec.MaxTitleLength)
                throw new ArgumentException(
                    $"A dashboard name is 1 to {ChatViewSpec.MaxTitleLength} characters.", nameof(dashboard));
            if (title is not null && (string.IsNullOrWhiteSpace(title) || title.Length > ChatViewSpec.MaxTitleLength))
                throw new ArgumentException(
                    $"A tile title is 1 to {ChatViewSpec.MaxTitleLength} characters.", nameof(title));
            ViewId = viewId;
            Dashboard = dashboard.Trim();
            Title = title?.Trim();
        }

        /// <summary>The <see cref="ChatViewSpec.ViewId"/> of the view to pin.</summary>
        public string ViewId { get; }

        /// <summary>The dashboard's name: an existing one, or the name of a new one.</summary>
        public string Dashboard { get; }

        /// <summary>The tile's title, or null to keep the view's.</summary>
        public string? Title { get; }
    }
}
