using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using GraphQL.Transport;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// Root-cause guard for #89: the binary WebSocket (<c>/bifrost-ws</c>) is an alternate wire for the
/// GraphQL HTTP surface, so every request feature the GraphQL HTTP path honours must be carried by
/// the binary envelope, read once from the upgrade request, or recorded here as not honoured on
/// HTTP either. The <c>Idempotency-Key</c> header and the body's <c>operationName</c> were HTTP-only
/// and the binary wire dropped both without a word; this test makes the next HTTP-only feature fail
/// here until someone decides how binary carries it.
///
/// <para>The features are found, not listed by hand: the members of GraphQL.NET's
/// <see cref="GraphQLRequest"/> (the HTTP body), and every request header, query-string and cookie
/// read in BifrostQL.Server source outside the other front doors' own folders and files. A new read
/// anywhere on the GraphQL path is a new key the table below must name.</para>
/// </summary>
public sealed class BinaryTransportParityGuardTests
{
    private enum Carriage
    {
        /// <summary>A <see cref="BifrostMessage"/> field per request; Detail names the property.</summary>
        EnvelopeField,

        /// <summary>
        /// Read from the WebSocket upgrade request and applied to every message on the socket
        /// (the message contexts copy its headers, query string and principal); Detail says why
        /// one value per connection is right.
        /// </summary>
        ConnectionScoped,

        /// <summary>Not honoured on the HTTP path either; Detail says where HTTP drops it.</summary>
        NotHonoured,
    }

    private sealed record Disposition(Carriage How, string Detail);

    /// <summary>How the binary wire carries each request feature the GraphQL HTTP path reads.</summary>
    private static readonly Dictionary<string, Disposition> Features = new(StringComparer.OrdinalIgnoreCase)
    {
        ["body:Query"] = new(Carriage.EnvelopeField, nameof(BifrostMessage.Query)),
        ["body:Variables"] = new(Carriage.EnvelopeField, nameof(BifrostMessage.VariablesJson)),
        ["body:OperationName"] = new(Carriage.EnvelopeField, nameof(BifrostMessage.OperationName)),
        ["body:Extensions"] = new(Carriage.NotHonoured,
            "BifrostDocumentExecutor replaces ExecutionOptions.Extensions with the endpoint's own, so the HTTP mount drops request extensions too."),
        ["body:DocumentId"] = new(Carriage.NotHonoured,
            "BifrostHttpMiddleware passes only Query to the executor; persisted documents are not served on HTTP."),
        ["header:Idempotency-Key"] = new(Carriage.EnvelopeField, nameof(BifrostMessage.OperationId)),
        ["header:X-BifrostQL-Profile"] = new(Carriage.ConnectionScoped,
            "The profile is chosen once per socket from the upgrade request; a client switches profile by opening a socket with another."),
        ["query:profile"] = new(Carriage.ConnectionScoped, "As X-BifrostQL-Profile."),
        ["header:Authorization"] = new(Carriage.ConnectionScoped,
            "The caller is authenticated at the upgrade request; each message re-checks the session and re-projects the identity."),
        ["header:Accept"] = new(Carriage.ConnectionScoped,
            "The login gate's browser-or-API decision, made for the upgrade request."),
        // UserContextArgumentReader: the user-context-function-args cookie: and header: entries,
        // named by configuration rather than in code.
        ["cookie:unresolved:name"] = new(Carriage.ConnectionScoped,
            "user-context-function-args cookies are read from the upgrade request, which every message context copies, so the account a socket acts in is chosen when it opens."),
        ["header:unresolved:name"] = new(Carriage.ConnectionScoped,
            "user-context-function-args headers, as their cookies: the upgrade request's, for every message on the socket."),
    };

    /// <summary>Server folders and files that belong to other front doors, not to the GraphQL path.</summary>
    private static readonly string[] OtherFrontDoorFolders =
        { "S3", "Feeds", "OData", "Grpc", "Pgwire", "Resp", "Ldap", "Prometheus", "SchemaReload", "Connectors", "Hooks", "Transfers", "obj", "bin" };

    private static readonly string[] OtherFrontDoorFiles =
    {
        // The transport under test, and its per-message context copy of the upgrade request.
        "BifrostBinaryMiddleware.cs", "BinaryUpgradeSnapshot.cs",
        // Mounts with their own wire contracts.
        "BifrostBlobMiddleware.cs", "BifrostSavedObjectsMiddleware.cs", "BifrostChatMiddleware.cs",
        "BifrostAppMetadataMiddleware.cs",
        // The session-only endpoints (API-token mint, provider connect), never reached over the socket.
        "SessionCaller.cs",
    };

