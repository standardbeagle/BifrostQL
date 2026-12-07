using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Resp;
using Microsoft.AspNetCore.Identity;

/// <summary>
/// The films' RESP logins, read once from configuration (Resp:Logins: User,
/// UserId, Tenant, Secret). Only the hash is kept; the secret reaches the host
/// through its environment (Resp__Logins__0__Secret), never a file.
/// </summary>
public sealed class ConfigRespCredentialStore : IRespCredentialStore
{
    private readonly Dictionary<string, RespLogin> _logins = new(StringComparer.Ordinal);

    public ConfigRespCredentialStore(IConfigurationSection logins)
    {
        var hasher = new PasswordHasher<string>();
        foreach (var login in logins.GetChildren())
        {
            var user = login["User"] ?? throw new InvalidOperationException("Resp:Logins entry without a User.");
            var secret = login["Secret"] ?? throw new InvalidOperationException($"Resp login '{user}' has no Secret.");
            var identity = new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, login["UserId"] ?? user),
                    new Claim(LocalAuthClaims.Tenant, login["Tenant"] ?? throw new InvalidOperationException($"Resp login '{user}' has no Tenant.")),
                },
                authenticationType: "resp");
            _logins[user] = new RespLogin(hasher.HashPassword(user, secret), new ClaimsPrincipal(identity));
        }
    }

    public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken) =>
        Task.FromResult(_logins.TryGetValue(username, out var login) ? login : null);
}
