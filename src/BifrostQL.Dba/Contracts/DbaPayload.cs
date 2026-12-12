using System.Text.Json;

namespace BifrostQL.Dba.Contracts;

/// <summary>
/// Strict parsing of a dba-* bridge payload into its request record (spec 3.4). Every failure is
/// an <see cref="ArgumentException"/> (the bridge answers 400) whose text names only the field,
/// never the client's value: an unknown property, a wrong JSON type, an out-of-range number and a
/// value outside a closed set are all refused rather than defaulted.
/// </summary>
public sealed class DbaPayload
{
    private readonly string _kind;
    private readonly JsonElement _root;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    private DbaPayload(string kind, JsonElement root)
    {
        _kind = kind;
        _root = root;
    }

    /// <summary>Opens <paramref name="payload"/>; an absent or null payload reads as <c>{}</c>.</summary>
    public static DbaPayload Open(string kind, JsonElement payload)
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return new DbaPayload(kind, default);
        if (payload.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"{kind} payload must be a JSON object.");
        return new DbaPayload(kind, payload);
    }

    private bool TryGet(string name, out JsonElement value)
    {
        _seen.Add(name);
        if (_root.ValueKind == JsonValueKind.Object && _root.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null)
            return true;
        value = default;
        return false;
    }

    private ArgumentException Bad(string name, string expected) => new($"{_kind}: '{name}' must be {expected}.");

    public bool Bool(string name, bool fallback = false)
    {
        if (!TryGet(name, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Bad(name, "true or false"),
        };
    }

    public bool? OptionalBool(string name) => TryGet(name, out _) ? Bool(name) : null;

    public int Int(string name, int fallback, int min, int max)
    {
        if (!TryGet(name, out var v)) return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var i) || i < min || i > max)
            throw Bad(name, $"a whole number from {min} to {max}");
        return i;
    }

    public int? OptionalInt(string name, int min, int max) => TryGet(name, out _) ? Int(name, 0, min, max) : null;

    public long Long(string name, long fallback, long min, long max)
    {
        if (!TryGet(name, out var v)) return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var i) || i < min || i > max)
            throw Bad(name, $"a whole number from {min} to {max}");
        return i;
    }

    public string? OptionalString(string name, int maxLength)
    {
        if (!TryGet(name, out var v)) return null;
        if (v.ValueKind != JsonValueKind.String)
            throw Bad(name, "a string");
        var s = v.GetString()!;
        if (s.Length > maxLength)
            throw Bad(name, $"at most {maxLength} characters");
        return s;
    }

    public string RequiredString(string name, int maxLength)
    {
        var s = OptionalString(name, maxLength);
        if (string.IsNullOrWhiteSpace(s))
            throw new ArgumentException($"{_kind} requires '{name}'.");
        return s;
    }

    /// <summary>One of <paramref name="allowed"/> (ordinal), or <paramref name="fallback"/> when absent (null fallback = required).</summary>
    public string Choice(string name, IReadOnlyList<string> allowed, string? fallback = null)
    {
        var s = OptionalString(name, 64);
        if (s is null)
            return fallback ?? throw new ArgumentException($"{_kind} requires '{name}'.");
        if (!allowed.Contains(s, StringComparer.Ordinal))
            throw Bad(name, "one of " + string.Join(", ", allowed));
        return s;
    }

    public string? OptionalChoice(string name, IReadOnlyList<string> allowed) =>
        TryGet(name, out _) ? Choice(name, allowed) : null;

    /// <summary>A set drawn from <paramref name="allowed"/>; absent means all of them.</summary>
    public IReadOnlySet<string> ChoiceSet(string name, IReadOnlyList<string> allowed)
    {
        if (!TryGet(name, out var v))
            return new HashSet<string>(allowed, StringComparer.Ordinal);
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > allowed.Count * 2)
            throw Bad(name, "an array");
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !allowed.Contains(item.GetString()!, StringComparer.Ordinal))
                throw Bad(name, "an array of " + string.Join(", ", allowed));
            set.Add(item.GetString()!);
        }
        return set;
    }

    /// <summary>
    /// An array of 1..<paramref name="max"/> distinct non-blank strings of at most
    /// <paramref name="maxLength"/> characters, or null when absent.
    /// </summary>
    public IReadOnlyList<string>? OptionalStringList(string name, int max, int maxLength)
    {
        if (!TryGet(name, out var v)) return null;
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() is 0 || v.GetArrayLength() > max)
            throw Bad(name, $"an array of 1 to {max} names");
        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()) || item.GetString()!.Length > maxLength)
                throw Bad(name, $"an array of names of at most {maxLength} characters");
            if (list.Contains(item.GetString()!, StringComparer.Ordinal))
                throw Bad(name, "an array of distinct names");
            list.Add(item.GetString()!);
        }
        return list;
    }

    /// <summary>
    /// An array of up to <paramref name="max"/> distinct non-blank strings of at most
    /// <paramref name="maxLength"/> characters; absent or empty is an empty list.
    /// </summary>
    public IReadOnlyList<string> StringList(string name, int max, int maxLength)
    {
        if (!TryGet(name, out var v)) return [];
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > max)
            throw Bad(name, $"an array of at most {max} names");
        return v.GetArrayLength() == 0 ? [] : OptionalStringList(name, max, maxLength)!;
    }

    /// <summary>A set drawn from <paramref name="allowed"/>; absent means none of them (unlike <see cref="ChoiceSet"/>).</summary>
    public IReadOnlySet<string> ChoiceSetOrEmpty(string name, IReadOnlyList<string> allowed) =>
        TryGet(name, out _) ? ChoiceSet(name, allowed) : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>An array of up to <paramref name="max"/> objects, each strictly read by <paramref name="read"/>; absent is empty.</summary>
    public IReadOnlyList<T> ObjectList<T>(string name, int max, Func<DbaPayload, T> read)
    {
        if (!TryGet(name, out var v)) return [];
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > max)
            throw Bad(name, $"an array of at most {max} objects");
        var list = new List<T>();
        var i = 0;
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw Bad(name, "an array of objects");
            var inner = new DbaPayload($"{_kind}.{name}[{i++}]", item);
            list.Add(read(inner));
            inner.End();
        }
        return list;
    }

    /// <summary>A <c>{ kind, id }</c> node ref, shape-checked only: the codec parses the id against the session's engine.</summary>
    public DbaNodeRef? OptionalNode(string name)
    {
        if (!TryGet(name, out var v)) return null;
        return ReadNode(name, v);
    }

    public DbaNodeRef RequiredNode(string name) =>
        OptionalNode(name) ?? throw new ArgumentException($"{_kind} requires '{name}'.");

    /// <summary>A node ref or an array of 1..<paramref name="max"/> of them.</summary>
    public IReadOnlyList<DbaNodeRef> NodeList(string name, int max)
    {
        if (!TryGet(name, out var v))
            throw new ArgumentException($"{_kind} requires '{name}'.");
        if (v.ValueKind == JsonValueKind.Object)
            return [ReadNode(name, v)];
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() is 0 || v.GetArrayLength() > max)
            throw Bad(name, $"a node or an array of 1 to {max} nodes");
        return v.EnumerateArray().Select(e => ReadNode(name, e)).ToArray();
    }

    private DbaNodeRef ReadNode(string name, JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.Object)
            throw Bad(name, "a node reference");
        string? kind = null, id = null;
        foreach (var p in v.EnumerateObject())
        {
            switch (p.Name)
            {
                case "kind" when p.Value.ValueKind == JsonValueKind.String: kind = p.Value.GetString(); break;
                case "id" when p.Value.ValueKind == JsonValueKind.String: id = p.Value.GetString(); break;
                default: throw Bad(name, "a node reference");
            }
        }
        if (kind is null || id is null || !DbaNodeKinds.All.Contains(kind) || id.Length > Safety.DbaNodeRefCodec.MaxIdLength)
            throw Bad(name, "a node reference");
        return new DbaNodeRef(kind, id);
    }

    /// <summary>A nested object, strictly read by <paramref name="read"/>; absent gives <c>{}</c>.</summary>
    public T Object<T>(string name, Func<DbaPayload, T> read)
    {
        TryGet(name, out var v);
        if (v.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw Bad(name, "an object");
        var inner = new DbaPayload($"{_kind}.{name}", v);
        var result = read(inner);
        inner.End();
        return result;
    }

    /// <summary>Refuses any property this parse did not read. Call last.</summary>
    public void End()
    {
        if (_root.ValueKind != JsonValueKind.Object) return;
        foreach (var p in _root.EnumerateObject())
        {
            if (!_seen.Contains(p.Name))
                throw new ArgumentException($"{_kind}: unknown property in the payload.");
        }
    }

    // ---- one parser per kind -------------------------------------------------------------

    public static DbaCapabilitiesRequest Capabilities(JsonElement payload) =>
        Read("dba-capabilities", payload, p => new DbaCapabilitiesRequest(p.Bool("refresh")));

    public static DbaTreeChildrenRequest TreeChildren(JsonElement payload) =>
        Read("dba-tree-children", payload, p => new DbaTreeChildrenRequest(
            p.OptionalNode("parent"),
            p.Int("offset", 0, 0, int.MaxValue),
            p.Int("limit", DbaTreeChildrenRequest.DefaultLimit, 1, DbaTreeChildrenRequest.MaxLimit)));

    public static DbaNodeRequest Node(string kind, JsonElement payload) =>
        Read(kind, payload, p => new DbaNodeRequest(p.RequiredNode("node")));

    public static DbaSpaceRequest Space(JsonElement payload) =>
        Read("dba-space", payload, p => new DbaSpaceRequest(p.OptionalNode("root"), p.Int("depth", 2, 1, 4)));

    public static DbaIndexHealthRequest IndexHealth(JsonElement payload) =>
        Read("dba-index-health", payload, p => new DbaIndexHealthRequest(
            p.OptionalNode("scope"),
            p.Choice("mode", ["quick", "sampled", "detailed"], "quick") switch
            {
                "sampled" => DbaScanMode.Sampled,
                "detailed" => DbaScanMode.Detailed,
                _ => DbaScanMode.Quick,
            },
            p.ChoiceSet("include", DbaIndexHealthRequest.Parts)));

    public static DbaTopQueriesRequest TopQueries(JsonElement payload) =>
        Read("dba-top-queries", payload, p => new DbaTopQueriesRequest(
            p.Choice("source", DbaTopQueriesRequest.Sources),
            p.Choice("orderBy", DbaTopQueriesRequest.Orders, "cpu"),
            p.Bool("perExecution"),
            p.OptionalChoice("window", DbaTopQueriesRequest.Windows),
            p.Int("limit", DbaTopQueriesRequest.DefaultLimit, 1, DbaTopQueriesRequest.MaxLimit),
            p.OptionalString("recordingId", 64)));

    public static DbaQueryDetailRequest QueryDetail(JsonElement payload) =>
        Read("dba-query-detail", payload, p => new DbaQueryDetailRequest(p.RequiredString("queryRef", 512)));

    /// <summary>The longest statement dba-plan accepts (1 MiB of text).</summary>
    public const int MaxStatementLength = 1 << 20;

    public static DbaPlanRequest Plan(JsonElement payload) =>
        Read("dba-plan", payload, p =>
        {
            var planRef = p.OptionalString("planRef", 512);
            var statement = p.OptionalString("statement", MaxStatementLength);
            var mode = p.OptionalChoice("mode", ["estimated", "actual"]);
            var confirm = p.Bool("confirmExecute");
            if ((planRef is null) == string.IsNullOrWhiteSpace(statement))
                throw new ArgumentException("dba-plan requires either 'planRef' or 'statement'.");
            if (planRef is not null && (mode is not null || confirm))
                throw new ArgumentException("dba-plan: 'mode' and 'confirmExecute' go with 'statement' only.");
            return new DbaPlanRequest(planRef, statement, mode == "actual", confirm);
        });

    public static DbaRecordingStartRequest RecordingStart(JsonElement payload) =>
        Read("dba-recording-start", payload, p => new DbaRecordingStartRequest(
            p.Int("minDurationMs", 0, 0, 60_000),
            p.Choice("databaseScope", ["current", "all"], "current") == "all",
            p.Bool("includeServer", true),
            p.Bool("includeOwn", true),
            p.Int("sampleIntervalMs", DbaRecordingStartRequest.DefaultSampleIntervalMs, 100, 2000)));

    public static DbaRecordingPollRequest RecordingPoll(JsonElement payload) =>
        Read("dba-recording-poll", payload, p => new DbaRecordingPollRequest(
            p.RequiredString("recordingId", 64),
            p.Long("afterSeq", 0, 0, long.MaxValue),
            p.Int("max", DbaRecordingPollRequest.DefaultMax, 1, DbaRecordingPollRequest.MaxMax)));

    public static DbaRecordingIdRequest RecordingId(string kind, JsonElement payload) =>
        Read(kind, payload, p => new DbaRecordingIdRequest(p.RequiredString("recordingId", 64)));

    public static void Empty(string kind, JsonElement payload) => Read(kind, payload, _ => 0);

    public static DbaMonitorRequest Monitor(JsonElement payload) =>
        Read("dba-monitor-snapshot", payload, p => new DbaMonitorRequest(p.ChoiceSet("include", DbaMonitorRequest.Parts)));

    public static DbaIndexSuggestionsRequest IndexSuggestions(JsonElement payload) =>
        Read("dba-index-suggestions", payload, p => new DbaIndexSuggestionsRequest(
            p.Int("level", 1, 1, 3),
            p.OptionalNode("scope"),
            p.OptionalString("recordingId", 64),
            p.Bool("topQueries"),
            p.OptionalBool("readMostly")));

    public static DbaDdlPreviewRequest DdlPreview(JsonElement payload) =>
        Read("dba-ddl-preview", payload, p =>
        {
            var action = p.Choice("action", DbaDdlPreviewRequest.Actions);
            // A session action names its session in options.sessionId, not a catalog node.
            IReadOnlyList<DbaNodeRef> targets = BifrostQL.Dba.Monitor.DbaSessionActions.Owns(action) ? [] : p.NodeList("target", 100);
            var request = new DbaDdlPreviewRequest(
                action,
                targets,
                p.OptionalString("suggestionId", 128),
                p.Object("options", o => new DbaDdlOptions(
                    o.OptionalBool("online"),
                    o.OptionalInt("fillFactor", 50, 100),
                    o.OptionalChoice("compression", ["none", "row", "page"]),
                    o.OptionalBool("concurrently"),
                    o.OptionalInt("sessionId", 1, int.MaxValue))));
            if (BifrostQL.Dba.Monitor.DbaSessionActions.Owns(action) && request.Options.SessionId is null)
                throw new ArgumentException(BifrostQL.Dba.Monitor.DbaSessionActions.MissingSessionMessage);
            return request;
        });

    public static DbaDdlApplyRequest DdlApply(JsonElement payload) =>
        Read("dba-ddl-apply", payload, p =>
        {
            var token = p.RequiredString("previewToken", 128);
            if (!p.Bool("confirm"))
                throw new ArgumentException("dba-ddl-apply requires 'confirm': true.");
            return new DbaDdlApplyRequest(token);
        });

    // ---- data tools (slice G) ---------------------------------------------------------------

    /// <summary>The longest schema, table or column name a data-tools payload may carry.</summary>
    public const int MaxNameLength = 256;

    public static DbaColumnSearchRequest ColumnSearch(JsonElement payload) =>
        Read("dba-column-search", payload, p =>
        {
            var term = p.RequiredString("term", DbaColumnSearchRequest.MaxTermLength);
            var match = p.Choice("match", DbaColumnSearchRequest.Matches, "contains");
            var families = p.TryGet("typeFamilies", out _)
                ? p.ChoiceSet("typeFamilies", DbaColumnSearchRequest.Families)
                : new HashSet<string>(StringComparer.Ordinal);
            var schema = p.Object("scope", s => s.OptionalString("schema", MaxNameLength));
            return new DbaColumnSearchRequest(term, match, families, schema, p.Bool("includeHidden", true),
                p.Int("limit", DbaColumnSearchRequest.DefaultLimit, 1, DbaColumnSearchRequest.MaxLimit));
        });

    /// <summary>
    /// The whole-database search: clauses of terms (every text 1..128 characters, one of the
    /// closed fields and modes) and the scope lists. A search with no clause and no scope is refused:
    /// it would list the whole catalog.
    /// </summary>
    public static DbaSearchRequest Search(JsonElement payload) =>
        Read("dba-search", payload, p =>
        {
            var clauses = p.ObjectList("clauses", DbaSearchRequest.MaxClauses, c => new DbaSearchClause(
                c.Bool("negated"),
                c.ObjectList("anyOf", DbaSearchRequest.MaxAtoms, a => new DbaSearchAtom(
                    a.Choice("field", DbaSearchRequest.Fields, "any"),
                    a.RequiredString("text", DbaSearchRequest.MaxTextLength),
                    a.Choice("mode", DbaSearchRequest.Modes, "contains")))));
            if (clauses.Any(c => c.AnyOf.Count == 0))
                throw new ArgumentException("dba-search: 'clauses' must each hold at least one term.");
            var request = new DbaSearchRequest(
                clauses,
                p.ChoiceSetOrEmpty("kinds", DbaSearchRequest.AllKinds),
                p.ChoiceSetOrEmpty("excludeKinds", DbaSearchRequest.AllKinds),
                p.StringList("schemas", DbaSearchRequest.MaxScopes, MaxNameLength),
                p.StringList("excludeSchemas", DbaSearchRequest.MaxScopes, MaxNameLength),
                p.StringList("tables", DbaSearchRequest.MaxScopes, MaxNameLength * 2 + 1),
                p.StringList("excludeTables", DbaSearchRequest.MaxScopes, MaxNameLength * 2 + 1),
                p.StringList("types", DbaSearchRequest.MaxScopes, MaxNameLength),
                p.StringList("excludeTypes", DbaSearchRequest.MaxScopes, MaxNameLength),
                p.Bool("content", true),
                p.Bool("includeHidden", true),
                p.Int("limit", DbaSearchRequest.DefaultLimit, 1, DbaSearchRequest.MaxLimit));
            if (request.Clauses.Count == 0 && request.Kinds.Count == 0 && request.Schemas.Count == 0
                && request.Tables.Count == 0 && request.Types.Count == 0)
                throw new ArgumentException("dba-search requires a term or a scope.");
            return request;
        });

    public static DbaViewDiffRequest ViewDiff(JsonElement payload) =>
        Read("dba-view-diff", payload, p => new DbaViewDiffRequest(
            p.RequiredString("schema", MaxNameLength),
            p.RequiredString("table", MaxNameLength),
            p.OptionalString("profile", MaxNameLength),
            p.Int("limit", DbaViewDiffRequest.DefaultLimit, 1, DbaViewDiffRequest.MaxLimit),
            p.Int("offset", 0, 0, 10_000_000)));

    public static DbaFindOrphansRequest FindOrphans(JsonElement payload) =>
        Read("dba-find-orphans", payload, p => new DbaFindOrphansRequest(
            p.RequiredString("schema", MaxNameLength),
            p.OptionalString("table", MaxNameLength),
            p.Choice("include", DbaFindOrphansRequest.Includes, "both"),
            p.Bool("includeEnforced"),
            p.Int("limit", DbaFindOrphansRequest.DefaultLimit, 1, DbaFindOrphansRequest.MaxLimit)));

    public static DbaFindDuplicatesRequest FindDuplicates(JsonElement payload) =>
        Read("dba-find-duplicates", payload, p => new DbaFindDuplicatesRequest(
            p.RequiredString("schema", MaxNameLength),
            p.RequiredString("table", MaxNameLength),
            p.OptionalStringList("columns", DbaFindDuplicatesRequest.MaxColumns, MaxNameLength)
                ?? throw new ArgumentException("dba-find-duplicates requires 'columns'."),
            p.Bool("nullsEqual"),
            p.Int("limit", DbaFindDuplicatesRequest.DefaultLimit, 1, DbaFindDuplicatesRequest.MaxLimit)));

    public static DbaProfileColumnsRequest ProfileColumns(JsonElement payload) =>
        Read("dba-profile-columns", payload, p => new DbaProfileColumnsRequest(
            p.RequiredString("schema", MaxNameLength),
            p.RequiredString("table", MaxNameLength),
            p.OptionalStringList("columns", DbaProfileColumnsRequest.MaxLimit, MaxNameLength),
            p.Choice("sample", DbaProfileColumnsRequest.Samples, "auto"),
            p.Int("limit", DbaProfileColumnsRequest.DefaultLimit, 1, DbaProfileColumnsRequest.MaxLimit)));

    private static T Read<T>(string kind, JsonElement payload, Func<DbaPayload, T> read)
    {
        var p = Open(kind, payload);
        var result = read(p);
        p.End();
        return result;
    }
}
