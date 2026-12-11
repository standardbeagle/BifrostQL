using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.ApiTokens;

/// <summary>
/// X-93 end to end on PostgreSQL behind a configuration-only host: tokens minted by
/// <c>POST /auth/api-tokens</c>, looked up by digest on every call, acting as their person with that
/// person's grants and tenant; read-only callers (a token, or a user-context row) refused every
/// write with <c>TOKEN_READ_ONLY</c>; and OData answering Basic <c>&lt;email&gt;:&lt;token&gt;</c>.
/// </summary>
[Collection(nameof(ApiTokenPostgresCollection))]
public sealed class ApiTokenPostgresTests : IAsyncLifetime
{
    private ApiTokenHost _host = null!;

    public async Task InitializeAsync()
    {
        if (TestDatabases.IsConfigured(TestEngine.Postgres))
            _host = await ApiTokenHost.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
            await _host.DisposeAsync();
    }

    private static void SkipUnlessConfigured()
        => Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));

    private static IReadOnlyList<string> Notes(JsonDocument body)
    {
        if (body.RootElement.TryGetProperty("errors", out _))
            throw new Xunit.Sdk.XunitException("Expected no errors: " + body.RootElement.GetRawText());
        return body.RootElement.GetProperty("data").GetProperty("notes").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("body").GetString()!).OrderBy(b => b, StringComparer.Ordinal).ToList();
    }

    private static string? ErrorCode(JsonDocument body)
        => body.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0
           && errors[0].TryGetProperty("extensions", out var ext) && ext.TryGetProperty("code", out var code)
            ? code.GetString()
            : null;

    [SkippableFact]
    public async Task Mint_returns_the_token_once_and_stores_only_its_digest()
    {
        SkipUnlessConfigured();
        var (status, body) = await _host.MintAsync("google|ann", "ann@example.com", """{"name":"Power BI","read_only":false}""");

        status.Should().Be(HttpStatusCode.Created);
        var token = body.RootElement.GetProperty("token").GetString()!;
        token.Should().StartWith(ApiTokenHost.Prefix).And.HaveLength(ApiTokenHost.Prefix.Length + 43);
        body.RootElement.GetProperty("token_prefix").GetString().Should().Be(token[..(ApiTokenHost.Prefix.Length + 4)]);

        var stored = (byte[])(await _host.ScalarAsync("SELECT token_hash FROM api_tokens"))!;
        stored.Should().Equal(SHA256.HashData(Encoding.UTF8.GetBytes(token)), "only the SHA-256 is stored");
        var row = (string)(await _host.ScalarAsync("SELECT row_to_json(t)::text FROM api_tokens t"))!;
        row.Should().NotContain(token[ApiTokenHost.Prefix.Length..], "no column holds the token's secret part");
        (await _host.ScalarAsync("SELECT person_id::text || account_id FROM api_tokens"))
            .Should().Be(ApiTokenHost.Ann + "acct-a", "the row is the caller's own, in the caller's tenant");

        // The digest column is hidden: the owner lists the token but can never read the digest.
        var (_, list) = await _host.GraphQlAsync("{ api_tokens { data { name token_prefix } } }", session: ("google|ann", "ann@example.com"));
        list.RootElement.GetProperty("data").GetProperty("api_tokens").GetProperty("data").GetArrayLength().Should().Be(1);
        var (_, hidden) = await _host.GraphQlAsync("{ api_tokens { data { token_hash } } }", session: ("google|ann", "ann@example.com"));
        hidden.RootElement.TryGetProperty("errors", out _).Should().BeTrue("token_hash is hidden from every caller");
    }

    [SkippableFact]
    public async Task A_token_reads_what_its_person_reads_and_nothing_of_another_account()
    {
        SkipUnlessConfigured();
        var annToken = await _host.MintTokenAsync("google|ann", "ann@example.com");
        var catToken = await _host.MintTokenAsync("google|cat", "cat@example.com");

        var (status, ann) = await _host.GraphQlAsync("{ notes { data { body } } }", bearer: annToken);
        status.Should().Be(HttpStatusCode.OK);
        Notes(ann).Should().Equal("a-note");
        var (_, cat) = await _host.GraphQlAsync("{ notes { data { body } } }", bearer: catToken);
        Notes(cat).Should().Equal("b-note");

        (await _host.ScalarAsync("SELECT count(*) FROM api_tokens WHERE last_used_at IS NOT NULL")).Should().Be(2L,
            "a successful call stamps last_used_at");
    }

    [SkippableFact]
    public async Task A_revoked_expired_unknown_or_malformed_token_is_401()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync("google|ann", "ann@example.com");
        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: token)).Status.Should().Be(HttpStatusCode.OK, "the control");

        await _host.ExecAsync("UPDATE api_tokens SET revoked_at = now()");
        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: token)).Status
            .Should().Be(HttpStatusCode.Unauthorized, "revoking takes effect on the next call");

        var expiring = await _host.MintTokenAsync("google|ann", "ann@example.com", expiresAt: DateTime.UtcNow.AddHours(1).ToString("O"));
        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: expiring)).Status.Should().Be(HttpStatusCode.OK);
        await _host.ExecAsync("UPDATE api_tokens SET expires_at = now() - interval '1 second' WHERE revoked_at IS NULL");
        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: expiring)).Status.Should().Be(HttpStatusCode.Unauthorized);

        var unknown = ApiTokenHost.Prefix + new string('A', 43);
        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: unknown)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: ApiTokenHost.Prefix + "short")).Status
            .Should().Be(HttpStatusCode.Unauthorized);
    }

    [SkippableFact]
    public async Task An_archived_persons_token_is_401()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync("google|dan", "dan@example.com");
        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: token)).Status.Should().Be(HttpStatusCode.OK, "the control");

        await _host.ExecAsync($"UPDATE people SET status = 'archived' WHERE id = '{ApiTokenHost.Dan}'");

        (await _host.GraphQlAsync("{ notes { data { body } } }", bearer: token)).Status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [SkippableFact]
    public async Task A_read_only_tokens_mutation_is_refused_with_the_code_and_its_query_answered()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync("google|ann", "ann@example.com", readOnly: true);

        var (status, read) = await _host.GraphQlAsync("{ notes { data { body } } }", bearer: token);
        status.Should().Be(HttpStatusCode.OK);
        Notes(read).Should().Equal("a-note");

        var (_, write) = await _host.GraphQlAsync("mutation { notes(insert: { body: \"x\" }) }", bearer: token);
        ErrorCode(write).Should().Be("TOKEN_READ_ONLY");
        write.RootElement.GetProperty("errors")[0].GetProperty("message").GetString()
            .Should().Be("This token can only read. Make a token that can write.");
        (await _host.ScalarAsync("SELECT count(*) FROM notes")).Should().Be(2L, "nothing was written");

        // Control: a read-write token of the same person writes.
        var writer = await _host.MintTokenAsync("google|ann", "ann@example.com");
        var (_, written) = await _host.GraphQlAsync("mutation { notes(insert: { body: \"x\" }) }", bearer: writer);
        ErrorCode(written).Should().BeNull(written.RootElement.GetRawText());
        (await _host.ScalarAsync("SELECT count(*) FROM notes")).Should().Be(3L);
    }

    [SkippableFact]
    public async Task A_read_only_user_context_row_has_its_mutation_refused_and_its_query_answered()
    {
        SkipUnlessConfigured();
        var rita = ("google|rita", "rita@example.com");

        var (_, read) = await _host.GraphQlAsync("{ notes { data { body } } }", session: rita);
        Notes(read).Should().Equal("a-note");
        var (_, write) = await _host.GraphQlAsync("mutation { notes(insert: { body: \"x\" }) }", session: rita);
        ErrorCode(write).Should().Be("TOKEN_READ_ONLY");
        var (_, batch) = await _host.GraphQlAsync(
            "mutation { notes_batch(actions: [{ insert: { body: \"y\" } }]) }", session: rita);
        ErrorCode(batch).Should().Be("TOKEN_READ_ONLY");
        (await _host.ScalarAsync("SELECT count(*) FROM notes")).Should().Be(2L);

        // A read-only person cannot mint a token either: minting is a write.
        var (status, _) = await _host.MintAsync("google|rita", "rita@example.com", """{"name":"x","read_only":false}""");
        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [SkippableFact]
    public async Task Only_a_session_mints_and_the_body_is_validated()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync("google|ann", "ann@example.com");

        // A token cannot mint another token.
        using var byToken = new HttpRequestMessage(HttpMethod.Post, "/auth/api-tokens")
        {
            Content = new StringContent("""{"name":"escalate","read_only":false}""", Encoding.UTF8, "application/json"),
        };
        byToken.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await _host.SendAsync(byToken)).Status.Should().Be(HttpStatusCode.Unauthorized);

        // A form post (what a cross-site page can send) is refused before anything is read.
        using var form = new HttpRequestMessage(HttpMethod.Post, "/auth/api-tokens")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "x", ["read_only"] = "false" }),
        };
        ApiTokenHost.AsSession(form, "google|ann", "ann@example.com");
        (await _host.SendAsync(form)).Status.Should().Be(HttpStatusCode.UnsupportedMediaType);

        (await _host.MintAsync("google|ann", "ann@example.com", """{"name":"x"}""")).Status.Should().Be(HttpStatusCode.BadRequest);
        (await _host.MintAsync("google|ann", "ann@example.com", """{"name":"x","read_only":false,"person_id":"x"}""")).Status
            .Should().Be(HttpStatusCode.BadRequest, "the caller never names the person");
        (await _host.MintAsync("google|ann", "ann@example.com", """{"name":"x","read_only":false,"expires_at":"2001-01-01T00:00:00Z"}""")).Status
            .Should().Be(HttpStatusCode.BadRequest);
        (await _host.ScalarAsync("SELECT count(*) FROM api_tokens")).Should().Be(1L);
    }

    [SkippableFact]
    public async Task OData_answers_basic_email_and_token_with_the_persons_rows()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync("google|ann", "ann@example.com");

        async Task<(HttpStatusCode, JsonDocument)> ODataAsync(string user, string password)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/odata/notes");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
            return await _host.SendAsync(request);
        }

        var (status, body) = await ODataAsync("Ann@Example.com", token);
        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        body.RootElement.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("body").GetString())
            .Should().Equal("a-note");

        (await ODataAsync("bob@example.com", token)).Item1.Should().Be(HttpStatusCode.Unauthorized,
            "the username must be the token's person's email");
        await _host.ExecAsync("UPDATE api_tokens SET revoked_at = now()");
        (await ODataAsync("ann@example.com", token)).Item1.Should().Be(HttpStatusCode.Unauthorized);
    }

    [SkippableFact]
    public async Task No_response_or_log_line_carries_a_token()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync("google|ann", "ann@example.com", readOnly: true);
        await _host.GraphQlAsync("{ notes { data { body } } }", bearer: token);
        await _host.GraphQlAsync("mutation { notes(insert: { body: \"x\" }) }", bearer: token);
        await _host.ExecAsync("UPDATE api_tokens SET revoked_at = now()");
        await _host.GraphQlAsync("{ notes { data { body } } }", bearer: token);

        var secret = token[ApiTokenHost.Prefix.Length..];
        _host.Logs.Lines.Should().NotBeEmpty("the control: the host logs");
        _host.Logs.Lines.Should().NotContain(l => l.Contains(secret));
        _host.Responses.Count(r => r.Contains(secret)).Should().Be(1, "only the mint response carries the token");
    }
}

[CollectionDefinition(nameof(ApiTokenPostgresCollection), DisableParallelization = true)]
public sealed class ApiTokenPostgresCollection
{
}
