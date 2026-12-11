using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.TestDb;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.ApiTokens;

/// <summary>
/// X-93 on top of X-70: the API-token check calls a <c>user-context-function</c> that declares
/// <c>user-context-function-args</c> with those arguments, read the way the call's projection reads
/// them: the <c>header:</c> from the token request, the <c>claim:</c> from the token caller. Ann has
/// two memberships under one subject (acct-a, the token's person, and acct-b, another person row);
/// the function picks the one <c>X-Account</c> asks for. Probed without its arguments, the check
/// admitted the acct-a person and the projection then ran the call in acct-b.
/// </summary>
[Collection(nameof(ApiTokenPostgresCollection))]
public sealed class ApiTokenUserContextArgsTests : IAsyncLifetime
{
    private const string AnnInB = "66666666-6666-6666-6666-666666666666";

    private const string Ddl =
        $$"""
        ALTER TABLE people ADD COLUMN tokens_blocked boolean NOT NULL DEFAULT false;
        INSERT INTO people (id, account_id, email, auth_subject, grants) VALUES
          ('{{AnnInB}}', 'acct-b', 'ann@example.com', 'google|ann', '{}');
        DROP FUNCTION public.sign_in_context(text, text);
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text, p_account text, p_provider text)
        RETURNS TABLE (tenant_id text, person_id uuid, roles text[], read_only boolean)
        LANGUAGE sql STABLE AS $fn$
          SELECT p.account_id, p.id, p.grants, p.read_only FROM people p
           WHERE p.auth_subject = p_subject AND p.status <> 'archived'
             AND (p_account IS NULL OR p.account_id = p_account)
             AND NOT (p.tokens_blocked AND p_provider IS NOT DISTINCT FROM 'api-token')
           ORDER BY p.account_id
           LIMIT 1;
        $fn$;
        """;

    private const string Root =
        ":root { user-context-function: public.sign_in_context; " +
        "user-context-function-args: header:X-Account, claim:bifrost:provider }";

    private ApiTokenHost _host = null!;

    public async Task InitializeAsync()
    {
        if (TestDatabases.IsConfigured(TestEngine.Postgres))
            _host = await ApiTokenHost.StartAsync(Ddl, Root);
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
            await _host.DisposeAsync();
    }

    private static void SkipUnlessConfigured()
        => Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));

    private async Task<(HttpStatusCode Status, JsonDocument Body)> NotesAsync(
        string? bearer = null, string? account = null, (string Subject, string Email)? session = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query = "{ notes { data { body } } }" }),
                Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (account is not null)
            request.Headers.Add("X-Account", account);
        if (session is { } s)
            ApiTokenHost.AsSession(request, s.Subject, s.Email);
        return await _host.SendAsync(request);
    }

    private static IReadOnlyList<string> Notes(JsonDocument body)
    {
        if (body.RootElement.TryGetProperty("errors", out _))
            throw new Xunit.Sdk.XunitException("Expected no errors: " + body.RootElement.GetRawText());
        return body.RootElement.GetProperty("data").GetProperty("notes").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("body").GetString()!).ToList();
    }

    [SkippableFact]
    public async Task A_token_request_whose_header_selects_another_persons_membership_is_401()
    {
        SkipUnlessConfigured();
        var ann = ("google|ann", "ann@example.com");

        // Control: the header does select the membership, for a signed-in session.
        Notes((await NotesAsync(session: ann, account: "acct-b")).Body).Should().Equal("b-note");
        Notes((await NotesAsync(session: ann)).Body).Should().Equal("a-note");

        // Minted without a header: the token is the acct-a person's.
        var token = await _host.MintTokenAsync("google|ann", "ann@example.com");
        (await _host.ScalarAsync("SELECT person_id::text FROM api_tokens")).Should().Be(ApiTokenHost.Ann);

        var (status, body) = await NotesAsync(bearer: token);
        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        Notes(body).Should().Equal("a-note");
        var (selfStatus, self) = await NotesAsync(bearer: token, account: "acct-a");
        selfStatus.Should().Be(HttpStatusCode.OK, "a header naming the token's own membership resolves its person");
        Notes(self).Should().Equal("a-note");

        // The probe reads X-Account as the projection does: acct-b resolves the other person row.
        var (otherStatus, other) = await NotesAsync(bearer: token, account: "acct-b");
        otherStatus.Should().Be(HttpStatusCode.Unauthorized,
            "the token's person is not the person acct-b resolves; got " + other.RootElement.GetRawText());
        _host.Logs.Lines.Should().Contain(l => l.Contains("the user-context function resolved another person"));

        // A selector the function admits nobody under is the probe's refusal (401), not the projection's (403).
        (await NotesAsync(bearer: token, account: "acct-none")).Status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [SkippableFact]
    public async Task A_claim_argument_reads_the_token_callers_claims_in_the_probe()
    {
        SkipUnlessConfigured();
        var token = await _host.MintTokenAsync("google|bob", "bob@example.com");
        (await NotesAsync(bearer: token)).Status.Should().Be(HttpStatusCode.OK, "the control, before the block");

        // The function refuses Bob only when bifrost:provider is api-token: a session never carries it.
        await _host.ExecAsync($"UPDATE people SET tokens_blocked = true WHERE id = '{ApiTokenHost.Bob}'");
        Notes((await NotesAsync(session: ("google|bob", "bob@example.com"))).Body).Should().Equal("a-note");

        // The probe passes the token principal's bifrost:provider, so the check itself refuses (401);
        // probed with NULL it admitted Bob and the projection refused him (403).
        (await NotesAsync(bearer: token)).Status.Should().Be(HttpStatusCode.Unauthorized);
        _host.Logs.Lines.Should().Contain(l => l.Contains("the user-context function no longer accepts the person"));
    }
}
