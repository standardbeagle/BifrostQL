using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BifrostQL.Server.Feeds;

/// <summary>
/// One token per reader (FeedTokens: Reader, Tables, Token), of which only the
/// hash is kept. A token reaches the host through its environment
/// (FeedTokens__0__Token), never a file.
/// </summary>
public sealed class FeedTokens : IFeedCredentialStore
{
    private readonly List<(byte[] Hash, FeedCredential Credential)> _tokens = [];

    public FeedTokens(IConfigurationSection tokens)
    {
        foreach (var entry in tokens.GetChildren())
        {
            var reader = entry["Reader"] ?? throw new InvalidOperationException("FeedTokens entry without a Reader.");
            var token = entry["Token"] ?? throw new InvalidOperationException($"Reader '{reader}' has no Token.");
            var tables = entry["Tables"] ?? throw new InvalidOperationException($"Reader '{reader}' has no Tables.");
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, reader)], authenticationType: "feed"));
            _tokens.Add((SHA256.HashData(Encoding.UTF8.GetBytes(token)),
                new FeedCredential(principal, tables.Split(','), Enabled: true)));
        }
    }

    public Task<FeedCredential?> ResolveAsync(string token, CancellationToken cancellationToken)
    {
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        FeedCredential? found = null;
        foreach (var (hash, credential) in _tokens)
        {
            if (CryptographicOperations.FixedTimeEquals(presented, hash))
                found = credential;
        }
        return Task.FromResult(found);
    }
}
