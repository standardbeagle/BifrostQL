using System.Security.Claims;
using BifrostQL.Server.Auth;
using BifrostQL.Server.S3;

/// <summary>
/// One access key per region (AccessKeys: region → key id). A key's holder
/// carries its region as the tenant, which is what `tenant-filter` compares.
/// The secrets reach the host through its environment (AccessKeySecrets__west),
/// never a file.
/// </summary>
public sealed class RegionKeyStore : IS3AccessKeyStore
{
    private readonly Dictionary<string, S3AccessKey> _keys = new(StringComparer.Ordinal);

    public RegionKeyStore(IConfiguration config)
    {
        foreach (var key in config.GetSection("AccessKeys").GetChildren())
        {
            var (region, id) = (key.Key, key.Value!);
            var secret = config[$"AccessKeySecrets:{region}"]
                ?? throw new InvalidOperationException($"The access key for '{region}' has no secret.");
            var holder = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, region), new Claim(LocalAuthClaims.Tenant, region)],
                authenticationType: "s3");
            _keys[id] = new S3AccessKey(id, secret, new ClaimsPrincipal(holder), Enabled: true);
        }
    }

    public Task<S3AccessKey?> FindAsync(string accessKeyId, CancellationToken cancellationToken) =>
        Task.FromResult(_keys.GetValueOrDefault(accessKeyId));
}
