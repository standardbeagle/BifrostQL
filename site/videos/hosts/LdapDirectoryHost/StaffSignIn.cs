using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using BifrostQL.Server.Ldap;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;

public sealed class StaffCredentialStore(IConfiguration config) : ILdapCredentialStore
{
    static readonly Regex Person = new("^uid=([a-z0-9]+),ou=people,dc=shop,dc=example$");

    public async Task<LdapCredentialRecord?> FindAsync(string dn, CancellationToken ct)
    {
        await using var db = new SqlConnection(config.GetConnectionString("bifrost"));
        await db.OpenAsync(ct);
        await using var find = new SqlCommand(
            "SELECT password_hash, active FROM staff WHERE username = @name", db);
        var name = Person.Match(dn).Groups[1].Value;
        find.Parameters.AddWithValue("@name", name);
        await using var row = await find.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        var user = new ClaimsIdentity([new(ClaimTypes.NameIdentifier, name)], "ldap");
        return new(row.GetString(0), new ClaimsPrincipal(user), row.GetBoolean(1));
    }
}

public sealed class StaffPasswordHasher : ILdapPasswordHasher
{
    readonly PasswordHasher<string> _hasher = new();

    // Checked for an unknown name, so it takes as long as a known one.
    public string DecoyHash { get; } =
        new PasswordHasher<string>().HashPassword("", Guid.NewGuid().ToString());

    public bool Verify(ReadOnlySpan<byte> password, string passwordHash) =>
        _hasher.VerifyHashedPassword("", passwordHash, Encoding.UTF8.GetString(password))
            != PasswordVerificationResult.Failed;
}
