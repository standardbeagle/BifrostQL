using System.Security.Cryptography;
using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;

namespace BifrostQL.Core.Auth;

/// <summary>
/// The caller of a link: a request with no sign-in, which may read an object marked
/// <c>link-read</c> by its link value and nothing else that a signed-in caller would need.
/// Only the server puts one in a user context (<see cref="LinkRead.MarkCaller"/>): it is an
/// object no claim can carry, so a principal cannot claim to be a link caller.
/// </summary>
public sealed class LinkCaller
{
    internal LinkCaller(bool strict) => Strict = strict;

    /// <summary>
    /// True when the login gate let this request through only because it may be a link read
    /// (auth is on and the caller has not signed in). Such a caller reaches link-read objects
    /// and nothing else. False when auth is off: every caller is anonymous there, so the
    /// link rules bind the link-read objects but leave every other object as auth-off leaves it.
    /// </summary>
    public bool Strict { get; }
}

/// <summary>
/// The one definition of a link read (<c>link-read</c>, <c>link-paths</c>): which objects are
/// link objects, what a link caller's request must look like, how its value is matched and which
/// paths the login gate opens for a link's page. Model load, the read funnel
/// (<see cref="FilterTransformersWrap.GetCombinedFilter"/>), the read resolver's exact-match check,
/// the file download and the server's login gate all call these functions, so they cannot drift.
/// <para>
/// Built to be extended by link writes (a link that may take a named state transition): the
/// caller marker, the value rule (<see cref="MinimumValueLength"/>, <see cref="ValueFromFilter"/>)
/// and the match (<see cref="ValueMatches"/>) are not read-specific.
/// </para>
/// </summary>
public static class LinkRead
{
    /// <summary>The shortest link value a request may present. A shorter one is refused, so a
    /// guessable column cannot usefully be marked <c>link-read</c>.</summary>
    public const int MinimumValueLength = 32;

    /// <summary>The user-context key the server stamps a <see cref="LinkCaller"/> under.</summary>
    public const string UserContextKey = "bifrost.link-caller";

    /// <summary>
    /// The one refusal text for every link request that is not a link read. It names nothing:
    /// no object, column or value, so a refusal tells a guesser nothing a miss would not.
    /// </summary>
    public const string RefusedMessage = "This request is not permitted without sign-in.";

    private static readonly PolicyEvaluator Evaluator = new();

    /// <summary>The alias of the column the read resolver adds to re-check the link value.</summary>
    internal const string CheckAlias = "bifrost_link_check";

    /// <summary>Stamps the caller as a link caller, replacing whatever the key held.</summary>
    public static void MarkCaller(IDictionary<string, object?> userContext, bool strict)
    {
        ArgumentNullException.ThrowIfNull(userContext);
        userContext[UserContextKey] = new LinkCaller(strict);
    }

    /// <summary>The link caller this context carries, or null for any other caller.</summary>
    public static LinkCaller? CallerOf(IDictionary<string, object?>? userContext)
        => userContext is not null && userContext.TryGetValue(UserContextKey, out var value)
            ? value as LinkCaller
            : null;

    /// <summary>The refusal every link rule throws: an access denial with <see cref="RefusedMessage"/>.</summary>
    public static LinkReadRefusedException Refused() => new();

