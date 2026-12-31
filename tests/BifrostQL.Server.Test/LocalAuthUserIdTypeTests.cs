using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BifrostQL.Core.Crypto;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server.Auth;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// Local sign-in over a user table whose id is a number, a uuid or text, on the database servers.
/// Every statement keyed by the user id runs: the account re-read behind enrollment, the second
/// factor and each session check; the password write (rehash and change); the member lookup.
/// SQLite converts a text parameter to the column's type and PostgreSQL does not, so the SQLite
/// tests of the same flow do not cover it.
/// </summary>
public sealed class LocalAuthUserIdTypeTests : IAsyncLifetime
{
    private const string Alice = "alice@club.test";
    private const string Bob = "bob@club.test";
    private const string Password = "correct horse battery";
    private const string NewPassword = "another horse battery 7";
    private const string KeyRef = "config:mfa";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));
    private TestDatabase? _database;
    private WebApplication? _app;

    private static PasswordHasher<string> Hasher(int iterations) => new(
        Microsoft.Extensions.Options.Options.Create(new PasswordHasherOptions { IterationCount = iterations }));

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    // Two users, and the wide ids differ by one past 2^53, where a comparison as doubles sees one id.
    [Theory]
    [InlineData(TestEngine.Postgres, "BIGINT", "9007199254740993", "9007199254740992")]
    [InlineData(TestEngine.Postgres, "INT", "1", "2")]
    [InlineData(TestEngine.Postgres, "UUID", "6b1f0f0e-2f55-4c0a-9d5e-0d1c5b7a9e01", "6b1f0f0e-2f55-4c0a-9d5e-0d1c5b7a9e02")]
    [InlineData(TestEngine.Postgres, "TEXT", "user-1", "user-2")]
    [InlineData(TestEngine.SqlServer, "BIGINT", "9007199254740993", "9007199254740992")]
    [InlineData(TestEngine.SqlServer, "INT", "1", "2")]
    [InlineData(TestEngine.SqlServer, "NVARCHAR(40)", "user-1", "user-2")]
    [InlineData(TestEngine.MySql, "BIGINT", "9007199254740993", "9007199254740992")]
    [InlineData(TestEngine.MySql, "INT", "1", "2")]
    [InlineData(TestEngine.MySql, "VARCHAR(40)", "user-1", "user-2")]
    public async Task SignIn_Enroll_SecondFactor_AndPasswordChange_Work(TestEngine engine, string idType, string aliceId, string bobId)
    {
        var client = await StartAsync(engine, idType, aliceId, bobId);

        // Enrollment, on the enrollment-only session the first sign-in gives.
        var signIn = await PostAsync(client, "/auth/login", new { login = Alice, password = Password });
        signIn.StatusCode.Should().Be(HttpStatusCode.OK);
        var pending = Cookie(signIn);
        var enroll = await PostAsync(client, "/auth/mfa/enroll", new { }, pending);
        enroll.StatusCode.Should().Be(HttpStatusCode.OK);
        var secret = (await JsonAsync(enroll)).GetProperty("secret").GetString()!;
        (await PostAsync(client, "/auth/mfa/enroll/confirm", new { code = Code(secret) }, pending))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        _clock.Advance(TimeSpan.FromSeconds(30));

        // Sign-in with both factors, and a request on the session (re-read from the user table).
        var challenged = await PostAsync(client, "/auth/login", new { login = Alice, password = Password });
        var challenge = (await JsonAsync(challenged)).GetProperty("challenge").GetString();
        var verified = await PostAsync(client, "/auth/mfa/verify", new { challenge, code = Code(secret) });
        verified.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/whoami");
        request.Headers.Add("Cookie", Cookie(verified));
        (await (await client.SendAsync(request)).Content.ReadAsStringAsync()).Should().Be(Alice);
        _clock.Advance(TimeSpan.FromSeconds(30));

        // The user's own row and no other: the first sign-in rehashed the weaker stored hash.
        var hashes = await HashesAsync();
        LocalUserStore.IdentityHashIterations(hashes[Alice]).Should().Be(1_000);
        LocalUserStore.IdentityHashIterations(hashes[Bob]).Should().Be(500);
        var account = await _app!.Services.GetRequiredService<LocalUserStore>().FindAccountByIdAsync(aliceId);
        account!.Identity.Email.Should().Be(Alice);
        account.Identity.Id.Should().Be(aliceId);
        account.Identity.Claims[MetadataKeys.Auth.HouseholdClaimKey].Should().Be("7");

        // Password change writes the row by id.
        (await PostAsync(client, "/auth/password",
                new { login = Alice, currentPassword = Password, newPassword = NewPassword, code = Code(secret) }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await PostAsync(client, "/auth/login", new { login = Alice, password = Password })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PostAsync(client, "/auth/login", new { login = Alice, password = NewPassword })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await HashesAsync())[Bob].Should().Be(hashes[Bob]);
    }

    private async Task<HttpClient> StartAsync(TestEngine engine, string idType, string aliceId, string bobId)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        _database = await TestDatabases.CreateAsync(engine, "local auth user id");
        var stored = Hasher(500);
        await _database.ExecuteAsync(
            $"CREATE TABLE app_users (id {idType} PRIMARY KEY, email VARCHAR(100) NOT NULL, password_hash VARCHAR(400) NOT NULL, " +
            "display_name VARCHAR(100), tenant_id BIGINT, roles VARCHAR(100));" +
            $"CREATE TABLE members (member_id INT PRIMARY KEY, user_id {idType} NOT NULL, household_id INT);" +
            $"INSERT INTO app_users VALUES ('{aliceId}', '{Alice}', '{stored.HashPassword(Alice, Password)}', 'Alice', 1, 'admin');" +
            $"INSERT INTO app_users VALUES ('{bobId}', '{Bob}', '{stored.HashPassword(Bob, Password)}', 'Bob', 1, 'viewer');" +
            $"INSERT INTO members VALUES (1, '{bobId}', 8);" +
            $"INSERT INTO members VALUES (2, '{aliceId}', 7);");

        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Production;
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton<IRootKeyProvider>(new ConfigRootKeyProvider(RandomNumberGenerator.GetBytes(FieldCipher.KeySize)));
        builder.Services.AddSingleton<IDataEncryptionKeyStore>(new InMemoryDataEncryptionKeyStore());
        builder.Services.AddBifrostLocalAuth(_database.ConnectionString, o =>
        {
            o.MfaKeyRef = KeyRef;
            o.SessionRevalidationInterval = TimeSpan.Zero;
            o.MemberTable = "members";
            o.MemberUserIdColumn = "user_id";
            o.MemberHouseholdColumn = "household_id";
        });
        builder.Services.AddSingleton(sp => new LocalUserStore(
            sp.GetRequiredService<IDbConnFactory>(), sp.GetRequiredService<LocalAuthOptions>(), Hasher(1_000)));
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseBifrostLocalAuth();
        _app.Map("/whoami", branch => branch.Run(context =>
            context.Response.WriteAsync(context.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value ?? "nobody")));
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private async Task<Dictionary<string, string>> HashesAsync()
    {
        await using var conn = _database!.CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT email, password_hash FROM app_users";
        await using var reader = await cmd.ExecuteReaderAsync();
        var hashes = new Dictionary<string, string>();
        while (await reader.ReadAsync())
            hashes[reader.GetString(0)] = reader.GetString(1);
        return hashes;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static string Cookie(HttpResponseMessage response) =>
        response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(".AspNetCore.Cookies=", StringComparison.Ordinal)
                                                           && !c.StartsWith(".AspNetCore.Cookies=;", StringComparison.Ordinal)).Split(';')[0];

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private string Code(string secret) =>
        Totp.Code(Base32.Decode(secret), Totp.TimeStep(_clock.GetUtcNow(), 30), LocalTotpAlgorithm.Sha1, 6);
}
