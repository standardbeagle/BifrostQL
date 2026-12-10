using System.Buffers.Text;
using System.Globalization;
using System.Text;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Logging;

namespace BifrostQL.Dba.Queries;

/// <summary>
/// The opaque, server-issued <c>queryRef</c> / <c>planRef</c> of the Queries view (spec 3.4):
/// <c>&lt;kind&gt;:&lt;base64url part&gt;:…</c>. Parsing is strict (a known kind, the exact part count,
/// base64url only, a length cap), and every use re-reads the server's statistics with the decoded
/// values as parameters; nothing from a ref is ever put into SQL text.
/// </summary>
public static class QueryRef
{
    public const int MaxLength = 1024;
    public const string InvalidMessage = "This query reference is not valid. Refresh the list.";
    public const string GoneMessage = "This query is no longer in the server's statistics. Refresh the list.";

    // SQL Server plan cache statement (plan_handle hex, start offset, end offset) and its plan.
    public const string MsCache = "mc";
    public const string MsCachePlan = "mcp";
    // SQL Server Query Store query id / plan id.
    public const string MsStore = "mq";
    public const string MsStorePlan = "mqp";
    // pg_stat_statements (queryid, dbid, userid) and its generic plan.
    public const string PgStatement = "pq";
    public const string PgGenericPlan = "pqp";
    // MySQL digest (schema or empty, digest) and the plan of its sample text.
    public const string MyDigest = "md";
    public const string MyDigestPlan = "mdp";
    // A recording's statement family (recording id or empty, fingerprint) and its estimated plan.
    public const string Recorded = "rq";
    public const string RecordedPlan = "rqp";

    private static readonly Dictionary<string, int> Parts = new(StringComparer.Ordinal)
    {
        [MsCache] = 3, [MsCachePlan] = 3, [MsStore] = 1, [MsStorePlan] = 1,
        [PgStatement] = 3, [PgGenericPlan] = 3, [MyDigest] = 2, [MyDigestPlan] = 2,
        [Recorded] = 2, [RecordedPlan] = 2,
    };

    public static string Make(string kind, params string[] parts)
    {
        if (!Parts.TryGetValue(kind, out var count) || count != parts.Length)
            throw new InvalidOperationException("Unknown query ref shape: " + kind);
        var sb = new StringBuilder(kind);
        foreach (var p in parts)
            sb.Append(':').Append(Base64Url.EncodeToString(Encoding.UTF8.GetBytes(p)));
        return sb.ToString();
    }

    /// <summary>The kind of a ref, or an ArgumentException (a client-caused 400) when it is not one.</summary>
    public static string KindOf(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxLength)
            throw new ArgumentException(InvalidMessage);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var kind = colon < 0 ? text : text[..colon];
        if (!Parts.ContainsKey(kind))
            throw new ArgumentException(InvalidMessage);
        return kind;
    }

    /// <summary>The decoded parts of <paramref name="text"/>, which must be a <paramref name="kind"/> ref.</summary>
    public static string[] Parse(string text, string kind)
    {
        if (KindOf(text) != kind)
            throw new ArgumentException(InvalidMessage);
        var pieces = text.Split(':');
        if (pieces.Length != Parts[kind] + 1)
            throw new ArgumentException(InvalidMessage);
        var parts = new string[pieces.Length - 1];
        for (var i = 1; i < pieces.Length; i++)
        {
            var piece = pieces[i];
            foreach (var c in piece)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    throw new ArgumentException(InvalidMessage);
            }
            try
            {
                parts[i - 1] = new UTF8Encoding(false, true).GetString(Base64Url.DecodeFromChars(piece));
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
                throw new ArgumentException(InvalidMessage);
            }
        }
        return parts;
    }

    public static long Long(string part) =>
        long.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : throw new ArgumentException(InvalidMessage);

    public static int Int(string part) =>
        int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : throw new ArgumentException(InvalidMessage);

    public static byte[] Hex(string part, int maxBytes = 64)
    {
        if (part.Length == 0 || part.Length > maxBytes * 2 || part.Length % 2 != 0)
            throw new ArgumentException(InvalidMessage);
        try
        {
            return Convert.FromHexString(part);
        }
        catch (FormatException)
        {
            throw new ArgumentException(InvalidMessage);
        }
    }

    /// <summary>The refusal for a ref whose row has left the statistics (the cache was evicted or reset).</summary>
    public static Exception Gone(string text, string site) =>
        BifrostErrorSink.LookupMiss(GoneMessage, "dba-queries: no statistics row for " + LogText.Escape(text) + ".", site);
}