    /// <summary>
    /// The column <paramref name="table"/>'s <c>link-read</c> names, or null when the table is
    /// not a link object. Throws <see cref="InvalidOperationException"/> when the key names no
    /// string column, or sits on an object that is tenant- or auto-filtered: model load reports
    /// it, and a read never runs on such a model.
    /// </summary>
    public static ColumnDto? ColumnFor(IDbTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var name = table.GetMetadataValue(MetadataKeys.Security.LinkRead)?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;
        if (!table.ColumnLookup.TryGetValue(name, out var column))
            throw new InvalidOperationException($"'{MetadataKeys.Security.LinkRead}' names column '{name}', which the object does not have.");
        if (!DeclaredTypeFacts.IsCharacterType(column.DataType))
            throw new InvalidOperationException(
                $"'{MetadataKeys.Security.LinkRead}' names column '{name}' of type '{column.DataType}'; a link column must be a string.");
        if (!string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Security.TenantFilter)))
            throw new InvalidOperationException(
                $"'{MetadataKeys.Security.LinkRead}' is not allowed on a tenant-filtered object: a link reader has no tenant. Mark a view that exposes only what the link should show.");
        if (!string.IsNullOrWhiteSpace(table.GetMetadataValue(MetadataKeys.Security.AutoFilter)))
            throw new InvalidOperationException(
                $"'{MetadataKeys.Security.LinkRead}' is not allowed on an auto-filtered object: a link reader has no claims.");
        return column;
    }

    /// <summary>Whether any object of <paramref name="model"/> is a link object.</summary>
    public static bool HasLinkObjects(IDbModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return model.Tables.Any(t => !string.IsNullOrWhiteSpace(t.GetMetadataValue(MetadataKeys.Security.LinkRead)));
    }

    /// <summary>
    /// The model's <c>link-paths</c> prefixes, normalized, or none. Throws
    /// <see cref="InvalidOperationException"/> for a prefix that does not start and end with
    /// <c>/</c>, is <c>/</c> alone, or holds a dot segment, a backslash, a percent sign, a query or
    /// a fragment.
    /// </summary>
    public static IReadOnlyList<string> ParsePaths(IDbModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var raw = model.GetMetadataValue(MetadataKeys.Security.LinkPaths);
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();
        var paths = new List<string>();
        foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Length < 3 || entry[0] != '/' || entry[^1] != '/')
                throw new InvalidOperationException(
                    $"'{entry}' is not a path prefix: each starts and ends with '/' and names at least one segment, as in '/i/'.");
            if (entry.Contains("//", StringComparison.Ordinal) || entry.Contains("/./", StringComparison.Ordinal)
                || entry.Contains("/../", StringComparison.Ordinal) || entry.IndexOfAny(new[] { '\\', '%', '?', '#', ' ' }) >= 0)
                throw new InvalidOperationException(
                    $"'{entry}' is not a plain path prefix: it may not hold an empty or dot segment, '\\', '%', '?', '#' or a space.");
            paths.Add(entry);
        }
        return paths;
    }

    /// <summary>
    /// Refuses a <c>link-paths</c> prefix that is the endpoint's own path or lies under it: the
    /// login gate never opens those as pages, so the prefix would do nothing without a word. Asked
    /// where the endpoint's path is known, after the model's own rules passed.
    /// </summary>
    internal static void RequirePathsOutside(IDbModel model, string endpointPath)
    {
        foreach (var prefix in ParsePaths(model))
        {
            if (IsAtOrUnder(prefix, endpointPath))
                throw new ModelConfigValidationException(
                    "Invalid BifrostQL metadata configuration:" + Environment.NewLine +
                    $"  :root [{MetadataKeys.Security.LinkPaths}]: '{prefix}' is the GraphQL endpoint '{endpointPath}' or a path " +
                    "under it, which a link page never opens; name the pages' own prefix, as in '/i/'.");
        }
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or lies under it, compared as <see cref="IsUnderPrefix"/> does.</summary>
    internal static bool IsAtOrUnder(string path, string root)
    {
        var trimmed = root.TrimEnd('/');
        return path.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
            && (path.Length == trimmed.Length || path[trimmed.Length] == '/');
    }

    /// <summary>
    /// Whether <paramref name="path"/> lies under one of <paramref name="prefixes"/>, compared
    /// case-insensitively (as ASP.NET Core routes).
    /// </summary>
    public static bool IsUnderPrefix(string? path, IReadOnlyList<string> prefixes)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        foreach (var prefix in prefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The link rules for one read of <paramref name="table"/>, at the read funnel every surface
    /// shares. Returns true when the rules decided the read: <paramref name="scope"/> is then the
    /// link-value filter, and only transformers that do not bind an identity
    /// (<see cref="BindsIdentity"/>) are ANDed to it. Returns false when the ordinary transformers decide. Throws
    /// <see cref="Refused"/> when the read is not allowed.
    /// <list type="bullet">
    /// <item>A strict link caller reaches link objects only.</item>
    /// <item>A link object read by a link caller must be a top-level read whose own filter is an
    /// exact link value (<see cref="ValueFromFilter"/>).</item>
    /// <item>A link object read by anyone else is decided by its own policy lines: only a
    /// <c>policy-actions</c> that lists <c>read</c> opens it, to the grants it names. An object
    /// with none, or with lines that list no actions, is refused to every signed-in caller, the
    /// admin role included and under <c>policy-default: deny</c> too.</item>
    /// </list>
    /// </summary>
    public static bool TryScope(IDbTable table, QueryTransformContext context, out TableFilter? scope)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(context);
        scope = null;
        var column = ColumnFor(table);
        var caller = CallerOf(context.UserContext);
        if (column is null)
        {
            if (caller is { Strict: true })
                throw Refused();
            return false;
        }

        if (caller is null)
        {
            // Decided here, not left to the policy transformer, so a profile or host that
            // composes no policy module still refuses it. A link object's policy is closed
            // until its own policy-actions lists read, for the admin role too (X-26).
            var identity = PolicyIdentity.FromUserContext(context.UserContext);
            if (Evaluator.CanAct(PolicyConfigCollector.FromTable(table), PolicyAction.Read, identity).Allowed)
                return false;
            throw new BifrostExecutionError("Access denied by authorization policy.")
            { ErrorCode = BifrostExecutionError.AccessDeniedCode };
        }

        if (context.IsNestedQuery || context.QueryType is QueryType.Join or QueryType.Aggregate)
            throw Refused();
        var value = ValueFromFilter(context.Filter, table, column);
        scope = TableFilterFactory.Equals(table, column.ColumnName, value);
        return true;
    }

    /// <summary>
    /// Whether <paramref name="transformer"/> scopes rows by the caller's identity (tenant,
    /// auto-filter claims, policy). Those do not apply to a link read: the caller has none, and
    /// the object is refused at model load when it carries a tenant or auto filter. Every other
    /// transformer (soft-delete, a host's own row filter) still narrows a link read.
    /// </summary>
    public static bool BindsIdentity(IFilterTransformer transformer)
        => transformer is TenantFilterTransformer or AutoFilterTransformer or PolicyFilterTransformer;

    /// <summary>
    /// <paramref name="context"/> without the request's own module arguments for
    /// <paramref name="table"/> (the table-scoped keys <c>ModuleApiRegistry.ScopedKey</c> writes,
    /// such as <c>_includeDeleted</c>), so a link caller cannot use them to widen a link read.
    /// </summary>
    public static QueryTransformContext WithoutRequestArguments(IDbTable table, QueryTransformContext context)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(context);
        var suffix = $":{table.TableSchema}.{table.DbName}";
        var userContext = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in context.UserContext)
        {
            if (!key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                userContext[key] = value;
        }
        return new QueryTransformContext
        {
            Model = context.Model,
            UserContext = userContext,
            QueryType = context.QueryType,
            Path = context.Path,
            IsNestedQuery = context.IsNestedQuery,
            Filter = context.Filter,
        };
    }

    /// <summary>
    /// The link value a link caller's filter presents for <paramref name="table"/>, or a
    /// <see cref="Refused"/> throw. The filter must hold exactly one predicate on the link column,
    /// an <c>_eq</c> with a string of at least <see cref="MinimumValueLength"/> characters, joined
    /// to the rest only by AND. Other predicates must be plain predicates on the object's own
    /// columns: no <c>or</c>, no relationship, no full-text search, no second predicate on the
    /// link column.
    /// </summary>
    public static string ValueFromFilter(TableFilter? filter, IDbTable table, ColumnDto column)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(column);
        if (filter is null)
            throw Refused();
        string? value = null;
        var linkPredicates = 0;
        foreach (var leaf in Leaves(filter))
        {
            var target = table.GraphQlLookup.TryGetValue(leaf.ColumnName, out var byGraphQl) ? byGraphQl
                : table.ColumnLookup.TryGetValue(leaf.ColumnName, out var byDb) ? byDb
                : throw Refused();
            if (!ReferenceEquals(target, column)
                && !string.Equals(target.ColumnName, column.ColumnName, StringComparison.OrdinalIgnoreCase))
                continue;
            linkPredicates++;
            if (leaf.Next!.RelationName != FilterOperators.Eq || leaf.Next.Value is not string text
                || text.Length < MinimumValueLength)
                throw Refused();
            value = text;
        }
        if (linkPredicates != 1 || value is null)
            throw Refused();
        return value;
    }

    private static IEnumerable<TableFilter> Leaves(TableFilter filter)
    {
        switch (filter.FilterType)
        {
            case FilterType.And when filter.Next is null && filter.Or.Count == 0:
                foreach (var child in filter.And)
                foreach (var leaf in Leaves(child))
                    yield return leaf;
                yield break;
            case FilterType.Join when filter.IsLeafColumnPredicate:
                yield return filter;
                yield break;
            default:
                // or, a relationship traversal, _search, a bare operator: not a link read.
                throw Refused();
        }
    }

    /// <summary>
    /// Whether <paramref name="stored"/> is exactly <paramref name="presented"/>, compared in
    /// constant time. Both are hashed (SHA-256 over UTF-8) and the digests compared with
    /// <c>CryptographicOperations.FixedTimeEquals</c>, so the time taken depends on
    /// neither value's content or length. A database's own <c>=</c> may also match values that
    /// differ in case or trailing spaces under its collation; this comparison does not.
    /// </summary>
    public static bool ValueMatches(string presented, object? stored)
    {
        ArgumentNullException.ThrowIfNull(presented);
        var storedText = stored switch
        {
            string text => text,
            char[] chars => new string(chars),
            _ => null,
        };
        Span<byte> left = stackalloc byte[32];
        Span<byte> right = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(presented), left);
        SHA256.HashData(Encoding.UTF8.GetBytes(storedText ?? string.Empty), right);
        return CryptographicOperations.FixedTimeEquals(left, right) && storedText is not null;
    }
}

/// <summary>
/// A link caller's request that is not a link read (<see cref="LinkRead.Refused"/>). An access
/// denial carrying the constant <see cref="LinkRead.RefusedMessage"/>; the server answers it 401.
/// </summary>
public sealed class LinkReadRefusedException : BifrostExecutionError
{
    internal LinkReadRefusedException() : base(LinkRead.RefusedMessage)
    {
        ErrorCode = AccessDeniedCode;
    }
}
