using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BifrostQL.UI.Vault;

public record VaultData
{
    public int Version { get; init; } = 1;
    public List<VaultServer> Servers { get; init; } = [];
}

public record VaultServer(
    string Name,
    string Provider,
    string Host,
    int Port,
    string? Database,
    string? Username,
    string? Password,
    string? SslMode,
    VaultSshConfig? Ssh,
    List<string> Tags,
    // Opt out of TLS certificate validation for this entry (SQL Server only).
    // Defaults to false, and an entry persisted before this field existed
    // deserializes to false, so no stored entry silently keeps the old
    // accept-any-certificate behaviour.
    bool TrustServerCertificate = false)
{
    // Parameterless for JSON deserialization
    public VaultServer() : this("", "", "", 0, null, null, null, null, null, []) { }
}

public record VaultSshConfig(
    string Host,
    int Port,
    string Username,
    string? IdentityFile)
{
    public VaultSshConfig() : this("", 22, "", null) { }
}

/// <summary>
/// Default WordPress installation paths searched by `wp config get` when a
/// vault entry has the "wordpress" tag, SSH config, and an empty username.
/// </summary>
public static class WordPressDiscovery
{
    public static readonly IReadOnlyList<string> DefaultRoots =
        ["~/public_html", "/var/www/html", "~/www", "~/htdocs", "."];
}

/// <summary>
/// Encrypted credential vault using AES-256-GCM.
/// File format: [12-byte nonce][ciphertext][16-byte GCM tag]
/// Master key: 32 random bytes stored at ~/.config/bifrost/master.key (chmod 600)
/// </summary>
public static class VaultStore
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string DefaultConfigDir
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".config", "bifrost");
        }
    }

    /// <summary>
    /// The config directory for a <c>--vault</c> path: the vault file's folder, or
    /// <see cref="DefaultConfigDir"/> without one. Saved objects and the user's profile files
    /// live here, so they follow <c>--vault</c> when it relocates the config.
    /// </summary>
    public static string ConfigDirFor(string? vaultPath) => vaultPath is { Length: > 0 }
        ? Path.GetDirectoryName(Path.GetFullPath(vaultPath)) ?? DefaultConfigDir
        : DefaultConfigDir;

    public static string DefaultVaultPath => Path.Combine(DefaultConfigDir, "vault.json.enc");
    public static string DefaultKeyPath => Path.Combine(DefaultConfigDir, "master.key");

    /// <summary>
    /// Load and decrypt the vault. Returns empty vault if file doesn't exist.
    /// </summary>
    public static async Task<VaultData> Load(string? vaultPath = null)
    {
        var path = vaultPath ?? DefaultVaultPath;
        if (!File.Exists(path))
            return new VaultData();

        var keyPath = KeyPathFor(path);
        var key = await File.ReadAllBytesAsync(keyPath);
        if (key.Length != KeySize)
            throw new InvalidOperationException($"Master key at {keyPath} is corrupt (expected {KeySize} bytes, got {key.Length})");

        var data = await File.ReadAllBytesAsync(path);
        if (data.Length < NonceSize + TagSize)
            throw new InvalidOperationException($"Vault file at {path} is corrupt (too small)");

        var nonce = data.AsSpan(0, NonceSize);
        var ciphertext = data.AsSpan(NonceSize, data.Length - NonceSize - TagSize);
        var tag = data.AsSpan(data.Length - TagSize, TagSize);

        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);

        return JsonSerializer.Deserialize<VaultData>(plaintext, JsonOptions)
            ?? new VaultData();
    }

    /// <summary>
    /// Encrypt and save the vault. Atomic write via temp file + rename.
    /// </summary>
    public static async Task Save(VaultData vault, string? vaultPath = null)
    {
        var path = vaultPath ?? DefaultVaultPath;
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        var keyPath = KeyPathFor(path);
        await EnsureMasterKey(keyPath);
        var key = await File.ReadAllBytesAsync(keyPath);

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(vault, JsonOptions);
        var nonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);

        // Write [nonce][ciphertext][tag]
        var output = new byte[NonceSize + ciphertext.Length + TagSize];
        nonce.CopyTo(output, 0);
        ciphertext.CopyTo(output, NonceSize);
        tag.CopyTo(output, NonceSize + ciphertext.Length);

        // Atomic write: write to temp, then rename
        var tmpPath = path + ".tmp";
        await using (var stream = OpenSecretFileForWrite(tmpPath))
            await stream.WriteAsync(output);
        SetFilePermissions(tmpPath);
        File.Move(tmpPath, path, overwrite: true);
    }

    /// <summary>
    /// Generate master key if it doesn't exist. Sets chmod 600.
    /// </summary>
    public static async Task EnsureMasterKey(string? keyPath = null)
    {
        var path = keyPath ?? DefaultKeyPath;
        if (File.Exists(path)) return;

        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        var key = new byte[KeySize];
        RandomNumberGenerator.Fill(key);

        await using (var stream = OpenSecretFileForWrite(path))
            await stream.WriteAsync(key);
        SetFilePermissions(path);
    }

    /// <summary>
    /// Create seam for vault secret files (vault payload, master key). The file
    /// must be born with owner-only permissions — a create-with-default-umask
    /// then chmod leaves a window where the AES master key is readable by other
    /// accounts. Internal so tests can assert the mode while the stream is open.
    /// </summary>
    internal static FileStream OpenSecretFileForWrite(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    /// <summary>
    /// Derive key path from vault path (sibling file).
    /// </summary>
    private static string KeyPathFor(string vaultPath)
    {
        var dir = Path.GetDirectoryName(vaultPath)!;
        return Path.Combine(dir, "master.key");
    }

    /// <summary>
    /// Restrict the file to the current user: chmod 600 on Unix, an owner-only ACL on
    /// Windows. Leaving the Windows branch unimplemented left the AES master key readable
    /// by any account with default-inherited ACLs, voiding the vault encryption there.
    /// </summary>
    private static void SetFilePermissions(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        else if (OperatingSystem.IsWindows())
        {
            RestrictToCurrentUserWindows(path);
        }
    }

    /// <summary>
    /// Replaces the file's ACL with a single owner-only Full Control rule and disables
    /// inheritance, so the master key is not exposed through inherited directory ACLs.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void RestrictToCurrentUserWindows(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User
            ?? throw new InvalidOperationException("Cannot determine current Windows user to secure the vault key.");

        var security = new FileSecurity();
        // Protect the ACL (drop inherited rules) and grant only the current user.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(owner);
        security.AddAccessRule(new FileSystemAccessRule(
            owner,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

        new FileInfo(path).SetAccessControl(security);
    }
}