    [Fact]
    public void Every_member_of_the_HTTP_request_body_has_a_binary_disposition()
    {
        var members = typeof(GraphQLRequest).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => "body:" + p.Name).ToList();

        members.Should().Contain("body:OperationName", "the reflection must see the body's members");
        members.Where(m => !Features.ContainsKey(m)).Should().BeEmpty(
            "a request-body member the HTTP path may honour needs a binary disposition in Features");
    }

    [Fact]
    public void Every_request_read_on_the_GraphQL_HTTP_path_has_a_binary_disposition()
    {
        var reads = ScanRequestReads(ServerSourceFiles());

        reads.Select(r => r.Key).Should().Contain("header:Idempotency-Key",
            "the scan must find the reads it guards (positive control)");
        reads.Where(r => !Features.ContainsKey(r.Key))
            .Select(r => $"{r.Key} ({r.File})")
            .Should().BeEmpty("a request feature read on the GraphQL HTTP path needs a binary disposition in Features");
    }

    /// <summary>
    /// An envelope disposition is a claim: the named field exists, survives the codec, and is read
    /// by the binary middleware (not only assigned).
    /// </summary>
    [Fact]
    public void Every_envelope_disposition_names_a_field_that_round_trips_and_the_middleware_reads()
    {
        var middleware = StripComments(File.ReadAllText(Path.Combine(ServerSourceRoot(), "BifrostBinaryMiddleware.cs")));
        foreach (var (feature, disposition) in Features.Where(f => f.Value.How == Carriage.EnvelopeField))
        {
            var property = typeof(BifrostMessage).GetProperty(disposition.Detail);
            property.Should().NotBeNull($"{feature} names BifrostMessage.{disposition.Detail}");
            property!.PropertyType.Should().Be(typeof(string), feature);

            var message = new BifrostMessage { Type = BifrostMessageType.Mutation };
            property.SetValue(message, "probe-" + disposition.Detail);
            property.GetValue(BifrostMessage.FromBytes(message.ToBytes())).Should()
                .Be("probe-" + disposition.Detail, $"{feature} survives the envelope codec");

            Regex.IsMatch(middleware, @"\.\s*" + disposition.Detail + @"\b(?!\s*=[^=])").Should()
                .BeTrue($"BifrostBinaryMiddleware reads BifrostMessage.{disposition.Detail} for {feature}");
        }
    }

    // ---- the scan -----------------------------------------------------------

    private sealed record Read(string Key, string File);

    private static readonly Regex RequestRead = new(
        @"(?<recv>\w+)\s*\.\s*(?<coll>Headers|Query|Cookies)\s*" +
        @"(?:\.\s*(?:TryGetValue|ContainsKey)\s*\(\s*(?<arg>[^,)]+?)\s*[,)]" +
        @"|\[\s*(?<arg>[^\]]+?)\s*\]" +
        @"|\.\s*(?<typed>[A-Z]\w*)\b(?!\s*\())",
        RegexOptions.CultureInvariant);

    internal static IReadOnlyList<(string Key, string File)> ScanForTest(string source) =>
        ScanRequestReads(new[] { ("test.cs", source) }).Select(r => (r.Key, r.File)).ToList();

    private static IReadOnlyList<Read> ScanRequestReads(IEnumerable<(string File, string Source)> files)
    {
        var reads = new List<Read>();
        foreach (var (file, source) in files)
        {
            foreach (Match match in RequestRead.Matches(StripComments(source)))
            {
                var receiver = match.Groups["recv"].Value;
                // Response headers are writes; a string's own .Query (BifrostRequest.Query) has no
                // collection access after it, so it never matches.
                if (receiver.EndsWith("response", StringComparison.OrdinalIgnoreCase))
                    continue;
                var collection = match.Groups["coll"].Value switch
                {
                    "Headers" => "header",
                    "Query" => "query",
                    _ => "cookie",
                };
                // The typed accessors on IHeaderDictionary are header names (Authorization, Accept).
                if (match.Groups["typed"].Success)
                {
                    if (collection != "header")
                        continue;
                    reads.Add(new Read("header:" + match.Groups["typed"].Value, file));
                    continue;
                }
                reads.Add(new Read(collection + ":" + ResolveName(match.Groups["arg"].Value), file));
            }
        }
        return reads;
    }

    /// <summary>
    /// The header or parameter name an argument expression names: a string literal's text, or the
    /// value of the string constant it refers to (<c>OperationIdConfig.Header</c>). Anything else
    /// (an interpolation, a variable) is returned as written, which no table entry names, so the
    /// test fails and asks for a decision.
    /// </summary>
    private static string ResolveName(string argument)
    {
        var text = argument.Trim();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
            return text[1..^1];
        var parts = text.Split('.');
        var typeName = parts.Length >= 2 ? parts[^2] : null;
        var fieldName = parts[^1];
        foreach (var assembly in new[] { typeof(BifrostMessage).Assembly, typeof(Core.Modules.OperationId.OperationIdConfig).Assembly })
        {
            foreach (var type in SafeTypes(assembly))
            {
                if (typeName is not null && type.Name != typeName)
                    continue;
                var field = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (field is { IsLiteral: true } && field.GetRawConstantValue() is string value)
                    return value;
            }
        }
        return "unresolved:" + text;
    }

    private static IEnumerable<Type> SafeTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null)!; }
    }

    /// <summary>
    /// Replaces comments with spaces, walking string and char literals so a <c>//</c> inside one
    /// is kept: regular, verbatim (<c>@"..."</c>), interpolated and raw (<c>"""..."""</c>) strings.
    /// </summary>
    internal static string StripComments(string source)
    {
        var output = new StringBuilder(source.Length);
        var i = 0;
        while (i < source.Length)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < source.Length && source[i] != '\n') { output.Append(' '); i++; }
                continue;
            }
            if (c == '/' && next == '*')
            {
                var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end + 2;
                for (; i < end; i++) output.Append(source[i] == '\n' ? '\n' : ' ');
                continue;
            }
            if (c == '"' && next == '"' && i + 2 < source.Length && source[i + 2] == '"')
            {
                var quotes = 0;
                while (i + quotes < source.Length && source[i + quotes] == '"') quotes++;
                var fence = new string('"', quotes);
                var end = source.IndexOf(fence, i + quotes, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end + quotes;
                output.Append(source, i, end - i);
                i = end;
                continue;
            }
            if (c == '@' && next == '"')
            {
                output.Append("@\"");
                i += 2;
                while (i < source.Length)
                {
                    if (source[i] == '"' && i + 1 < source.Length && source[i + 1] == '"') { output.Append("\"\""); i += 2; continue; }
                    output.Append(source[i]);
                    if (source[i++] == '"') break;
                }
                continue;
            }
            if (c == '"' || c == '\'')
            {
                var quote = c;
                output.Append(c);
                i++;
                while (i < source.Length)
                {
                    if (source[i] == '\\' && i + 1 < source.Length) { output.Append(source, i, 2); i += 2; continue; }
                    output.Append(source[i]);
                    if (source[i] == '\n' || source[i++] == quote) break;
                }
                continue;
            }
            output.Append(c);
            i++;
        }
        return output.ToString();
    }

    private static IEnumerable<(string File, string Source)> ServerSourceFiles()
    {
        var root = ServerSourceRoot();
        foreach (var path in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path);
            var folders = relative.Split(Path.DirectorySeparatorChar);
            if (folders.Length > 1 && OtherFrontDoorFolders.Contains(folders[0]))
                continue;
            if (OtherFrontDoorFiles.Contains(Path.GetFileName(path)))
                continue;
            yield return (relative, File.ReadAllText(path));
        }
    }

    private static string ServerSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BifrostQL.sln")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the test runs inside the repository");
        return Path.Combine(dir!.FullName, "src", "BifrostQL.Server");
    }

    // ---- the scanner's own facts ----------------------------------------------

    /// <summary>
    /// The scanner sees a read however it is written: a literal, a constant, wrapped across lines,
    /// with <c>//</c> inside the literal, under any local name, and through a typed accessor. A
    /// commented-out read and a response-header write are not reads.
    /// </summary>
    [Fact]
    public void Scanner_finds_reads_in_every_shape_and_ignores_comments_and_response_writes()
    {
        const string source = """
            class C {
                void M(HttpContext ctx, HttpRequest anyName) {
                    ctx.Request.Headers.TryGetValue("X-Literal", out _);
                    anyName.Headers
                        .TryGetValue(
                            OperationIdConfig.Header,
                            out _);
                    var url = anyName.Headers["X-Slashes//not-a-comment"];
                    var auth = anyName.Headers.Authorization;
                    var p = ctx.Request.Query["page"];
                    var c = ctx.Request.Cookies.ContainsKey("session");
                    // ctx.Request.Headers.TryGetValue("X-Commented", out _);
                    /* ctx.Request.Headers["X-Block"] */
                    ctx.Response.Headers["X-Written"] = "1";
                    var keys = anyName.Headers.ToArray();
                }
            }
            """;

        ScanForTest(source).Select(r => r.Key).Should().BeEquivalentTo(new[]
        {
            "header:X-Literal", "header:Idempotency-Key", "header:X-Slashes//not-a-comment",
            "header:Authorization", "query:page", "cookie:session",
        });
    }
}
