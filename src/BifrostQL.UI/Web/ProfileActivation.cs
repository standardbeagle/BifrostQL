using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.UI.Vault;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// One profile in a <c>.bifrost.json</c> file: its own metadata rule strings and module names,
    /// its own API shape over the same database.
    /// </summary>
    public record ProfileDef
    {
        public string Name { get; init; } = "";
        public string? Label { get; init; }
        public string[]? Modules { get; init; }
        public string[]? Metadata { get; init; }
        public string? RequireRole { get; init; }
        public bool AllowWidening { get; init; }

        /// <summary>The runtime profile this file entry binds.</summary>
        public BifrostProfile ToProfile() => new()
        {
            Name = Name,
            Label = Label,
            Modules = Modules,
            Metadata = Metadata,
            RequireRole = RequireRole,
            AllowWidening = AllowWidening,
        };
    }

    /// <summary>
    /// Root of a <c>.bifrost.json</c> profile file: a quickstart schema's bundled
    /// <c>Schemas/&lt;schema&gt;.bifrost.json</c>, or the user's own file for one database.
    /// </summary>
    public record SampleConfig
    {
        public ProfileDef[]? Profiles { get; init; }
    }

    /// <summary>
    /// The desktop's profile sources and the one place the <see cref="BifrostProfileRegistry"/> is
    /// rebound from them.
    ///
    /// <para>Two sources, merged by name (bundled first; a user profile never shadows a bundled
    /// one): a quickstart schema's bundled <c>&lt;schema&gt;.bifrost.json</c>, and the user's own
    /// profiles for the connected database, written by the Metadata pane to
    /// <c>&lt;config dir&gt;/profiles/&lt;fingerprint&gt;.bifrost.json</c> in the same format. The
    /// config dir is the vault's (<see cref="VaultStore.ConfigDirFor"/>), as for saved objects. The
    /// fingerprint names the database (provider, server, port, database; a quickstart by its
    /// schema) and never how it signs in.</para>
    ///
    /// <para>Rebinding happens on every activation, before <c>ResetSchema</c>
    /// (<see cref="RebindProfilesAsync"/>), and on an apply from the pane
    /// (<see cref="ApplyAsync"/>), which resets only the profile models: the database is not read
    /// again, and a request built on a replaced model is refused as retryable
    /// <c>SCHEMA_RELOADED</c>.</para>
    /// </summary>
    public static class ProfileActivation
    {
        /// <summary>The folder under the config dir that holds the user's profile files.</summary>
        public const string ProfilesFolder = "profiles";

        /// <summary>The user profile file's extension: the bundled format's.</summary>
        public const string FileExtension = ".bifrost.json";

        private static readonly JsonSerializerOptions ReadOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private static readonly JsonSerializerOptions WriteOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
            WriteIndented = true,
        };

        // The tool-name alphabet (ChatConnectorRegistry), so a profile name is safe in a query
        // string, a file and a log line, and cannot reach the '.'-prefixed system namespace.
        private static readonly Regex ValidName = new("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.CultureInvariant);

        /// <summary>The id <c>/api/profiles</c> gives the raw database; no profile may take it.</summary>
        public const string RawDefaultId = "default";

        /// <summary>What the profile picker calls the raw database.</summary>
        public const string RawDefaultLabel = "Database (raw)";

        /// <summary>What the profile picker shows for a profile: its label, else its name.</summary>
        public static string PickerLabel(string name, string? label)
            => string.IsNullOrWhiteSpace(label) ? name : label.Trim();

        /// <summary>
        /// Why <paramref name="profile"/>'s label cannot be used, or null when it can: the profile
        /// picker lists profiles by label, so two that show the same text (or one that shows the raw
        /// database's) cannot be told apart there. Compared case-insensitively against every other
        /// profile of this database, bundled or the user's; the profile's own saved copy does not count.
        /// </summary>
        public static string? LabelProblem(ProfileDef profile, IEnumerable<ProfileDef> others)
        {
            var shown = PickerLabel(profile.Name, profile.Label);
            if (string.Equals(shown, RawDefaultLabel, StringComparison.OrdinalIgnoreCase))
                return $"'{RawDefaultLabel}' is what the profile picker calls the raw database; choose another label.";
            var clash = others.FirstOrDefault(other =>
                !string.Equals(other.Name, profile.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(PickerLabel(other.Name, other.Label), shown, StringComparison.OrdinalIgnoreCase));
            return clash is null
                ? null
                : $"The profile picker already lists a profile as '{PickerLabel(clash.Name, clash.Label)}' (profile '{clash.Name}'); choose another label.";
        }

        /// <summary>
        /// Rebinds the registry from <paramref name="connection"/>'s sources: the bundled profiles of
        /// its <see cref="ActiveConnection.ProfileSchema"/> and the user's file for it. Null, or a
        /// database with neither, clears the registry (only the raw default remains). A user file
        /// that cannot be read is logged and skipped, so a hand-broken file never stops a connect.
        /// </summary>
        public static async Task RebindProfilesAsync(
            IServiceProvider services, ConnectionState state, ActiveConnection? connection, CancellationToken ct = default)
        {
            var registry = services.GetService<BifrostProfileRegistry>();
            if (registry == null)
                return;

            var bundled = await LoadBundledAsync(connection?.ProfileSchema);
            IReadOnlyList<ProfileDef> user = Array.Empty<ProfileDef>();
            if (connection != null)
            {
                try
                {
                    await MigrateFormerProfilesAsync(state, connection, ct);
                    user = await LoadUserAsync(state, connection, ct);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    BifrostErrorSink.Handled(nameof(ProfileActivation), "the user's profile file could not be read; it is skipped.", ex);
                }
            }

            var merged = Merge(bundled, user);
            if (merged.Count == 0)
            {
                registry.Clear();
                return;
            }
            registry.ReplaceAll(merged.Select(d => d.ToProfile()));
        }

        /// <summary>
        /// Rebinds the registry from the active connection's sources and resets the profile models,
        /// so the next request under any profile builds from the current file. Runs while no
        /// activation can, so it never rebinds one database's profiles onto another.
        /// </summary>
        public static Task ApplyAsync(IServiceProvider services, ConnectionState state, CancellationToken ct = default)
            => state.RunExclusiveAsync(async active =>
            {
                await RebindProfilesAsync(services, state, active, ct);
                (await ProfileModelsAsync(services))?.Reset();
            }, ct);

        /// <summary>The loaded endpoint's per-profile model cache, or null when no schema is loaded.</summary>
        internal static async Task<ProfileModelCache?> ProfileModelsAsync(IServiceProvider services)
        {
            var pathCache = services.GetService<PathCache<GraphQL.Inputs>>();
            if (pathCache is null || pathCache.Count == 0)
                return null;
            var inputs = await pathCache.GetFirstValueAsync();
            if (inputs is null)
                return null;
            return inputs.TryGetValue("profileModelCache", out var cache) ? cache as ProfileModelCache : null;
        }

        /// <summary>The bundled profiles of a quickstart schema; empty for null or a schema that ships none.</summary>
        public static async Task<IReadOnlyList<ProfileDef>> LoadBundledAsync(string? schema)
        {
            var json = schema != null ? await QuickstartSchemas.LoadSampleConfig(schema) : null;
            if (json == null)
                return Array.Empty<ProfileDef>();
            return JsonSerializer.Deserialize<SampleConfig>(json, ReadOptions)?.Profiles ?? Array.Empty<ProfileDef>();
        }

        /// <summary>
        /// The user's profiles for <paramref name="connection"/>; empty when the file does not exist.
        /// Throws <see cref="JsonException"/> for a file that is not the bundled format.
        /// </summary>
        public static Task<IReadOnlyList<ProfileDef>> LoadUserAsync(ConnectionState state, ActiveConnection connection, CancellationToken ct = default)
            => LoadFileAsync(UserProfilePath(state, connection), ct);

        /// <summary>The suffix a former identity's profile file takes once its profiles are merged.</summary>
        public const string MigratedSuffix = ".migrated";

        /// <summary>
        /// Folds the profiles <paramref name="connection"/>'s database was given under its former
        /// identity (<see cref="SavedObjectScopes.FormerScope"/>: a quickstart file reopened by its
        /// path, before H-53) into its file. A profile of the same name already in its file wins.
        /// The former file is renamed with <see cref="MigratedSuffix"/>, not deleted, so nothing an
        /// author wrote is lost and the merge runs once.
        /// </summary>
        internal static async Task MigrateFormerProfilesAsync(ConnectionState state, ActiveConnection connection, CancellationToken ct)
        {
            if (SavedObjectScopes.FormerScope(connection) is null)
                return;
            var formerPath = UserProfilePath(state, connection with { SavedObjectScope = null });
            var path = UserProfilePath(state, connection);
            if (formerPath == path || !File.Exists(formerPath))
                return;
            var current = await LoadFileAsync(path, ct);
            var former = await LoadFileAsync(formerPath, ct);
            var names = new HashSet<string>(current.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
            var merged = current.Concat(former.Where(p => names.Add(p.Name))).ToArray();
            if (merged.Length > current.Count)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new SampleConfig { Profiles = merged }, WriteOptions);
                await WriteAtomicallyAsync(path, bytes, beforeRename: null, ct);
            }
            File.Move(formerPath, formerPath + MigratedSuffix, overwrite: true);
        }

        private static async Task<IReadOnlyList<ProfileDef>> LoadFileAsync(string path, CancellationToken ct)
        {
            if (!File.Exists(path))
                return Array.Empty<ProfileDef>();
            await using var stream = File.OpenRead(path);
            var config = await JsonSerializer.DeserializeAsync<SampleConfig>(stream, ReadOptions, ct);
            return (config?.Profiles ?? Array.Empty<ProfileDef>())
                .Where(p => p is not null && NameProblem(p.Name, Array.Empty<string>()) is null)
                .ToList();
        }

        /// <summary>
        /// Writes <paramref name="profile"/> into the user's file for <paramref name="connection"/>,
        /// replacing the one of the same name, atomically: the whole file goes to a temporary file
        /// beside it, then a rename puts it in place, so a crash leaves the old file or the new one,
        /// never a torn one. The caller validates first.
        /// </summary>
        public static async Task<DateTimeOffset> SaveUserProfileAsync(
            ConnectionState state, ActiveConnection connection, ProfileDef profile, CancellationToken ct = default)
        {
            var existing = await LoadUserAsync(state, connection, ct);
            var profiles = existing
                .Where(p => !string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase))
                .Append(profile)
                .ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new SampleConfig { Profiles = profiles }, WriteOptions);
            await WriteAtomicallyAsync(UserProfilePath(state, connection), bytes, beforeRename: null, ct);
            return DateTimeOffset.UtcNow;
        }

        /// <summary>
        /// Writes <paramref name="content"/> to a temporary file in <paramref name="path"/>'s folder,
        /// flushes it to disk, then renames it over <paramref name="path"/>. <paramref name="beforeRename"/>
        /// is the test seam for a crash between the two steps.
        /// </summary>
        internal static async Task WriteAtomicallyAsync(string path, byte[] content, Func<Task>? beforeRename, CancellationToken ct)
        {
            var folder = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(content, ct);
                stream.Flush(flushToDisk: true);
            }
            if (beforeRename != null)
                await beforeRename();
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>The user's profile file for <paramref name="connection"/>.</summary>
        public static string UserProfilePath(ConnectionState state, ActiveConnection connection)
            => Path.Combine(VaultStore.ConfigDirFor(state.VaultPath), ProfilesFolder, Fingerprint(connection) + FileExtension);

        /// <summary>
        /// Which database <paramref name="connection"/> is, as 32 hex characters: a hash of its
        /// saved-object scope when it has one (a quickstart schema, a vault server), else of the
        /// provider, server, port and database read from the connection string. Credentials never
        /// feed it, so the same database keeps its profiles across a password change, and the file
        /// name says nothing about how it signs in.
        /// </summary>
        public static string Fingerprint(ActiveConnection connection)
        {
            var identity = connection.SavedObjectScope ?? DatabaseIdentity(connection);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes("bifrost-profile-file\n" + identity));
            return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
        }

        private static readonly string[] ServerKeys = { "server", "data source", "datasource", "host", "addr", "address", "network address" };
        private static readonly string[] DatabaseKeys = { "database", "initial catalog" };

        private static string DatabaseIdentity(ActiveConnection connection)
        {
            var provider = connection.Provider.ToString().ToLowerInvariant();
            if (connection.Provider == BifrostDbProvider.Sqlite)
            {
                var source = new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource;
                var file = string.IsNullOrEmpty(source) || source == ":memory:" ? source : Path.GetFullPath(source);
                return $"{provider}|{file}";
            }
            var builder = new DbConnectionStringBuilder { ConnectionString = connection.ConnectionString };
            string First(IEnumerable<string> keys) => keys
                .Select(k => builder.TryGetValue(k, out var v) ? v?.ToString() : null)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
            var port = builder.TryGetValue("port", out var p) ? p?.ToString()?.Trim() ?? "" : "";
            return $"{provider}|{First(ServerKeys).ToLowerInvariant()}|{port}|{First(DatabaseKeys)}";
        }

        /// <summary>
        /// Why <paramref name="name"/> cannot name a user profile, or null when it can: 1 to 64
        /// letters, digits, '_' or '-' starting with a letter or digit; not the raw default's id;
        /// not a bundled profile's name.
        /// </summary>
        public static string? NameProblem(string? name, IEnumerable<string> bundledNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "A profile needs a name.";
            if (!ValidName.IsMatch(name))
                return "A profile name is 1 to 64 letters, digits, '_' or '-', and starts with a letter or digit.";
            if (string.Equals(name, RawDefaultId, StringComparison.OrdinalIgnoreCase))
                return $"'{RawDefaultId}' names the raw database; choose another profile name.";
            if (bundledNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                return "A profile that ships with this database already has that name; choose another.";
            return null;
        }

        private static List<ProfileDef> Merge(IReadOnlyList<ProfileDef> bundled, IReadOnlyList<ProfileDef> user)
        {
            var merged = new List<ProfileDef>(bundled);
            var names = new HashSet<string>(bundled.Select(b => b.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var profile in user)
            {
                if (names.Add(profile.Name))
                    merged.Add(profile);
            }
            return merged;
        }
    }
}
