using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.OData;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Resp;
using Microsoft.AspNetCore.Identity;

/// <summary>
/// The film's logins, read once from configuration (Logins: User, Tenant,
/// Secret), for the Postgres, Redis and OData front doors alike. Only one-way
/// verifiers are kept; a secret reaches the host through its environment
/// (Logins__0__Secret), never a file.
/// </summary>
public sealed class Logins : IPgCredentialStore, IRespCredentialStore, IODataBasicCredentialStore
{
    private sealed record Login(string Hash, PgScramVerifier Scram, ClaimsPrincipal Principal);

    private readonly Dictionary<string, Login> _logins = new(StringComparer.Ordinal);

    public Logins(IConfigurationSection logins)
    {
        var hasher = new PasswordHasher<string>();
        foreach (var login in logins.GetChildren())
        {
            var user = login["User"] ?? throw new InvalidOperationException("Logins entry without a User.");
            var secret = login["Secret"] ?? throw new InvalidOperationException($"Login '{user}' has no Secret.");
            var tenant = login["Tenant"] ?? throw new InvalidOperationException($"Login '{user}' has no Tenant.");
            var identity = new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, user), new Claim(LocalAuthClaims.Tenant, tenant) },
                authenticationType: "film");
            _logins[user] = new Login(hasher.HashPassword(user, secret), PgScramVerifier.Derive(secret), new ClaimsPrincipal(identity));
        }
    }

    Task<PgLogin?> IPgCredentialStore.FindAsync(string username, CancellationToken cancellationToken) =>
        Task.FromResult(_logins.TryGetValue(username, out var l) ? new PgLogin(l.Scram, l.Principal) : null);

    Task<RespLogin?> IRespCredentialStore.FindAsync(string username, CancellationToken cancellationToken) =>
        Task.FromResult(_logins.TryGetValue(username, out var l) ? new RespLogin(l.Hash, l.Principal) : null);

    Task<ODataBasicCredential?> IODataBasicCredentialStore.FindAsync(string username, CancellationToken cancellationToken) =>
        Task.FromResult(_logins.TryGetValue(username, out var l) ? new ODataBasicCredential(username, l.Hash, l.Principal, Enabled: true) : null);
}
